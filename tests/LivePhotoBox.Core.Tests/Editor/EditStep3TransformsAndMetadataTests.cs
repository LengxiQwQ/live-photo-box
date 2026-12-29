using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ImageMagick;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class EditStep3TransformsAndMetadataTests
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
        if (mv.Width > 0 && mv.Height > 0 && mv.DurationSeconds > 0)
            return mv;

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

    private static (uint Width, uint Height) ReadVisualImageDimensions(string imagePath)
    {
        using var img = new MagickImage(imagePath);
        img.AutoOrient();
        return ((uint)img.Width, (uint)img.Height);
    }

    private static (bool HasCamera, bool HasGps, string? DateOriginal) ReadExifSummary(string imagePath)
    {
        using var img = new MagickImage(imagePath);
        IExifProfile? exif = img.GetExifProfile();
        if (exif is null)
            return (false, false, null);

        string? make = exif.GetValue(ExifTag.Make)?.Value;
        string? model = exif.GetValue(ExifTag.Model)?.Value;
        bool hasCamera = !string.IsNullOrWhiteSpace(make) || !string.IsNullOrWhiteSpace(model);

        bool hasGps = exif.GetValue(ExifTag.GPSLatitude) is not null ||
                      exif.GetValue(ExifTag.GPSLongitude) is not null;

        string? dateOrig = exif.GetValue(ExifTag.DateTimeOriginal)?.Value
                           ?? exif.GetValue(ExifTag.DateTime)?.Value;
        return (hasCamera, hasGps, dateOrig);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_TrimAndRemoveAudio_ProducesShorterMutedCopyAndPreservesSource()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        VideoFacts origVideo = await ProbeEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);
        long originalDurationUs = (long)Math.Round(origVideo.DurationSeconds * 1_000_000.0);
        Assert.True(originalDurationUs > 600_000, $"Expected >600ms duration, got {originalDurationUs}");

        long trimStartUs = 250_000;
        long trimEndUs = Math.Min(originalDurationUs - 150_000, trimStartUs + 700_000);
        Assert.True(trimEndUs > trimStartUs + 200_000);

        var trimmedClip = TimelineVideoClip.CreateSource(trimStartUs, trimEndUs, originalDurationUs);
        var draft = EditDraftState.CreateInitial(doc)
            .WithTimelineClips([trimmedClip], [])
            .WithAudio(100, removeAudioTrack: true);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_trimmed_muted.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));

        VideoFacts outVideo = await ProbeEmbeddedVideoAsync(result.OutputImagePath, ws.RootDirectory);
        long actualDurationUs = (long)Math.Round(outVideo.DurationSeconds * 1_000_000.0);
        long expectedUs = trimEndUs - trimStartUs;
        Assert.InRange(actualDurationUs, expectedUs - 200_000, expectedUs + 250_000);
        Assert.True(actualDurationUs < originalDurationUs);
        Assert.False(outVideo.HasAudio);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_Rotate90AndFlipHorizontal_SwapsPrimaryAndVideoDimensions()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        var (origImgW, origImgH) = ReadVisualImageDimensions(doc.PrimaryPath);
        VideoFacts origVideo = await ProbeEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);
        bool origVideoSwap = origVideo.RotationDegrees is 90 or 270;
        uint origDispVidW = origVideoSwap ? origVideo.Height : origVideo.Width;
        uint origDispVidH = origVideoSwap ? origVideo.Width : origVideo.Height;
        Assert.True(origImgW > 0 && origImgH > 0);
        Assert.True(origDispVidW > 0 && origDispVidH > 0);

        var draft = EditDraftState.CreateInitial(doc)
            .WithRotationDelta(90)
            .WithToggleFlipHorizontal();

        string outPath = Path.Combine(ws.RootDirectory, "oppo_rot90_fliph.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));

        var (outImgW, outImgH) = ReadVisualImageDimensions(result.OutputImagePath);
        Assert.Equal(origImgH, outImgW);
        Assert.Equal(origImgW, outImgH);

        VideoFacts outVideo = await ProbeEmbeddedVideoAsync(result.OutputImagePath, ws.RootDirectory);
        bool outVideoSwap = outVideo.RotationDegrees is 90 or 270;
        uint outDispVidW = outVideoSwap ? outVideo.Height : outVideo.Width;
        uint outDispVidH = outVideoSwap ? outVideo.Width : outVideo.Height;
        Assert.Equal(origDispVidH, outDispVidW);
        Assert.Equal(origDispVidW, outDispVidH);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Theory]
    [InlineData("苹果双文件.HEIC")]
    [InlineData("三星.heic")]
    [Trait("Category", "RealSamples")]
    public async Task ExportRotatedHeicWithAuxiliary_SavesUsablePrimaryWithoutTouchingSource(string sampleName)
    {
        using var ws = new TestFixtureWorkspace();
        string source = TestSampleResolver.ResolveSample(sampleName);
        string sourceHash = await ws.ComputeFileSha256Async(source);
        var (sourceGraph, sourceError, sourceAuxiliary) = W3NativeHeif.Enumerate(await File.ReadAllBytesAsync(source));
        Assert.True(sourceGraph == NativeResult.Ok, sourceError);
        Assert.NotEmpty(sourceAuxiliary);
        var original = await NativeMediaService.DecodeHeicPrimaryAsync(source);

        string output = Path.Combine(ws.RootDirectory, "rotated.heic");
        var result = await NativeMediaService.TryEditImageAsync(source, output,
            new NativeMediaService.EditImageOptions { RotationDegrees = 90, Quality = 95 });
        Assert.True(result.Succeeded, result.Diagnostic);
        var rotated = await NativeMediaService.DecodeHeicPrimaryAsync(output);
        Assert.Equal(original.Width, rotated.Height);
        Assert.Equal(original.Height, rotated.Width);
        var (outputGraph, outputError, outputAuxiliary) = W3NativeHeif.Enumerate(await File.ReadAllBytesAsync(output));
        Assert.True(outputGraph == NativeResult.Ok, outputError);
        Assert.Empty(outputAuxiliary);

        await ws.AssertSourceUnmodifiedAsync(source, sourceHash);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_VolumeScale50Percent_PreservesAudioStream()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        VideoFacts origVideo = await ProbeEmbeddedVideoAsync(doc.PrimaryPath, ws.RootDirectory);
        Assert.True(origVideo.HasAudio);

        var draft = EditDraftState.CreateInitial(doc)
            .WithAudio(50, removeAudioTrack: false);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_vol50.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));
        VideoFacts outVideo = await ProbeEmbeddedVideoAsync(result.OutputImagePath, ws.RootDirectory);
        Assert.True(outVideo.HasAudio);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_MetadataOverrideAndStrip_UpdatesExifInCopyAndPreservesSource()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        var overrideDate = new DateTime(2025, 11, 22, 13, 45, 56, DateTimeKind.Local);
        var draft = EditDraftState.CreateInitial(doc)
            .WithMetadataChanges(overrideDate, stripGps: true, stripCamera: true);

        string outPath = Path.Combine(ws.RootDirectory, "oppo_meta_stripped.jpg");
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = draft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath));

        var (hasCamera, hasGps, dateOrig) = ReadExifSummary(result.OutputImagePath);
        Assert.False(hasCamera);
        Assert.False(hasGps);
        Assert.Equal("2025:11:22 13:45:56", dateOrig);

        using var reopened = new EditOpenPipeline();
        Assert.True(await reopened.OpenMediaAsync(result.OutputImagePath));
        Assert.Equal(overrideDate, reopened.CurrentDocument?.Metadata.DateTaken);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_EditedPhotoFields_AreReadFromRebuiltLivePhoto()
    {
        using var ws = new TestFixtureWorkspace();
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string originalHash = await ws.ComputeFileSha256Async(doc.PrimaryPath);
        string patch = "";
        foreach (var (field, value) in new (PhotoField, string)[]
        {
            (PhotoField.Coordinates, "3.1579,101.7116"),
            (PhotoField.Altitude, "-48.5"),
            (PhotoField.CameraModel, "LPB Test Camera"),
            (PhotoField.ExposureTime, "1/250"),
            (PhotoField.Iso, "80"),
            (PhotoField.Author, "Test Author"),
            (PhotoField.Title, "旅行随拍"),
            (PhotoField.Comment, "实况备注")
        })
        {
            Assert.True(PhotoMetadata.TryNormalize(field, value, out var normalized));
            patch = PhotoMetadata.WithChange(patch, field, normalized, null);
        }
        string output = Path.Combine(ws.RootDirectory, "edited_oppo.jpg");
        var saved = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = EditDraftState.CreateInitial(doc) with { PhotoMetadataChanges = patch },
            OutputImagePath = output
        }, CancellationToken.None);

        using var image = new MagickImage(saved.OutputImagePath);
        var exif = Assert.IsAssignableFrom<IExifProfile>(image.GetExifProfile());
        Assert.Equal("LPB Test Camera", exif.GetValue(ExifTag.Model)?.Value);
        Assert.Equal("Test Author", exif.GetValue(ExifTag.Artist)?.Value);
        Assert.Equal("N", exif.GetValue(ExifTag.GPSLatitudeRef)?.Value);
        Assert.Equal("E", exif.GetValue(ExifTag.GPSLongitudeRef)?.Value);
        var metadata = await NativeMediaService.ReadPhotoMetadataAsync(saved.OutputImagePath, CancellationToken.None);
        Assert.Equal("旅行随拍", metadata?.Fields.GetValueOrDefault(PhotoField.Title));
        Assert.Equal("实况备注", metadata?.Fields.GetValueOrDefault(PhotoField.Comment));
        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, originalHash);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SaveCopyAsync_EditedHeicAndMov_KeepLocationAndPairing()
    {
        using var ws = new TestFixtureWorkspace();
        string sourcePhoto = TestSampleResolver.ResolveSample("苹果双文件.HEIC");
        string sourceVideo = TestSampleResolver.ResolveSample("苹果双文件.MOV");
        string originalPhoto = await ws.ComputeFileSha256Async(sourcePhoto);
        string originalVideo = await ws.ComputeFileSha256Async(sourceVideo);
        var inspector = new SourceInspector();
        var facts = await inspector.InspectAsync(sourcePhoto, sourceVideo, CancellationToken.None);
        var photo = await NativeMediaService.ReadPhotoMetadataAsync(sourcePhoto, CancellationToken.None);
        var doc = EditDocumentMapper.FromInspectedFacts(sourcePhoto, sourceVideo, LivePhotoType.DualFile,
            EditPairState.Complete, facts, new EditMetadataFacts { DateTaken = photo?.CaptureTime, Photo = photo });
        string changes = PhotoMetadata.WithChange("", PhotoField.Coordinates, "-33.9,151.2", null);
        changes = PhotoMetadata.WithChange(changes, PhotoField.Altitude, "21", null);
        changes = PhotoMetadata.WithChange(changes, PhotoField.Author, "信息面板验证", null);
        var capture = new DateTime(2026, 2, 28, 9, 20, 10);
        var result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = EditDraftState.CreateInitial(doc) with { PhotoMetadataChanges = changes, CaptureDateTimeOverride = capture },
            OutputImagePath = Path.Combine(ws.RootDirectory, "edited.heic")
        }, CancellationToken.None);
        Assert.NotNull(result.OutputVideoPath);
        var reopened = await inspector.InspectAsync(result.OutputImagePath, result.OutputVideoPath, CancellationToken.None);
        Assert.Equal(SourceProtocol.AppleLivePhoto, reopened.Protocol);
        var edited = await NativeMediaService.ReadEditorVideoAsync(result.OutputVideoPath, 0, 0, CancellationToken.None);
        Assert.NotNull(edited);
        Assert.True(edited.TryPosition(out var lat, out var lon, out var altitude));
        Assert.Equal(-33.9m, lat);
        Assert.Equal(151.2m, lon);
        Assert.Equal(21m, altitude);
        Assert.Equal(new DateTimeOffset(capture, TimeSpan.FromHours(8)), edited.CaptureTime);
        await ws.AssertSourceUnmodifiedAsync(sourcePhoto, originalPhoto);
        await ws.AssertSourceUnmodifiedAsync(sourceVideo, originalVideo);
    }
}
