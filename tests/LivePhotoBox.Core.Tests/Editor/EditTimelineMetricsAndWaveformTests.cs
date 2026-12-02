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
    public void FindNearestFrameIndex_HandlesEmptySingleExactMidpointAndBounds()
    {
        Assert.Equal(-1, EditTimelineMetrics.FindNearestFrameIndex(Array.Empty<long>(), 100));
        Assert.Equal(0, EditTimelineMetrics.FindNearestFrameIndex(new long[] { 500_000 }, 0));

        long[] pts = [0, 33_333, 66_666, 100_000, 133_333];
        Assert.Equal(0, EditTimelineMetrics.FindNearestFrameIndex(pts, -5_000));
        Assert.Equal(2, EditTimelineMetrics.FindNearestFrameIndex(pts, 66_666));
        Assert.Equal(1, EditTimelineMetrics.FindNearestFrameIndex(pts, 49_000));
        Assert.Equal(0, EditTimelineMetrics.FindNearestFrameIndex(new long[] { 0, 100 }, 50));
        Assert.Equal(4, EditTimelineMetrics.FindNearestFrameIndex(pts, 999_999));
    }

    [Fact]
    public void ComputeNormalizedPosition_HandlesEdgeCountsAndClamping()
    {
        Assert.Equal(0.5, EditTimelineMetrics.ComputeNormalizedPosition(0, 0), 3);
        Assert.Equal(0.5, EditTimelineMetrics.ComputeNormalizedPosition(0, 1), 3);
        Assert.Equal(0.0, EditTimelineMetrics.ComputeNormalizedPosition(-3, 5), 3);
        Assert.Equal(0.5, EditTimelineMetrics.ComputeNormalizedPosition(2, 5), 3);
        Assert.Equal(1.0, EditTimelineMetrics.ComputeNormalizedPosition(99, 5), 3);
    }

    [Fact]
    public void ComputeNonOverlappingPinOffsets_PushesCollidingMarkersWithoutOverflow()
    {
        var far = EditTimelineMetrics.ComputeNonOverlappingPinOffsets(400, 0.1, 60, 0.9, 60, minGap: 6);
        Assert.True(far.FirstLeft + 60 + 6 <= far.SecondLeft);

        var collided = EditTimelineMetrics.ComputeNonOverlappingPinOffsets(400, 0.5, 70, 0.5, 70, minGap: 6);
        Assert.True(collided.FirstLeft >= 0);
        Assert.True(collided.SecondLeft + 70 <= 400);
        Assert.True(collided.SecondLeft - (collided.FirstLeft + 70) >= 6 - 0.001);

        var rightEdge = EditTimelineMetrics.ComputeNonOverlappingPinOffsets(300, 0.98, 60, 0.99, 60, minGap: 6);
        Assert.True(rightEdge.SecondLeft + 60 <= 300.001);
        Assert.True(rightEdge.FirstLeft >= 0);
        Assert.True(rightEdge.SecondLeft - (rightEdge.FirstLeft + 60) >= 6 - 0.001);

        var leftEdge = EditTimelineMetrics.ComputeNonOverlappingPinOffsets(300, 0.01, 60, 0.0, 60, minGap: 6);
        Assert.True(leftEdge.SecondLeft >= 0);
        Assert.True(leftEdge.FirstLeft - (leftEdge.SecondLeft + 60) >= 6 - 0.001);

        var zeroWidth = EditTimelineMetrics.ComputeNonOverlappingPinOffsets(0, 0.5, 60, 0.5, 60);
        Assert.False(double.IsNaN(zeroWidth.FirstLeft));
        Assert.False(double.IsNaN(zeroWidth.SecondLeft));
        Assert.Equal(0, zeroWidth.FirstLeft);
        Assert.Equal(0, zeroWidth.SecondLeft);
    }

    [Fact]
    public void BuildResolutionComparisonHint_DetectsMeaningfulDifferences()
    {
        var diff = EditTimelineMetrics.BuildResolutionComparisonHint(4032, 3024, 1920, 1440);
        Assert.True(diff.HasMeaningfulDifference);

        var same = EditTimelineMetrics.BuildResolutionComparisonHint(1920, 1080, 1920, 1080);
        Assert.False(same.HasMeaningfulDifference);

        var missing = EditTimelineMetrics.BuildResolutionComparisonHint(4032, 3024, 0, 0);
        Assert.False(missing.HasMeaningfulDifference);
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
