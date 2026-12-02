using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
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

        // 提取一张真实图作为外部插入图片
        using var extService = new ExternalEditSessionService();
        var coverSession = await extService.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
        {
            Document = doc,
            Draft = EditDraftState.CreateInitial(doc),
            TargetKind = ExternalEditTargetKind.CoverImage,
            SessionRootOverride = Path.Combine(ws.RootDirectory, "ext")
        });

        var draft = EditDraftState.CreateInitial(doc)
            .WithInsertedFrame(new EditInsertedFrame
            {
                AfterFrameIndex = 2,
                ImagePath = coverSession.WorkingFilePath,
                DurationUs = 400_000,
                IsFreezeCopy = true
            })
            .WithInsertedFrame(new EditInsertedFrame
            {
                AfterFrameIndex = 5,
                ImagePath = coverSession.WorkingFilePath,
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
    public async Task SaveCopyAsync_SingleFrameExternalEdit_ReplacesTargetFrameAndPreservesSource()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        using var extService = new ExternalEditSessionService();
        var frameSession = await extService.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
        {
            Document = doc,
            Draft = EditDraftState.CreateInitial(doc),
            TargetKind = ExternalEditTargetKind.SingleFrame,
            FrameIndex = 3,
            DebounceMs = 80,
            SessionRootOverride = Path.Combine(ws.RootDirectory, "ext")
        });
        Assert.True(File.Exists(frameSession.WorkingFilePath));

        string flippedTmp = Path.Combine(ws.RootDirectory, "flipped_frame3.jpg");
        var imgEdit = await NativeMediaService.TryEditImageAsync(
            frameSession.WorkingFilePath,
            flippedTmp,
            new NativeMediaService.EditImageOptions { FlipHorizontal = true, Quality = 95 });
        Assert.True(imgEdit.Succeeded);
        File.Move(flippedTmp, frameSession.WorkingFilePath, overwrite: true);

        ExternalEditRevisionEventArgs? rev = await frameSession.CheckForChangesNowAsync();
        Assert.NotNull(rev);

        var draft = EditDraftState.CreateInitial(doc)
            .WithExternallyEditedFrame(3, rev!.SnapshotPath);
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
}
