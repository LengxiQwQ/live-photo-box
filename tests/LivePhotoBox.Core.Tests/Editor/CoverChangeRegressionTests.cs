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

public sealed class CoverChangeRegressionTests
{
    [Fact]
    public async Task FRZ03_CoverChange_InPlaceSourceOverwriteIsForbidden()
    {
        using var ws = new TestFixtureWorkspace();
        string fakeImage = Path.Combine(ws.RootDirectory, "source.jpg");
        byte[] sentinel = [0xFF, 0xD8, 0xFF, 0xD9];
        await File.WriteAllBytesAsync(fakeImage, sentinel);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CoverChangeService.ChangeCoverAsync(new CoverChangeRequest
            {
                ImagePath = fakeImage,
                LivePhotoType = LivePhotoType.SingleFileJpeg,
                Protocol = LivePhotoProtocolType.OPPO,
                TimestampUs = 100_000,
                OutputImagePath = fakeImage,
                OverwriteExisting = true
            }, CancellationToken.None));

        Assert.Equal(sentinel, await File.ReadAllBytesAsync(fakeImage));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("oppo.jpg", null, LivePhotoType.SingleFileJpeg, LivePhotoProtocolType.OPPO, SourceProtocol.OppoLivePhoto, true)]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV", LivePhotoType.DualFile, LivePhotoProtocolType.Apple, SourceProtocol.AppleLivePhoto, true)]
    [InlineData("华为Mate80.heic", null, LivePhotoType.SingleFileHeic, LivePhotoProtocolType.Huawei, SourceProtocol.HuaweiMovingPhoto, true)]
    [InlineData("小米.jpg", null, LivePhotoType.SingleFileJpeg, LivePhotoProtocolType.GoogleV2, SourceProtocol.GoogleMotionPhotoV2, true)]
    [InlineData("三星.jpg", null, LivePhotoType.SingleFileJpeg, LivePhotoProtocolType.Samsung, SourceProtocol.SamsungMotionPhotoJpeg, false)]
    public async Task FRZ03_CoverChange_RealSamples_ProduceValidReinspectedLivePhotos(
        string imageFile,
        string? videoFile,
        LivePhotoType liveType,
        LivePhotoProtocolType protocol,
        SourceProtocol expectedSourceProtocol,
        bool verifiesTimestampMatch)
    {
        using var ws = new TestFixtureWorkspace();
        string imagePath = TestSampleResolver.ResolveSample(imageFile);
        string? videoPath = videoFile is null ? null : TestSampleResolver.ResolveSample(videoFile);
        string outputExt = Path.GetExtension(imagePath).Equals(".heic", StringComparison.OrdinalIgnoreCase) ? ".heic" : ".jpg";
        string outputImagePath = Path.Combine(ws.RootDirectory, "cover_out" + outputExt);

        var result = await CoverChangeService.ChangeCoverWithOutcomeAsync(new CoverChangeRequest
        {
            ImagePath = imagePath,
            VideoPath = videoPath,
            LivePhotoType = liveType,
            Protocol = protocol,
            TimestampUs = 500_000,
            FrameIndex = null,
            OutputImagePath = outputImagePath,
            OverwriteExisting = false
        }, CancellationToken.None);

        Assert.True(File.Exists(result.OutputImagePath), $"Missing output image '{result.OutputImagePath}'.");
        if (videoPath != null)
            Assert.True(!string.IsNullOrEmpty(result.OutputVideoPath) && File.Exists(result.OutputVideoPath), "Dual-file output video missing.");

        Assert.True(result.ActualTimestampUs > 0, $"Expected ActualTimestampUs > 0, got {result.ActualTimestampUs}.");

        var reinspected = await new SourceInspector()
            .InspectAsync(result.OutputImagePath, result.OutputVideoPath, CancellationToken.None);
        Assert.Equal(expectedSourceProtocol, reinspected.Protocol);
        Assert.True(reinspected.PrimaryImage.IsPresent);
        Assert.True(reinspected.MotionVideo is { IsPresent: true });

        if (verifiesTimestampMatch)
        {
            // Huawei v6 stores cover time in millisecond granularity; other protocols store exact microseconds.
            long toleranceUs = expectedSourceProtocol == SourceProtocol.HuaweiMovingPhoto ? 2_000L : 50L;
            Assert.InRange(
                Math.Abs(reinspected.Timing.CoverTimestampUs - result.ActualTimestampUs),
                0L,
                toleranceUs);
        }

        // Verify the newly synthesized standalone primary image (extracted by inspected bounds,
        // without appended live-photo video/footer bytes) decodes cleanly via Native conversion.
        string probePrimaryPath = Path.Combine(ws.RootDirectory, "primary_probe" + outputExt);
        await using (var src = File.OpenRead(result.OutputImagePath))
        await using (var dst = File.Create(probePrimaryPath))
        {
            src.Position = reinspected.PrimaryImage.ByteOffset;
            long remaining = reinspected.PrimaryImage.ByteLength;
            byte[] buffer = new byte[64 * 1024];
            while (remaining > 0)
            {
                int read = await src.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
                Assert.True(read > 0, "Inspected primary image range ended unexpectedly.");
                await dst.WriteAsync(buffer.AsMemory(0, read));
                remaining -= read;
            }
        }
        string probeImageOut = Path.Combine(ws.RootDirectory, "decoded_check.jpg");
        var probe = await NativeMediaService.ConvertImageWithOutputEvidenceAsync(
            probePrimaryPath,
            probeImageOut,
            ImageContainer.Jpeg,
            quality: 90,
            CancellationToken.None);
        Assert.Equal(NativeResult.Ok, probe.ResultCode);
        Assert.True(File.Exists(probeImageOut));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FRZ03_TimelineExtraction_RealSample_ProducesSequentialFrames()
    {
        using var ws = new TestFixtureWorkspace();
        string oppoPath = TestSampleResolver.ResolveSample("oppo.jpg");
        string? embeddedVideo = await CoverChangeService.ExtractEmbeddedVideoForPreviewAsync(
            oppoPath, LivePhotoProtocolType.OPPO, ws.RootDirectory, CancellationToken.None);
        Assert.True(!string.IsNullOrEmpty(embeddedVideo) && File.Exists(embeddedVideo));

        string framesDir = Path.Combine(ws.RootDirectory, "timeline");
        var attempt = await NativeMediaService.TryExtractVideoTimelineFramesAsync(
            embeddedVideo!,
            framesDir,
            maxDimension: 640,
            maxFrames: 120,
            quality: 85,
            CancellationToken.None);

        Assert.True(attempt.Succeeded, attempt.Diagnostic ?? attempt.Failure?.Message);
        Assert.True(attempt.Frames.Count > 5, $"Expected > 5 timeline frames, got {attempt.Frames.Count}");

        long previousPts = -1;
        foreach (var frame in attempt.Frames)
        {
            Assert.True(File.Exists(frame.FilePath), $"Missing frame file '{frame.FilePath}'.");
            Assert.True(frame.PtsUs >= previousPts, "Timeline PTS must be monotonically non-decreasing.");
            previousPts = frame.PtsUs;
        }
    }
}
