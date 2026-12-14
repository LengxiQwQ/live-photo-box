using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class EditImageSequenceTests
{
    private static string WriteSolidBmp(string path, int width, int height, byte r, byte g, byte b)
    {
        int rowStride = ((width * 3) + 3) & ~3;
        int pixelDataSize = rowStride * height;
        int fileSize = 54 + pixelDataSize;
        byte[] data = new byte[fileSize];

        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(data, 2);
        BitConverter.GetBytes(54).CopyTo(data, 10);
        BitConverter.GetBytes(40).CopyTo(data, 14);
        BitConverter.GetBytes(width).CopyTo(data, 18);
        BitConverter.GetBytes(height).CopyTo(data, 22);
        BitConverter.GetBytes((short)1).CopyTo(data, 26);
        BitConverter.GetBytes((short)24).CopyTo(data, 28);
        BitConverter.GetBytes(pixelDataSize).CopyTo(data, 34);

        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + y * rowStride;
            for (int x = 0; x < width; x++)
            {
                data[rowStart + x * 3 + 0] = b;
                data[rowStart + x * 3 + 1] = g;
                data[rowStart + x * 3 + 2] = r;
            }
        }

        File.WriteAllBytes(path, data);
        return path;
    }

    [Fact]
    public async Task DiscoverCandidatesAsync_MultipleNonLiveImages_CreatesNaturalSortedImageSequence()
    {
        using var ws = new TestFixtureWorkspace();
        string f10 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "frame_10.bmp"), 64, 48, 255, 0, 0);
        string f2 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "frame_2.bmp"), 64, 48, 0, 255, 0);
        string f1 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "frame_1.bmp"), 64, 48, 0, 0, 255);

        var pipeline = new EditOpenPipeline();
        var candidates = await pipeline.DiscoverCandidatesAsync([f10, f2, f1], CancellationToken.None);

        Assert.Single(candidates);
        var candidate = candidates[0];
        Assert.NotNull(candidate.SequenceImagePaths);
        Assert.Equal(3, candidate.SequenceImagePaths!.Count);
        Assert.Equal(f1, candidate.SequenceImagePaths[0]);
        Assert.Equal(f2, candidate.SequenceImagePaths[1]);
        Assert.Equal(f10, candidate.SequenceImagePaths[2]);

        bool opened = await pipeline.OpenMediaAsync(new EditOpenRequest(candidate.PrimaryPath)
        {
            SequenceImagePaths = candidate.SequenceImagePaths
        }, CancellationToken.None);
        Assert.True(opened);
        Assert.NotNull(pipeline.CurrentDocument);
        Assert.Equal(EditMediaKind.ImageSequence, pipeline.CurrentDocument!.MediaKind);
        Assert.Equal(3, pipeline.CurrentDocument.SequenceImagePaths.Count);
    }

    [Fact]
    public void TimelineProjection_SetStaticClipsDuration_UpdatesTargetClipsAndClamps()
    {
        var c1 = TimelineVideoClip.CreateExternalImage("a.bmp", 500_000L);
        var c2 = TimelineVideoClip.CreateExternalImage("b.bmp", 500_000L);
        var videos = ImmutableList.Create(c1, c2);
        var audios = ImmutableList<TimelineAudioClip>.Empty;

        var res = TimelineProjection.SetStaticClipsDuration(videos, audios, new HashSet<Guid> { c2.ClipId }, 150_000L);
        Assert.True(res.Changed);
        Assert.Equal(500_000L, res.VideoClips[0].DurationUs);
        Assert.Equal(150_000L, res.VideoClips[1].DurationUs);

        var clamped = TimelineProjection.SetStaticClipsDuration(res.VideoClips, res.AudioClips, new HashSet<Guid> { c1.ClipId }, 5_000L);
        Assert.True(clamped.Changed);
        Assert.Equal(20_000L, clamped.VideoClips[0].DurationUs);
    }

    [Fact]
    public void Sequence_DefaultTimingAndScaling_AreStableAcrossTenFrames()
    {
        foreach (int count in new[] { 10, 11 })
        {
            var doc = EditDocument.FromImageSequence(Enumerable.Range(1, count).Select(i => $"{i}.png").ToArray());
            Assert.Equal(100_000L, doc.ImageFrameDurationUs);
        }
        var clips = ImmutableList.Create(
            TimelineVideoClip.CreateExternalImage("one.png", 100_000),
            TimelineVideoClip.CreateExternalImage("two.png", 500_000),
            TimelineVideoClip.CreateExternalImage("three.png", 200_000));
        var scaled = TimelineProjection.ScaleImageDurations(clips, 1.6);
        Assert.Equal(new long[] { 200_000, 1_000_000, 400_000 }, scaled.Select(c => c.DurationUs));
        Assert.Equal(clips.Select(c => c.ClipId), scaled.Select(c => c.ClipId));
        var shortClips = TimelineProjection.ScaleImageDurations(clips, 0.09);
        Assert.Equal(90_000L, shortClips.Sum(c => c.DurationUs));
        Assert.All(shortClips, c => Assert.True(c.DurationUs >= 20_000L));
        Assert.All(TimelineProjection.ScaleImageDurations(clips, 80), c => Assert.Equal(10_000_000L, c.DurationUs));
    }

    [Fact]
    public async Task Sequence_CoverOnlyAndReplacement_UseCurrentAssets()
    {
        using var ws = new TestFixtureWorkspace();
        string FileIn(string name) => Path.Combine(ws.RootDirectory, name);
        var red = WriteSolidBmp(FileIn("r.bmp"), 160, 120, 220, 40, 40);
        var green = WriteSolidBmp(FileIn("g.bmp"), 160, 120, 40, 220, 40);
        var doc = EditDocument.FromImageSequence([red, green], 160, 120);
        var draft = EditDraftState.CreateInitial(doc).WithCoverClip(Guid.NewGuid(), 100_000L);
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc, Draft = draft, OutputImagePath = FileIn("cover.jpg")
        });
        Assert.Equal(100_000L, result.AppliedKeyPhotoTimestampUs);
        var edited = draft.WithTrimRange(30_000, 90_000).WithReplacedCover(green)
            .WithRotationDelta(90).WithAudio(50, false)
            .WithTimelineClips(ImmutableList.Create(TimelineVideoClip.CreateExternalImage(red)), []);
        var replaced = edited.WithReplacedVideo("edited.mov");
        Assert.False(replaced.UsesImageSequence(doc));
        Assert.Equal(green, replaced.ReplacedCoverPath);
        Assert.Empty(replaced.VideoClips);
        Assert.Null(replaced.TrimStartUs);
        Assert.Equal(100, replaced.VolumePercent);
        Assert.Equal(0, replaced.RotationDegrees);
        Assert.Throws<FileNotFoundException>(() => replaced.ValidateAssets(doc));
        var mixed = edited.WithTimelineClips(edited.VideoClips.Add(
            TimelineVideoClip.CreateExternalVideo("other.mov", 600_000L)), []);
        Assert.False(mixed.UsesImageSequence(doc));
    }

    [Fact]
    public async Task RelinkMissingFirstImage_KeepsTimingAndCoverAndSaves()
    {
        using var ws = new TestFixtureWorkspace();
        string missing = Path.Combine(ws.RootDirectory, "missing.bmp");
        string moved = WriteSolidBmp(Path.Combine(ws.RootDirectory, "moved.bmp"), 160, 120, 220, 40, 40);
        string other = WriteSolidBmp(Path.Combine(ws.RootDirectory, "other.bmp"), 160, 120, 40, 220, 40);
        var doc = EditDocument.FromImageSequence([missing, other], 160, 120);
        var first = TimelineVideoClip.CreateExternalImage(missing, 200_000);
        var second = TimelineVideoClip.CreateExternalImage(other, 500_000);
        var before = EditDraftState.CreateInitial(doc).WithTimelineClips([first, second], [])
            .WithCoverClip(second.ClipId, 200_000);
        Assert.Equal(missing, Assert.Throws<FileNotFoundException>(() => before.ValidateAssets(doc)).FileName);
        var after = before.RelinkAsset(missing, moved);
        after.ValidateAssets(doc);
        Assert.Equal(missing, before.VideoClips[0].AssetPath);
        Assert.Equal(first.ClipId, after.VideoClips[0].ClipId);
        Assert.Equal(500_000, after.VideoClips[1].DurationUs);
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc, Draft = after, OutputImagePath = Path.Combine(ws.RootDirectory, "saved.jpg")
        });
        Assert.Equal(200_000L, result.AppliedKeyPhotoTimestampUs);
    }

    [Fact]
    public async Task SaveCopyAsync_ImageSequence_ToGoogleV2AndAppleLivePhoto_ProducesValidLivePhotos()
    {
        using var ws = new TestFixtureWorkspace();
        string f1 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "seq_1.bmp"), 160, 120, 220, 40, 40);
        string f2 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "seq_2.bmp"), 120, 160, 40, 220, 40);
        string f3 = WriteSolidBmp(Path.Combine(ws.RootDirectory, "seq_3.bmp"), 160, 120, 40, 40, 220);

        var doc = EditDocument.FromImageSequence([f1, f2, f3], 160, 120);
        var c1 = TimelineVideoClip.CreateExternalImage(f1, 250_000L);
        var c2 = TimelineVideoClip.CreateExternalImage(f2, 500_000L);
        var c3 = TimelineVideoClip.CreateExternalImage(f3, 250_000L);

        // 1. Save as Google Motion Photo V2 (JPEG+MP4) with frame #2 as cover and ContainLetterbox
        var draftV2 = EditDraftState.CreateInitial(doc)
            .WithTimelineClips(ImmutableList.Create(c1, c2, c3), ImmutableList<TimelineAudioClip>.Empty)
            .WithCoverClip(c2.ClipId, 250_000L)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outV2 = Path.Combine(ws.RootDirectory, "out_seq_v2.jpg");
        var resV2 = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draftV2,
            OutputImagePath = outV2,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(resV2.OutputImagePath));
        Assert.Equal(250_000L, resV2.AppliedKeyPhotoTimestampUs);
        var v2Facts = await new SourceInspector().InspectAsync(resV2.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, v2Facts.Protocol);
        Assert.True(v2Facts.PrimaryImage.IsPresent);
        Assert.True(v2Facts.MotionVideo is { IsPresent: true, ByteLength: > 0 });

        // 2. Save as Apple Live Photo (JPEG+MOV) with CoverCrop
        var draftApple = draftV2
            .WithCanvasFitMode(SequenceCanvasFitMode.CoverCrop)
            .WithTargetOutput(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov);

        string outApple = Path.Combine(ws.RootDirectory, "out_seq_apple.jpg");
        var resApple = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draftApple,
            OutputImagePath = outApple,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(resApple.OutputImagePath));
        Assert.NotNull(resApple.OutputVideoPath);
        Assert.True(File.Exists(resApple.OutputVideoPath!));
        var appleFacts = await new SourceInspector().InspectAsync(resApple.OutputImagePath, resApple.OutputVideoPath, CancellationToken.None);
        Assert.Equal(SourceProtocol.AppleLivePhoto, appleFacts.Protocol);
        Assert.True(appleFacts.MotionVideo is { IsPresent: true, ByteLength: > 0 });
    }
}
