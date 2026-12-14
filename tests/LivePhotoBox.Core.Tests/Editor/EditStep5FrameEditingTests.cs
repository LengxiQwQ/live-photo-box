using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class EditStep5FrameEditingTests
{
    private static async Task<EditDocument> OpenSampleDocumentAsync(string sampleName)
    {
        string samplePath = TestSampleResolver.ResolveSample(sampleName);
        var facts = await new SourceInspector().InspectAsync(samplePath, null, CancellationToken.None);
        return EditDocumentMapper.FromInspectedFacts(
            samplePath,
            null,
            Path.GetExtension(samplePath).Equals(".heic", StringComparison.OrdinalIgnoreCase)
                ? LivePhotoType.SingleFileHeic
                : LivePhotoType.SingleFileJpeg,
            EditPairState.NotApplicable,
            facts);
    }

    private static async Task<VideoFacts> ProbeEmbeddedVideoAsync(string livePhotoPath, string tempDir)
    {
        var facts = await new SourceInspector().InspectAsync(livePhotoPath, null, CancellationToken.None);
        Assert.True(facts.MotionVideo is { IsPresent: true, ByteLength: > 0 });
        var mv = facts.MotionVideo!;
        string ext = mv.Container == VideoContainer.Mov ? ".mov" : ".mp4";
        string tmpVideo = Path.Combine(tempDir, $"probe_{Guid.NewGuid():N}{ext}");
        await using (var src = new FileStream(livePhotoPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        await using (var dst = new FileStream(tmpVideo, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.Position = mv.ByteOffset;
            byte[] buffer = new byte[64 * 1024];
            long remaining = mv.ByteLength;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = await src.ReadAsync(buffer.AsMemory(0, toRead));
                if (read <= 0) break;
                await dst.WriteAsync(buffer.AsMemory(0, read));
                remaining -= read;
            }
        }
        return await NativeMediaService.ProbeVideoAsync(tmpVideo, CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_DeleteFrames_ReducesDurationAndPreservesAudioSync()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        VideoFacts origVideo = await ProbeEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);
        Assert.True(origVideo.HasAudio);

        var draft = EditDraftState.CreateInitial(doc);
        for (int i = 2; i < 12; i++)
            draft = draft.WithToggleDeleteFrame(i);

        Assert.Contains(EditDraftChangeKind.DeletedFrames, draft.Evaluate(doc).ChangeKinds);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_deleted_frames.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));

        VideoFacts outVideo = await ProbeEmbeddedVideoAsync(result.OutputImagePath, ws.RootDirectory);
        Assert.True(outVideo.DurationSeconds < origVideo.DurationSeconds - 0.15,
            $"Expected shorter video after deleting 10 frames: orig={origVideo.DurationSeconds:F3}s, out={outVideo.DurationSeconds:F3}s");
        Assert.True(outVideo.HasAudio);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_InsertFreezeAndExternalImage_IncreasesDuration()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);
        VideoFacts origVideo = await ProbeEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);

        // 提取一张干净的静态图作为外部插入图片
        string cleanCoverPath = Path.Combine(ws.RootDirectory, "clean_cover.jpg");
        var cleanAttempt = await NativeMediaService.TryEditImageAsync(
            doc.PrimaryPath,
            cleanCoverPath,
            new NativeMediaService.EditImageOptions { Quality = 95 });
        Assert.True(cleanAttempt.Succeeded);

        var draft = EditDraftState.CreateInitial(doc)
            .WithInsertedFrame(new EditInsertedFrame
            {
                AfterFrameIndex = 2,
                ImagePath = cleanCoverPath,
                DurationUs = 400_000,
                IsFreezeCopy = true
            })
            .WithInsertedFrame(new EditInsertedFrame
            {
                AfterFrameIndex = 5,
                ImagePath = cleanCoverPath,
                DurationUs = 400_000,
                IsFreezeCopy = false
            });

        Assert.Contains(EditDraftChangeKind.InsertedFrames, draft.Evaluate(doc).ChangeKinds);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_inserted_frames.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));

        VideoFacts outVideo = await ProbeEmbeddedVideoAsync(result.OutputImagePath, ws.RootDirectory);
        Assert.True(outVideo.DurationSeconds > origVideo.DurationSeconds + 0.45,
            $"Expected longer video after inserting 800ms: orig={origVideo.DurationSeconds:F3}s, out={outVideo.DurationSeconds:F3}s");
        Assert.True(outVideo.HasAudio);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_SingleFrameImageReplacement_ReplacesTargetFrameAndPreservesSource()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        string extractedFrame = Path.Combine(ws.RootDirectory, "frame3_orig.jpg");
        using var neutralWs = MediaWorkspace.TryCreate().Workspace!;
        var prep = await new NeutralMediaService().TryCreateNeutralBundleAsync(
            doc.PrimaryPath,
            null,
            neutralWs,
            SplitMediaRequirements.Get(SplitMediaFormat.KeepSource),
            PreservationPolicy.BestEffort);
        Assert.True(prep.Succeeded);
        var extract = await NativeMediaService.TryExtractVideoFrameAsync(
            prep.Bundle!.MotionVideo!.Path,
            extractedFrame,
            ImageContainer.Jpeg,
            targetPtsUs: 0,
            targetFrameIndex: 3,
            metadataSourceImagePath: doc.PrimaryPath,
            maxDimension: 0,
            quality: 95);
        Assert.True(extract.Succeeded);

        string flippedTmp = Path.Combine(ws.RootDirectory, "flipped_frame3.jpg");
        var imgEdit = await NativeMediaService.TryEditImageAsync(
            extractedFrame,
            flippedTmp,
            new NativeMediaService.EditImageOptions { FlipHorizontal = true, Quality = 95 });
        Assert.True(imgEdit.Succeeded);

        var draft = EditDraftState.CreateInitial(doc)
            .WithExternallyEditedFrame(3, flippedTmp);
        Assert.Contains(EditDraftChangeKind.ExternalFrameEdits, draft.Evaluate(doc).ChangeKinds);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_replaced_frame3.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));

        VideoFacts outVideo = await ProbeEmbeddedVideoAsync(result.OutputImagePath, ws.RootDirectory);
        Assert.True(outVideo.DurationSeconds > 0.5);
        Assert.True(outVideo.HasAudio);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_MuteAudioRanges_SilencesTargetWaveformSliceWhilePreservingDurationAndSource()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        VideoFacts origVideo = await ProbeEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);
        Assert.True(origVideo.HasAudio);
        long totalUs = (long)Math.Round(origVideo.DurationSeconds * 1_000_000.0);
        long muteStartUs = Math.Clamp(totalUs / 4, 100_000L, totalUs - 300_000L);
        long muteEndUs = Math.Clamp((totalUs * 3) / 4, muteStartUs + 200_000L, totalUs - 50_000L);

        var draft = EditDraftState.CreateInitial(doc)
            .WithMutedAudioRanges([new TimelineAudioRange(muteStartUs, muteEndUs)], totalUs);

        var eval = draft.Evaluate(doc);
        Assert.True(eval.HasAudioChange);
        Assert.Contains(EditDraftChangeKind.MutedAudioRanges, eval.ChangeKinds);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_local_audio_muted.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));

        var outFacts = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.True(outFacts.MotionVideo is { IsPresent: true, ByteLength: > 0 });
        var mv = outFacts.MotionVideo!;
        string extractedOutVideo = Path.Combine(ws.RootDirectory, "out_muted_check.mp4");
        await using (var src = new FileStream(result.OutputImagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        await using (var dst = new FileStream(extractedOutVideo, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            src.Position = mv.ByteOffset;
            byte[] buf = new byte[64 * 1024];
            long rem = mv.ByteLength;
            while (rem > 0)
            {
                int n = await src.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, rem)));
                if (n <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n));
                rem -= n;
            }
        }

        VideoFacts outVideo = await NativeMediaService.ProbeVideoAsync(extractedOutVideo, CancellationToken.None);
        Assert.True(outVideo.HasAudio);
        Assert.InRange(Math.Abs(outVideo.DurationSeconds - origVideo.DurationSeconds), 0.0, 0.12);

        float[] peaks = await NativeMediaService.TryExtractAudioWaveformAsync(extractedOutVideo, bucketCount: 100, CancellationToken.None);
        Assert.NotEmpty(peaks);
        // Middle buckets strictly inside [muteStartUs..muteEndUs] (around bucket 40..60) must be near silent!
        for (int b = 42; b <= 58 && b < peaks.Length; b++)
        {
            Assert.True(peaks[b] < 0.06f, $"Expected muted audio bucket #{b} to be near zero, got {peaks[b]:F4}");
        }

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }
}
