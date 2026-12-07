using System;
using LivePhotoBox.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class DesktopTimelineMathTests
{
    [Theory]
    [InlineData(double.NaN, DesktopTimelineMath.MinZoomFactor)]
    [InlineData(double.PositiveInfinity, DesktopTimelineMath.MinZoomFactor)]
    [InlineData(double.NegativeInfinity, DesktopTimelineMath.MinZoomFactor)]
    [InlineData(-5.0, DesktopTimelineMath.MinZoomFactor)]
    [InlineData(0.0, DesktopTimelineMath.MinZoomFactor)]
    [InlineData(0.99, DesktopTimelineMath.MinZoomFactor)]
    [InlineData(1.0, 1.0)]
    [InlineData(2.35, 2.35)]
    [InlineData(4.0, 4.0)]
    [InlineData(4.01, DesktopTimelineMath.MaxZoomFactor)]
    [InlineData(25.0, DesktopTimelineMath.MaxZoomFactor)]
    public void ClampZoom_HandlesInvalidAndBoundaryValues(double input, double expected)
    {
        Assert.Equal(expected, DesktopTimelineMath.ClampZoom(input), 6);
    }

    [Fact]
    public void ComputeLayout_StandardAndZoomed_ComputesConsistentGeometry()
    {
        DesktopTimelineLayout fit = DesktopTimelineMath.ComputeLayout(
            viewportWidth: 800.0,
            zoomFactor: 1.0,
            frameCount: 10,
            horizontalPadding: 14.0);

        Assert.Equal(800.0, fit.CanvasWidth, 6);
        Assert.Equal(14.0, fit.TrackLeft, 6);
        Assert.Equal(772.0, fit.TrackWidth, 6);
        Assert.Equal(77.2, fit.FrameWidth, 6);
        Assert.Equal(1.0, fit.ZoomFactor, 6);

        DesktopTimelineLayout zoomed = DesktopTimelineMath.ComputeLayout(
            viewportWidth: 800.0,
            zoomFactor: 2.5,
            frameCount: 20,
            horizontalPadding: 14.0);

        Assert.Equal(2000.0, zoomed.CanvasWidth, 6);
        Assert.Equal(14.0, zoomed.TrackLeft, 6);
        Assert.Equal(1972.0, zoomed.TrackWidth, 6);
        Assert.Equal(98.6, zoomed.FrameWidth, 6);
        Assert.Equal(2.5, zoomed.ZoomFactor, 6);
    }

    [Fact]
    public void ComputeLayout_HandlesDegenerateViewportPaddingFrameCountAndZoom()
    {
        DesktopTimelineLayout fallbackViewport = DesktopTimelineMath.ComputeLayout(
            viewportWidth: double.NaN,
            zoomFactor: 99.0,
            frameCount: 0,
            horizontalPadding: -8.0);

        Assert.Equal(4.0, fallbackViewport.ZoomFactor, 6);
        Assert.Equal(480.0 * 4.0, fallbackViewport.CanvasWidth, 6);
        Assert.Equal(0.0, fallbackViewport.TrackLeft, 6);
        Assert.Equal(1920.0, fallbackViewport.TrackWidth, 6);
        Assert.Equal(1920.0, fallbackViewport.FrameWidth, 6);

        DesktopTimelineLayout zeroViewport = DesktopTimelineMath.ComputeLayout(
            viewportWidth: 0.0,
            zoomFactor: 0.5,
            frameCount: -3,
            horizontalPadding: double.PositiveInfinity);

        Assert.Equal(1.0, zeroViewport.ZoomFactor, 6);
        Assert.Equal(480.0, zeroViewport.CanvasWidth, 6);
        Assert.Equal(0.0, zeroViewport.TrackLeft, 6);

        DesktopTimelineLayout ultraNarrow = DesktopTimelineMath.ComputeLayout(
            viewportWidth: 20.0,
            zoomFactor: 1.0,
            frameCount: 4,
            horizontalPadding: 14.0);

        Assert.Equal(20.0, ultraNarrow.CanvasWidth, 6);
        Assert.Equal(1.0, ultraNarrow.TrackWidth, 6);
        Assert.Equal(0.25, ultraNarrow.FrameWidth, 6);
    }

    [Fact]
    public void FrameIndexAndBoundaryMapping_MaintainsCenterAndRoundTripInvariants()
    {
        const int frameCount = 24;
        DesktopTimelineLayout layout = DesktopTimelineMath.ComputeLayout(960.0, 2.0, frameCount, 14.0);

        Assert.Equal(layout.TrackLeft, DesktopTimelineMath.FrameBoundaryToX(0, frameCount, layout), 6);
        Assert.Equal(layout.TrackLeft + layout.TrackWidth, DesktopTimelineMath.FrameBoundaryToX(frameCount, frameCount, layout), 6);
        Assert.Equal(layout.TrackLeft, DesktopTimelineMath.FrameBoundaryToX(-5, frameCount, layout), 6);
        Assert.Equal(layout.TrackLeft + layout.TrackWidth, DesktopTimelineMath.FrameBoundaryToX(frameCount + 5, frameCount, layout), 6);

        for (int i = 0; i < frameCount; i++)
        {
            double left = DesktopTimelineMath.FrameBoundaryToX(i, frameCount, layout);
            double right = DesktopTimelineMath.FrameBoundaryToX(i + 1, frameCount, layout);
            double center = DesktopTimelineMath.FrameIndexToCenterX(i, frameCount, layout);

            Assert.Equal((left + right) * 0.5, center, 6);
            Assert.Equal(i, DesktopTimelineMath.XToFrameIndex(center, frameCount, layout));
        }

        Assert.Equal(DesktopTimelineMath.FrameIndexToCenterX(0, frameCount, layout),
            DesktopTimelineMath.FrameIndexToCenterX(-10, frameCount, layout), 6);
        Assert.Equal(DesktopTimelineMath.FrameIndexToCenterX(frameCount - 1, frameCount, layout),
            DesktopTimelineMath.FrameIndexToCenterX(999, frameCount, layout), 6);

        Assert.Equal(0, DesktopTimelineMath.XToFrameIndex(layout.TrackLeft - 50.0, frameCount, layout));
        Assert.Equal(frameCount - 1, DesktopTimelineMath.XToFrameIndex(layout.CanvasWidth + 50.0, frameCount, layout));
    }

    [Fact]
    public void FrameMapping_EmptyOrInvalidLayout_ReturnsSafeDefaults()
    {
        DesktopTimelineLayout layout = DesktopTimelineMath.ComputeLayout(600.0, 1.0, 10, 14.0);

        Assert.Equal(layout.TrackLeft, DesktopTimelineMath.FrameIndexToCenterX(0, 0, layout), 6);
        Assert.Equal(layout.TrackLeft, DesktopTimelineMath.FrameBoundaryToX(3, 0, layout), 6);

        Assert.Equal(-1, DesktopTimelineMath.XToFrameIndex(100.0, 0, layout));
        Assert.Equal(-1, DesktopTimelineMath.XToFrameIndex(double.NaN, 10, layout));
        Assert.Equal(-1, DesktopTimelineMath.XToFrameIndex(double.PositiveInfinity, 10, layout));

        DesktopTimelineLayout zeroFrameWidth = layout with { FrameWidth = 0.0 };
        Assert.Equal(-1, DesktopTimelineMath.XToFrameIndex(100.0, 10, zeroFrameWidth));
    }

    [Fact]
    public void TimeUsAndXMapping_ClampsBoundsAndRoundTripsAccurately()
    {
        const long totalUs = 1_600_000L;
        DesktopTimelineLayout layout = DesktopTimelineMath.ComputeLayout(1000.0, 1.5, 48, 14.0);

        Assert.Equal(layout.TrackLeft, DesktopTimelineMath.TimeUsToX(0L, totalUs, layout), 6);
        Assert.Equal(layout.TrackLeft, DesktopTimelineMath.TimeUsToX(-10_000L, totalUs, layout), 6);
        Assert.Equal(layout.TrackLeft + layout.TrackWidth, DesktopTimelineMath.TimeUsToX(totalUs, totalUs, layout), 6);
        Assert.Equal(layout.TrackLeft + layout.TrackWidth, DesktopTimelineMath.TimeUsToX(totalUs + 500_000L, totalUs, layout), 6);

        Assert.Equal(layout.TrackLeft + layout.TrackWidth * 0.5,
            DesktopTimelineMath.TimeUsToX(totalUs / 2L, totalUs, layout), 6);

        Assert.Equal(0L, DesktopTimelineMath.XToTimeUs(layout.TrackLeft - 25.0, totalUs, layout));
        Assert.Equal(totalUs, DesktopTimelineMath.XToTimeUs(layout.CanvasWidth + 25.0, totalUs, layout));

        long[] samples = [0L, 125_000L, 400_000L, 800_000L, 1_234_567L, totalUs];
        foreach (long sampleUs in samples)
        {
            double x = DesktopTimelineMath.TimeUsToX(sampleUs, totalUs, layout);
            long roundTrip = DesktopTimelineMath.XToTimeUs(x, totalUs, layout);
            Assert.InRange(Math.Abs(roundTrip - sampleUs), 0L, 1L);
        }

        Assert.Equal(layout.TrackLeft, DesktopTimelineMath.TimeUsToX(500_000L, 0L, layout), 6);
        Assert.Equal(0L, DesktopTimelineMath.XToTimeUs(200.0, 0L, layout));
        Assert.Equal(0L, DesktopTimelineMath.XToTimeUs(double.NaN, totalUs, layout));
        Assert.Equal(0L, DesktopTimelineMath.XToTimeUs(200.0, totalUs, layout with { TrackWidth = 0.0 }));
    }

    [Fact]
    public void HitTestTrimHandle_DistinguishesStartEndBoundsAndCloseOverlapTieBreak()
    {
        Assert.Equal(TimelineTrimHandleHit.None, DesktopTimelineMath.HitTestTrimHandle(double.NaN, 100.0, 300.0));
        Assert.Equal(TimelineTrimHandleHit.None, DesktopTimelineMath.HitTestTrimHandle(100.0, 100.0, 300.0, tolerancePx: 0.0));
        Assert.Equal(TimelineTrimHandleHit.None, DesktopTimelineMath.HitTestTrimHandle(200.0, 100.0, 300.0, tolerancePx: 8.0));

        // Exact tolerance boundaries hit cleanly
        Assert.Equal(TimelineTrimHandleHit.Start, DesktopTimelineMath.HitTestTrimHandle(92.0, 100.0, 300.0, tolerancePx: 8.0));
        Assert.Equal(TimelineTrimHandleHit.Start, DesktopTimelineMath.HitTestTrimHandle(108.0, 100.0, 300.0, tolerancePx: 8.0));
        Assert.Equal(TimelineTrimHandleHit.End, DesktopTimelineMath.HitTestTrimHandle(292.0, 100.0, 300.0, tolerancePx: 8.0));
        Assert.Equal(TimelineTrimHandleHit.End, DesktopTimelineMath.HitTestTrimHandle(308.0, 100.0, 300.0, tolerancePx: 8.0));

        // Close overlap: startEdgeX = 100, endEdgeX = 106 with tolerance 8 -> x=101 is closer to Start, x=105 is closer to End, x=103 is exact tie -> Start
        Assert.Equal(TimelineTrimHandleHit.Start, DesktopTimelineMath.HitTestTrimHandle(101.0, 100.0, 106.0, tolerancePx: 8.0));
        Assert.Equal(TimelineTrimHandleHit.End, DesktopTimelineMath.HitTestTrimHandle(105.0, 100.0, 106.0, tolerancePx: 8.0));
        Assert.Equal(TimelineTrimHandleHit.Start, DesktopTimelineMath.HitTestTrimHandle(103.0, 100.0, 106.0, tolerancePx: 8.0));
    }

    [Fact]
    public void ComputeRulerMajorStepUs_SelectsReadableStepsAcrossDurationsAndWidths()
    {
        Assert.Equal(500_000L, DesktopTimelineMath.ComputeRulerMajorStepUs(0L, 500.0));
        Assert.Equal(500_000L, DesktopTimelineMath.ComputeRulerMajorStepUs(1_500_000L, 0.0));

        // Ultra-wide zoomed track -> smallest 50ms major step
        Assert.Equal(50_000L, DesktopTimelineMath.ComputeRulerMajorStepUs(1_000_000L, 2400.0, minLabelSpacingPx: 68.0));

        // Typical 1.5s Live Photo at 750px -> 500 px/s -> minStep = 0.136s -> 0.2s (200_000 us)
        Assert.Equal(200_000L, DesktopTimelineMath.ComputeRulerMajorStepUs(1_500_000L, 750.0, minLabelSpacingPx: 68.0));

        // Tighter 3s Live Photo at 400px -> 133.3 px/s -> minStep = 0.51s -> 1.0s (1_000_000 us)
        Assert.Equal(1_000_000L, DesktopTimelineMath.ComputeRulerMajorStepUs(3_000_000L, 400.0, minLabelSpacingPx: 68.0));

        // Very long duration / narrow track -> fallback 10s (10_000_000 us)
        Assert.Equal(10_000_000L, DesktopTimelineMath.ComputeRulerMajorStepUs(120_000_000L, 400.0, minLabelSpacingPx: 68.0));

        // Monotonicity with respect to minLabelSpacingPx
        long compactStep = DesktopTimelineMath.ComputeRulerMajorStepUs(2_000_000L, 800.0, minLabelSpacingPx: 40.0);
        long wideStep = DesktopTimelineMath.ComputeRulerMajorStepUs(2_000_000L, 800.0, minLabelSpacingPx: 140.0);
        Assert.True(wideStep >= compactStep);
    }

    [Fact]
    public void ComputeAnchoredScrollOffset_PreservesAnchorPointAcrossZoomChanges()
    {
        Assert.Equal(0.0, DesktopTimelineMath.ComputeAnchoredScrollOffset(100.0, 200.0, 0.0, 1600.0, 800.0), 6);
        Assert.Equal(0.0, DesktopTimelineMath.ComputeAnchoredScrollOffset(100.0, 200.0, 1600.0, 800.0, 800.0), 6);

        // Zoom in 1x (800) -> 2x (1600) anchored at viewport center (400) -> anchor stays at viewport 400
        double centerOffset = DesktopTimelineMath.ComputeAnchoredScrollOffset(
            oldScrollOffset: 0.0,
            anchorViewportX: 400.0,
            oldCanvasWidth: 800.0,
            newCanvasWidth: 1600.0,
            viewportWidth: 800.0);
        Assert.Equal(400.0, centerOffset, 6);

        // Verify exact visual invariance of anchor content coordinate
        double oldContentAnchor = 0.0 + 400.0;
        double ratio = oldContentAnchor / 800.0;
        double newContentAnchor = ratio * 1600.0;
        Assert.Equal(400.0, newContentAnchor - centerOffset, 6);

        // Zoom in anchored at left edge -> offset remains 0
        Assert.Equal(0.0, DesktopTimelineMath.ComputeAnchoredScrollOffset(0.0, 0.0, 800.0, 1600.0, 800.0), 6);

        // Zoom in anchored at right edge -> clamped to maxScroll (800)
        Assert.Equal(800.0, DesktopTimelineMath.ComputeAnchoredScrollOffset(0.0, 800.0, 800.0, 1600.0, 800.0), 6);

        // Zoom out while scrolled cleanly inside bounds -> preserves exact anchor coordinate
        double zoomOutUnclamped = DesktopTimelineMath.ComputeAnchoredScrollOffset(
            oldScrollOffset: 1000.0,
            anchorViewportX: 300.0,
            oldCanvasWidth: 2400.0,
            newCanvasWidth: 1200.0,
            viewportWidth: 800.0);
        Assert.Equal(350.0, zoomOutUnclamped, 6);

        // Zoom out while scrolled near right end -> clamped safely to new maxScroll (400)
        double zoomOutClamped = DesktopTimelineMath.ComputeAnchoredScrollOffset(
            oldScrollOffset: 1400.0,
            anchorViewportX: 300.0,
            oldCanvasWidth: 2400.0,
            newCanvasWidth: 1200.0,
            viewportWidth: 800.0);
        Assert.Equal(400.0, zoomOutClamped, 6);
    }

    [Fact]
    public void ComputeLayout_FrameProportional_PreservesSquareTileRatioAndScrollWidth()
    {
        DesktopTimelineLayout prop = DesktopTimelineMath.ComputeLayout(
            viewportWidth: 800.0,
            zoomFactor: 1.0,
            frameCount: 48,
            displayMode: TimelineDisplayMode.FrameProportional,
            proportionalBaseFrameWidth: 52.0,
            horizontalPadding: 14.0);

        Assert.Equal(52.0, prop.FrameWidth, 6);
        Assert.Equal(48 * 52.0, prop.TrackWidth, 6);
        Assert.Equal(48 * 52.0 + 28.0, prop.CanvasWidth, 6);

        DesktopTimelineLayout fewFrames = DesktopTimelineMath.ComputeLayout(
            viewportWidth: 800.0,
            zoomFactor: 1.0,
            frameCount: 5,
            displayMode: TimelineDisplayMode.FrameProportional,
            proportionalBaseFrameWidth: 52.0,
            horizontalPadding: 14.0);

        Assert.Equal(52.0, fewFrames.FrameWidth, 6);
        Assert.Equal(260.0, fewFrames.TrackWidth, 6);
        Assert.Equal(800.0, fewFrames.CanvasWidth, 6);

        DesktopTimelineLayout fit = DesktopTimelineMath.ComputeLayout(
            viewportWidth: 800.0,
            zoomFactor: 1.0,
            frameCount: 48,
            displayMode: TimelineDisplayMode.FitToWidth,
            proportionalBaseFrameWidth: 52.0,
            horizontalPadding: 14.0);

        Assert.Equal(800.0, fit.CanvasWidth, 6);
        Assert.Equal(772.0, fit.TrackWidth, 6);
    }

    [Fact]
    public void FrameBoundarySnapping_SnapsTrimHandlesToExactVideoFrames()
    {
        long[] frameStarts = { 0L, 100_000L, 200_000L, 300_000L, 400_000L };
        const long totalUs = 500_000L;
        DesktopTimelineLayout layout = DesktopTimelineMath.ComputeLayout(528.0, 1.0, frameStarts.Length, 14.0);

        Assert.Equal(0, DesktopTimelineMath.SnapXToFrameBoundary(14.0 + 20.0, 5, layout));
        Assert.Equal(1, DesktopTimelineMath.SnapXToFrameBoundary(14.0 + 60.0, 5, layout));
        Assert.Equal(3, DesktopTimelineMath.SnapXToFrameBoundary(14.0 + 295.0, 5, layout));
        Assert.Equal(5, DesktopTimelineMath.SnapXToFrameBoundary(14.0 + 490.0, 5, layout));

        Assert.Equal(0L, DesktopTimelineMath.FrameBoundaryToTimeUs(0, frameStarts, totalUs));
        Assert.Equal(200_000L, DesktopTimelineMath.FrameBoundaryToTimeUs(2, frameStarts, totalUs));
        Assert.Equal(totalUs, DesktopTimelineMath.FrameBoundaryToTimeUs(5, frameStarts, totalUs));

        Assert.Equal(2, DesktopTimelineMath.TimeUsToNearestFrameBoundary(215_000L, frameStarts, totalUs));
        Assert.Equal(5, DesktopTimelineMath.TimeUsToNearestFrameBoundary(495_000L, frameStarts, totalUs));

        Assert.Equal((2, 3), DesktopTimelineMath.ClampTrimBoundaries(4, 3, 5, editingStart: true, minSpanFrames: 1));
        Assert.Equal((2, 3), DesktopTimelineMath.ClampTrimBoundaries(2, 1, 5, editingStart: false, minSpanFrames: 1));
    }

    [Fact]
    public void VfrTimeMappingAndVisualKeyTiles_EliminateCoordinateDriftAndBarcodeStripes()
    {
        // Non-uniform VFR PTS: frame 0 lasts 400ms, frames 1..4 last 50ms each, total 600ms
        long[] vfrPts = [0L, 400_000L, 450_000L, 500_000L, 550_000L];
        const long totalUs = 600_000L;
        DesktopTimelineLayout layout = DesktopTimelineMath.ComputeLayoutWithMaxZoom(
            viewportWidth: 628.0,
            zoomFactor: 1.0,
            frameCount: vfrPts.Length,
            displayMode: TimelineDisplayMode.FitToWidth,
            maxZoomFactor: 16.0,
            horizontalPadding: 14.0);

        // Boundary 1 (400ms / 600ms = 2/3 of 600px track = 400px + 14px) matches ruler TimeUsToX(400_000) to sub-pixel precision!
        double b1X = DesktopTimelineMath.FrameBoundaryToXByPts(1, vfrPts.Length, vfrPts, totalUs, layout);
        double ruler400X = DesktopTimelineMath.TimeUsToX(400_000L, totalUs, layout);
        Assert.Equal(ruler400X, b1X, 6);

        // X at 250px (inside frame 0's 400ms span) maps to frame 0, NOT frame 2!
        Assert.Equal(0, DesktopTimelineMath.XToFrameIndexByPts(14.0 + 250.0, vfrPts.Length, vfrPts, totalUs, layout));
        Assert.Equal(2, DesktopTimelineMath.XToFrameIndexByPts(14.0 + 460.0, vfrPts.Length, vfrPts, totalUs, layout));

        // 240-frame video in 800px FitToWidth: generates crisp aspect-proportioned key-tiles (~11~18 tiles), NEVER 240 3px slivers!
        long[] densePts = new long[240];
        for (int i = 0; i < 240; i++) densePts[i] = i * 33_333L;
        long denseTotalUs = 240 * 33_333L;
        double maxZoom = DesktopTimelineMath.ComputeDynamicMaxZoom(800.0, 240);
        Assert.True(maxZoom > 15.0);

        DesktopTimelineLayout fitDense = DesktopTimelineMath.ComputeLayoutWithMaxZoom(800.0, 1.0, 240, TimelineDisplayMode.FitToWidth, maxZoom);
        var overviewTiles = DesktopTimelineMath.ComputeVisualFilmstripTiles(
            fitDense, 0.0, 800.0, 240, densePts, denseTotalUs, videoAspectRatio: 1.333, filmstripHeight: 52.0, prefetchMarginPx: 0.0);
        Assert.InRange(overviewTiles.Count, 8, 22);
        Assert.True((overviewTiles[0].RightX - overviewTiles[0].LeftX) >= 34.0);

        // Zoomed to maxZoom: transitions smoothly to 1:1 per-frame cards (>= 34px/frame)
        DesktopTimelineLayout zoomedDense = DesktopTimelineMath.ComputeLayoutWithMaxZoom(800.0, maxZoom, 240, TimelineDisplayMode.FitToWidth, maxZoom);
        Assert.True(zoomedDense.FrameWidth >= 34.0);
        var zoomedTiles = DesktopTimelineMath.ComputeVisualFilmstripTiles(
            zoomedDense, 0.0, 800.0, 240, densePts, denseTotalUs, videoAspectRatio: 1.333, filmstripHeight: 52.0, prefetchMarginPx: 0.0);
        Assert.Equal(0, zoomedTiles[0].RepresentativeFrameIndex);
        Assert.Equal(1, zoomedTiles[1].RepresentativeFrameIndex);
    }

    [Fact]
    public void AudioRanges_NormalizeToggleSubtractAndTimeLookup_MaintainExactInvariants()
    {
        const long totalUs = 2_000_000L;

        // 1. Overlapping, unsorted, out-of-bounds, and micro-sliver (<5ms) intervals normalize cleanly
        var normalized = DesktopTimelineMath.NormalizeAudioRanges(
        [
            new TimelineAudioRange(800_000L, 1_200_000L),
            new TimelineAudioRange(-50_000L, 300_000L),
            new TimelineAudioRange(299_000L, 500_000L),
            new TimelineAudioRange(1_500_000L, 1_502_000L), // < 5ms sliver -> dropped
            new TimelineAudioRange(1_800_000L, 2_500_000L)
        ], totalUs);

        Assert.Equal(3, normalized.Count);
        Assert.Equal(new TimelineAudioRange(0L, 500_000L), normalized[0]);
        Assert.Equal(new TimelineAudioRange(800_000L, 1_200_000L), normalized[1]);
        Assert.Equal(new TimelineAudioRange(1_800_000L, 2_000_000L), normalized[2]);

        Assert.True(DesktopTimelineMath.IsTimeInAudioRanges(250_000L, normalized));
        Assert.False(DesktopTimelineMath.IsTimeInAudioRanges(650_000L, normalized));

        // 2. ToggleAudioMuteRange unions unmuted interval, then punches hole or fully restores when already covered
        var (muted1, afterMute) = DesktopTimelineMath.ToggleAudioMuteRange(
            Array.Empty<TimelineAudioRange>(),
            new TimelineAudioRange(200_000L, 900_000L),
            totalUs);
        Assert.True(muted1);
        Assert.Single(afterMute);
        Assert.Equal(new TimelineAudioRange(200_000L, 900_000L), afterMute[0]);

        // Punch middle [400ms, 600ms] back to audible -> splits into [200ms, 400ms] and [600ms, 900ms]
        var (mutedHole, afterHole) = DesktopTimelineMath.ToggleAudioMuteRange(
            afterMute,
            new TimelineAudioRange(400_000L, 600_000L),
            totalUs);
        Assert.False(mutedHole);
        Assert.Equal(2, afterHole.Count);
        Assert.Equal(new TimelineAudioRange(200_000L, 400_000L), afterHole[0]);
        Assert.Equal(new TimelineAudioRange(600_000L, 900_000L), afterHole[1]);

        // Re-muting spanning [200ms, 900ms] merges them back into one span, then toggling [200ms, 900ms] clears all
        var (reMuted, mergedAgain) = DesktopTimelineMath.ToggleAudioMuteRange(
            afterHole,
            new TimelineAudioRange(200_000L, 900_000L),
            totalUs);
        Assert.True(reMuted);
        Assert.Single(mergedAgain);

        var (restoredAll, emptyAfterRestore) = DesktopTimelineMath.ToggleAudioMuteRange(
            mergedAgain,
            new TimelineAudioRange(200_000L, 900_000L),
            totalUs);
        Assert.False(restoredAll);
        Assert.Empty(emptyAfterRestore);
    }
}
