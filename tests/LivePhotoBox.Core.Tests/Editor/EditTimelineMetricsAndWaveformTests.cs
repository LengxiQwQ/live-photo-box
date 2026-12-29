using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class EditTimelineMetricsAndWaveformTests
{
    [Fact]
    public void TimelineMath_FindNearestAndContainingFrameIndex_HandlesEmptySingleExactMidpointAndBounds()
    {
        Assert.Equal(-1, TimelineMath.FindNearestFrameIndex(Array.Empty<long>(), 100));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(new long[] { 500_000 }, 0));

        long[] pts = [0, 33_333, 66_666, 100_000, 133_333];
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(pts, -5_000));
        Assert.Equal(2, TimelineMath.FindNearestFrameIndex(pts, 66_666));
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(pts, 49_000));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(new long[] { 0, 100 }, 50));
        Assert.Equal(4, TimelineMath.FindNearestFrameIndex(pts, 999_999));

        Assert.Equal(-1, TimelineMath.FindContainingFrameIndex(Array.Empty<long>(), 100));
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex(pts, 33_332));
        Assert.Equal(1, TimelineMath.FindContainingFrameIndex(pts, 33_333));
        Assert.Equal(4, TimelineMath.FindContainingFrameIndex(pts, 200_000));
    }

    [Fact]
    public void TimelineMath_RulerAndScrollHelpers_MaintainReadableBounds()
    {
        Assert.Equal(200_000L, TimelineMath.ComputeRulerMajorStepUs(1_500_000L, 750.0, minLabelGapPx: 68.0));
        Assert.Equal(1_000_000L, TimelineMath.ComputeRulerMajorStepUs(3_000_000L, 400.0, minLabelGapPx: 68.0));
        Assert.Equal(464.0, TimelineMath.ComputePlaybackPageScrollOffset(0.0, 500.0, 2000.0, 500.0), 6);
        Assert.Equal(276.0, TimelineMath.ComputeMinimalRevealScrollOffset(0.0, 500.0, 300.0, 752.0, 2000.0), 6);
    }

    [Fact]
    public async Task TryExtractAudioWaveformAsync_RealSample_ReturnsNormalizedPeaksInUnitInterval()
    {
        string oppoPath = TestSampleResolver.ResolveSample("oppo.jpg");
        var facts = await new SourceInspector().InspectAsync(oppoPath, null, CancellationToken.None);

        string tempRoot = Path.Combine(Path.GetTempPath(), "LivePhotoBoxTests", "wave_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string? extractedVideo = await CoverChangeService.ExtractEmbeddedVideoForPreviewAsync(
                oppoPath, LivePhotoProtocolType.OPPO, tempRoot, CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(extractedVideo));
            Assert.True(File.Exists(extractedVideo));

            float[] peaks = await NativeMediaService.TryExtractAudioWaveformAsync(extractedVideo!, bucketCount: 64);
            Assert.NotNull(peaks);
            if (facts.MotionVideo?.HasAudio == true)
            {
                Assert.Equal(64, peaks.Length);
            }
            foreach (float peak in peaks)
            {
                Assert.InRange(peak, 0.0f, 1.0f);
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }
}
