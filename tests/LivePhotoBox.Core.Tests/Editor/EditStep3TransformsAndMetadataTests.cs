using System;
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

        var draft = EditDraftState.CreateInitial(doc)
            .WithTrimRange(trimStartUs, trimEndUs)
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

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }
}
