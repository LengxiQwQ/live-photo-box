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
