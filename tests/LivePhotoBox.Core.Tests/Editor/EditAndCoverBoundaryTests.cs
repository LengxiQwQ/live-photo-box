using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Media;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

[Trait("Category", "EditSavePipeline")]
public sealed class EditAndCoverBoundaryTests
{
    [Theory]
    [InlineData(SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMp4, 1u, 3u)]
    [InlineData(SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg, VideoContainer.Mov, TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMov, 1u, 3u)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4, 1u, 3u)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, ImageContainer.Jpeg, VideoContainer.Mov, TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMov, 1u, 3u)]
    [InlineData(SourceProtocol.GoogleMotionPhotoV2, ImageContainer.Heic, VideoContainer.Mov, TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMov, 1u, 3u)]
    [InlineData(SourceProtocol.OppoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4, 1u, 3u)]
    [InlineData(SourceProtocol.VivoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4, 1u, 3u)]
    [InlineData(SourceProtocol.VivoLegacyDualFile, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4, 1u, 3u)]
    [InlineData(SourceProtocol.SamsungMotionPhotoJpeg, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4, 1u, 3u)]
    [InlineData(SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic, VideoContainer.Mp4, TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4, 1u, 3u)]
    [InlineData(SourceProtocol.HuaweiMovingPhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4, 1u, 3u)]
    [InlineData(SourceProtocol.HuaweiMovingPhoto, ImageContainer.Heic, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4, 1u, 3u)]
    [InlineData(SourceProtocol.HonorMovingPhoto, ImageContainer.Jpeg, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4, 2u, 3u)]
    [InlineData(SourceProtocol.HonorMovingPhoto, ImageContainer.Heic, VideoContainer.Mp4, TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4, 2u, 3u)]
    [InlineData(SourceProtocol.AppleLivePhoto, ImageContainer.Jpeg, VideoContainer.Mov, TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov, 1u, 3u)]
    [InlineData(SourceProtocol.AppleLivePhoto, ImageContainer.Heic, VideoContainer.Mov, TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov, 1u, 3u)]
    public void TryMapKeepOriginalProfile_MatchesResolveOutputProfileWithOptions_ForAllSupportedProtocols(
        SourceProtocol sourceProtocol,
        ImageContainer imageContainer,
        VideoContainer videoContainer,
        TargetProtocol expectedProtocol,
        OutputMediaFormat expectedFormat,
        uint expectedHuaweiVariant,
        uint expectedSamsungVariant)
    {
        var mapped = EditSavePipeline.TryMapKeepOriginalProfile(sourceProtocol, imageContainer, videoContainer);
        Assert.NotNull(mapped);

        var resolved = EditSavePipeline.ResolveOutputProfileWithOptions(
            sourceProtocol,
            imageContainer,
            videoContainer,
            requestedProtocol: null,
            requestedFormat: null);

        Assert.Equal(expectedProtocol, mapped.Value.Profile.TargetProtocol);
        Assert.Equal(expectedFormat, mapped.Value.Profile.Format);
        Assert.Equal((HuaweiTargetVariant)expectedHuaweiVariant, mapped.Value.Options.HuaweiVariant);
        Assert.Equal((SamsungTargetVariant)expectedSamsungVariant, mapped.Value.Options.SamsungVariant);

        Assert.Equal(mapped.Value.Profile, resolved.Profile);
        Assert.Equal(mapped.Value.Options, resolved.Options);
    }

    [Theory]
    [InlineData(SourceProtocol.Unknown, ImageContainer.Jpeg, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.NonLive, ImageContainer.Jpeg, OutputMediaFormat.JpegMp4)]
    [InlineData(SourceProtocol.NonLive, ImageContainer.Heic, OutputMediaFormat.HeicMov)]
    public void TryMapKeepOriginalProfile_ReturnsNullForNonLive_WhileResolveFallsBackToGoogleV2(
        SourceProtocol sourceProtocol,
        ImageContainer imageContainer,
        OutputMediaFormat expectedFallbackFormat)
    {
        Assert.Null(EditSavePipeline.TryMapKeepOriginalProfile(sourceProtocol, imageContainer, VideoContainer.Unknown));

        var resolved = EditSavePipeline.ResolveOutputProfileWithOptions(
            sourceProtocol,
            imageContainer,
            VideoContainer.Unknown,
            requestedProtocol: null,
            requestedFormat: null);

        Assert.Equal(TargetProtocol.GoogleMotionPhotoV2, resolved.Profile.TargetProtocol);
        Assert.Equal(expectedFallbackFormat, resolved.Profile.Format);
    }

    [Theory]
    [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov, LivePhotoProtocolType.Apple, SourceProtocol.AppleLivePhoto, ".MOV")]
    [InlineData(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4, LivePhotoProtocolType.Vivo, SourceProtocol.VivoLegacyDualFile, ".MP4")]
    public async Task SaveCopyAsync_DualFileTarget_RejectsCompanionVideoInPlaceOverwriteOfSourceVideo(
        TargetProtocol targetProtocol,
        OutputMediaFormat outputFormat,
        LivePhotoProtocolType uiProtocol,
        SourceProtocol sourceProtocol,
        string companionExt)
    {
        using var ws = new TestFixtureWorkspace();
        (string srcImage, string srcVideo, byte[] originalVideoBytes) = await CreateDualFilePairAsync(
            ws.RootDirectory, targetProtocol, outputFormat, companionExt);

        var doc = EditDocument.FromLivePhoto(
            srcImage,
            srcVideo,
            LivePhotoType.DualFile,
            uiProtocol,
            sourceProtocol,
            EditPairState.Complete);
        var draft = EditDraftState.CreateInitial(doc);

        // Output image path differs from srcImage (.heic vs .jpg), but derived companion video collides with srcVideo.
        string collidingOutputImage = Path.ChangeExtension(srcImage, ".heic");

        await Assert.ThrowsAsync<InvalidOperationException>(() => EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = collidingOutputImage,
            OverwriteExisting = true
        }, CancellationToken.None));

        Assert.Equal(originalVideoBytes, await File.ReadAllBytesAsync(srcVideo));
        Assert.False(File.Exists(collidingOutputImage));
    }

    [Fact]
    public async Task SaveCopyAsync_DualFileTarget_RejectsCompanionVideoOverwriteOfReplacedVideo()
    {
        using var ws = new TestFixtureWorkspace();
        string staticJpg = Path.Combine(ws.RootDirectory, "static.jpg");
        string outputImage = Path.Combine(ws.RootDirectory, "edited_copy.jpg");
        string replacedVideo = Path.Combine(ws.RootDirectory, "edited_copy.MP4");

        await File.WriteAllBytesAsync(staticJpg, P9TargetTestInputs.Image);
        byte[] originalVideoBytes = P9TargetTestInputs.Video;
        await File.WriteAllBytesAsync(replacedVideo, originalVideoBytes);

        var doc = EditDocument.FromPhoto(staticJpg, 64, 64, ImageContainer.Jpeg);
        var draft = EditDraftState.CreateInitial(doc)
            .WithReplacedVideo(replacedVideo)
            .WithTargetOutput(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4);

        await Assert.ThrowsAsync<InvalidOperationException>(() => EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outputImage,
            OverwriteExisting = true
        }, CancellationToken.None));

        Assert.Equal(originalVideoBytes, await File.ReadAllBytesAsync(replacedVideo));
        Assert.False(File.Exists(outputImage));
    }

    [Theory]
    [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov, LivePhotoProtocolType.Apple, ".MOV")]
    [InlineData(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4, LivePhotoProtocolType.Vivo, ".MP4")]
    public async Task ChangeCoverAsync_DualFileTarget_RejectsDerivedCompanionVideoInPlaceOverwrite(
        TargetProtocol targetProtocol,
        OutputMediaFormat outputFormat,
        LivePhotoProtocolType uiProtocol,
        string companionExt)
    {
        using var ws = new TestFixtureWorkspace();
        (string srcImage, string srcVideo, byte[] originalVideoBytes) = await CreateDualFilePairAsync(
            ws.RootDirectory, targetProtocol, outputFormat, companionExt);

        // Output image path differs from srcImage, OutputVideoPath is null, and derived companion video collides with srcVideo.
        string collidingOutputImage = Path.ChangeExtension(srcImage, ".heic");

        await Assert.ThrowsAsync<InvalidOperationException>(() => CoverChangeService.ChangeCoverAsync(new CoverChangeRequest
        {
            ImagePath = srcImage,
            VideoPath = srcVideo,
            LivePhotoType = LivePhotoType.DualFile,
            Protocol = uiProtocol,
            TimestampUs = 0,
            OutputImagePath = collidingOutputImage,
            OutputVideoPath = null,
            OverwriteExisting = true
        }, CancellationToken.None));

        Assert.Equal(originalVideoBytes, await File.ReadAllBytesAsync(srcVideo));
        Assert.False(File.Exists(collidingOutputImage));
    }

    private static async Task<(string ImagePath, string VideoPath, byte[] VideoBytes)> CreateDualFilePairAsync(
        string rootDirectory,
        TargetProtocol targetProtocol,
        OutputMediaFormat outputFormat,
        string companionExt)
    {
        string bundleDir = Path.Combine(rootDirectory, "bundle");
        string pairDir = Path.Combine(rootDirectory, "pair");
        Directory.CreateDirectory(bundleDir);
        Directory.CreateDirectory(pairDir);

        var bundle = P9TargetTestInputs.Bundle(
            bundleDir,
            cover: 0,
            mov: targetProtocol == TargetProtocol.AppleLivePhoto);
        string srcImage = Path.Combine(pairDir, "photo.jpg");
        var receipt = await StructuredTargetWriterService.WriteAsync(
            bundle,
            OutputProfile.Create(targetProtocol, outputFormat),
            srcImage,
            pairDir,
            overwriteExisting: false,
            CancellationToken.None);

        string srcVideo = Assert.IsType<string>(receipt.VideoPath);
        Assert.Equal(Path.ChangeExtension(srcImage, companionExt), srcVideo, ignoreCase: true);
        byte[] originalVideoBytes = await File.ReadAllBytesAsync(srcVideo);
        return (srcImage, srcVideo, originalVideoBytes);
    }
}
