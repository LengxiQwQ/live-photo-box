using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Media;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

[Trait("Category", "EditSavePipeline")]
public sealed class EditSavePipelineTests
{
    [Theory]
    [InlineData(SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, ImageContainer.Heic, VideoContainer.Mov, TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMov)]
    [InlineData(SourceProtocol.OppoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.VivoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.VivoLegacyDualFile, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.SamsungMotionPhotoJpeg, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic, VideoContainer.Mp4, TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4)]
    [InlineData(SourceProtocol.HuaweiMovingPhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.HonorMovingPhoto, ImageContainer.Heic, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4)]
    [InlineData(SourceProtocol.AppleLivePhoto, ImageContainer.Heic, VideoContainer.Mov, TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov)]
    public void ResolveOutputProfile_KeepOriginal_MapsAllKnownSourceProtocols(
        SourceProtocol sourceProtocol,
        ImageContainer img,
        VideoContainer vid,
        TargetProtocol expectedTarget,
        OutputMediaFormat expectedFormat)
    {
        OutputProfile profile = EditSavePipeline.ResolveOutputProfile(
            sourceProtocol, img, vid, requestedProtocol: null, requestedFormat: null);

        Assert.Equal(expectedTarget, profile.TargetProtocol);
        Assert.Equal(expectedFormat, profile.Format);
    }

    [Fact]
    public void ResolveOutputProfile_ExplicitTargetProtocol_RespectsValidFormatAndFallsBackSafely()
    {
        OutputProfile appleHeic = EditSavePipeline.ResolveOutputProfile(
            SourceProtocol.OppoLivePhoto,
            ImageContainer.Jpeg,
            VideoContainer.Mp4,
            TargetProtocol.AppleLivePhoto,
            OutputMediaFormat.HeicMov);
        Assert.Equal(TargetProtocol.AppleLivePhoto, appleHeic.TargetProtocol);
        Assert.Equal(OutputMediaFormat.HeicMov, appleHeic.Format);
        Assert.Equal(".heic", EditSavePipeline.GetRecommendedOutputExtension(appleHeic));

        // Incompatible format for OPPO (HeicMov is unsupported) -> safely falls back to JpegMp4.
        OutputProfile oppoFallback = EditSavePipeline.ResolveOutputProfile(
            SourceProtocol.AppleLivePhoto,
            ImageContainer.Heic,
            VideoContainer.Mov,
            TargetProtocol.OppoLivePhoto,
            OutputMediaFormat.HeicMov);
        Assert.Equal(TargetProtocol.OppoLivePhoto, oppoFallback.TargetProtocol);
        Assert.Equal(OutputMediaFormat.JpegMp4, oppoFallback.Format);
        Assert.Equal(".jpg", EditSavePipeline.GetRecommendedOutputExtension(oppoFallback));
    }

    [Fact]
    public async Task SaveCopyAsync_RejectsInPlaceOverwriteOfSourceOrReplacedAssets()
    {
        using var ws = new TestFixtureWorkspace();
        string srcImg = Path.Combine(ws.RootDirectory, "src.jpg");
        string srcVid = Path.Combine(ws.RootDirectory, "src.mov");
        string repCover = Path.Combine(ws.RootDirectory, "rep_cover.jpg");
        string repVid = Path.Combine(ws.RootDirectory, "rep_vid.mp4");
        byte[] sentinel = [0xFF, 0xD8, 0xFF, 0xD9];

        await File.WriteAllBytesAsync(srcImg, sentinel);
        await File.WriteAllBytesAsync(srcVid, [0x00, 0x00, 0x00, 0x18]);
        await File.WriteAllBytesAsync(repCover, sentinel);
        await File.WriteAllBytesAsync(repVid, [0x00, 0x00, 0x00, 0x18]);

        var doc = EditDocument.FromLivePhoto(
            srcImg, srcVid, LivePhotoType.DualFile, LivePhotoProtocolType.Apple, SourceProtocol.AppleLivePhoto, EditPairState.Complete);
        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedCover(repCover)
            .WithReplacedVideo(repVid);

        foreach (string forbiddenTarget in new[] { srcImg, srcVid, repCover, repVid })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => EditSavePipeline.SaveCopyAsync(new EditSaveRequest
            {
                Document = doc,
                Draft = draft,
                OutputImagePath = forbiddenTarget,
                OverwriteExisting = true
            }, CancellationToken.None));
        }
    }

    [Fact]
    public async Task SaveCopyAsync_UnsupportedStaticPhotoWithoutVideo_ThrowsInvalidData()
    {
        using var ws = new TestFixtureWorkspace();
        string staticJpg = Path.Combine(ws.RootDirectory, "static_only.jpg");
        await File.WriteAllBytesAsync(staticJpg, P9TargetTestInputs.Image);
        var doc = EditDocument.FromPhoto(staticJpg, 64, 64, ImageContainer.Jpeg);

        await Assert.ThrowsAsync<InvalidDataException>(() => EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = EditDraftState.CreateInitial(doc),
            OutputImagePath = Path.Combine(ws.RootDirectory, "out.jpg"),
            OverwriteExisting = false
        }, CancellationToken.None));
    }

    [Fact]
    public async Task SaveCopyAsync_StaticPhotoWithReplacedVideo_SynthesizesLivePhotoCopy()
    {
        using var ws = new TestFixtureWorkspace();
        string staticJpg = Path.Combine(ws.RootDirectory, "static.jpg");
        string repVideo = Path.Combine(ws.RootDirectory, "motion.mp4");
        await File.WriteAllBytesAsync(staticJpg, P9TargetTestInputs.Image);
        await File.WriteAllBytesAsync(repVideo, P9TargetTestInputs.Video);

        var doc = EditDocument.FromPhoto(staticJpg, 64, 64, ImageContainer.Jpeg);
        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedVideo(repVideo)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outPath = Path.Combine(ws.RootDirectory, "static_plus_video.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, result.AppliedProfile.TargetProtocol);

        var reinspected = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, reinspected.Protocol);
        Assert.True(reinspected.PrimaryImage.IsPresent);
        Assert.True(reinspected.MotionVideo is { IsPresent: true });
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_RealSample_ChangeCoverAndConvertProtocol_ProducesValidLivePhotoCopy()
    {
        using var ws = new TestFixtureWorkspace();
        string oppoPath = TestSampleResolver.ResolveSample("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(oppoPath);

        var facts = await new SourceInspector().InspectAsync(oppoPath, null, CancellationToken.None);
        var doc = EditDocumentMapper.FromInspectedFacts(
            oppoPath, null, LivePhotoType.SingleFileJpeg, EditPairState.NotApplicable, facts);

        var draft = EditDraftState.CreateInitial(doc)
            .WithCoverFrame(10, 500_000)
            .WithTargetOutput(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_to_gv2_cover500ms.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, result.AppliedProfile.TargetProtocol);
        Assert.NotNull(result.AppliedKeyPhotoTimestampUs);
        Assert.True(result.AppliedKeyPhotoTimestampUs > 0);

        var reinspected = await new SourceInspector().InspectAsync(result.OutputImagePath, null, CancellationToken.None);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, reinspected.Protocol);
        Assert.True(reinspected.PrimaryImage.IsPresent);
        Assert.True(reinspected.MotionVideo is { IsPresent: true });
        Assert.InRange(
            Math.Abs(reinspected.Timing.CoverTimestampUs - result.AppliedKeyPhotoTimestampUs!.Value),
            0L,
            50L);

        await ws.AssertSourceUnmodifiedAsync(oppoPath, srcHashBefore);
    }
}
