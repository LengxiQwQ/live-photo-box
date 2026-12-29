using System;
using LivePhotoBox.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

[Trait("Category", "Editor")]
public sealed class TimelineMathTests
{
    // ══════════════════════════════════════════════════════════════
    //  1. FindNearestFrameIndex
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void FindNearestFrameIndex_EmptyNullAndSingle_HandlesBoundaries()
    {
        Assert.Equal(-1, TimelineMath.FindNearestFrameIndex(null, 100_000L));
        Assert.Equal(-1, TimelineMath.FindNearestFrameIndex(Array.Empty<long>(), 100_000L));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex([500_000L], 0L));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex([500_000L], 500_000L));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex([500_000L], 9_999_999L));
    }

    [Fact]
    public void FindNearestFrameIndex_MonotonicCfrAndVfr_MatchesExactAndBreaksTiesToEarlierIndex()
    {
        long[] cfr = [0L, 33_333L, 66_666L, 100_000L, 133_333L];
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(cfr, -50_000L));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(cfr, 0L));
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(cfr, 49_000L));
        Assert.Equal(2, TimelineMath.FindNearestFrameIndex(cfr, 66_666L));
        Assert.Equal(4, TimelineMath.FindNearestFrameIndex(cfr, 999_999L));

        // Exact midpoint tie favors earlier index
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex([0L, 100L], 50L));
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex([0L, 100L], 51L));

        // Non-uniform VFR PTS
        long[] vfr = [0L, 400_000L, 450_000L, 500_000L, 550_000L];
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(vfr, 199_999L));
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(vfr, 200_000L)); // exact tie -> index 0
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(vfr, 200_001L));
        Assert.Equal(2, TimelineMath.FindNearestFrameIndex(vfr, 460_000L));
        Assert.Equal(4, TimelineMath.FindNearestFrameIndex(vfr, 800_000L));
    }

    [Fact]
    public void FindNearestFrameIndex_DuplicateTimestamps_ReturnsEarliestMatchingIndex()
    {
        long[] dup = [0L, 100_000L, 100_000L, 100_000L, 200_000L];
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(dup, 100_000L));
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(dup, 120_000L));
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(dup, 150_000L)); // exact tie between 100k and 200k -> earliest 100k
    }

    [Fact]
    public void FindNearestFrameIndex_NegativeSentinelOrNonMonotonic_FallsBackSafelyToLinearScan()
    {
        long[] withSentinel = [-1L, 0L, 100_000L, 200_000L];
        Assert.Equal(2, TimelineMath.FindNearestFrameIndex(withSentinel, 95_000L));
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(withSentinel, 10_000L));

        long[] midSentinel = [0L, 50_000L, -1L, 100_000L, 200_000L];
        Assert.Equal(3, TimelineMath.FindNearestFrameIndex(midSentinel, 99_000L));

        long[] nonMonotonic = [0L, 200_000L, 100_000L, 300_000L];
        Assert.Equal(2, TimelineMath.FindNearestFrameIndex(nonMonotonic, 110_000L));

        // Extreme int64 bounds must not overflow subtraction
        long[] extremes = [0L, long.MaxValue - 10L];
        Assert.Equal(0, TimelineMath.FindNearestFrameIndex(extremes, long.MinValue));
        Assert.Equal(1, TimelineMath.FindNearestFrameIndex(extremes, long.MaxValue));
    }

    // ══════════════════════════════════════════════════════════════
    //  2. FindContainingFrameIndex
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void FindContainingFrameIndex_HandlesEmptySingleBoundsAndExactTransitions()
    {
        Assert.Equal(-1, TimelineMath.FindContainingFrameIndex(null, 0L));
        Assert.Equal(-1, TimelineMath.FindContainingFrameIndex(Array.Empty<long>(), 10_000L));
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex([100_000L], 0L));
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex([100_000L], 100_000L));
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex([100_000L], 999_999L));

        long[] vfr = [0L, 400_000L, 450_000L, 500_000L, 550_000L];
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex(vfr, -1_000L));
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex(vfr, 0L));
        Assert.Equal(0, TimelineMath.FindContainingFrameIndex(vfr, 399_999L));
        Assert.Equal(1, TimelineMath.FindContainingFrameIndex(vfr, 400_000L));
        Assert.Equal(1, TimelineMath.FindContainingFrameIndex(vfr, 449_999L));
        Assert.Equal(2, TimelineMath.FindContainingFrameIndex(vfr, 450_000L));
        Assert.Equal(3, TimelineMath.FindContainingFrameIndex(vfr, 549_999L));
        Assert.Equal(4, TimelineMath.FindContainingFrameIndex(vfr, 550_000L));
        Assert.Equal(4, TimelineMath.FindContainingFrameIndex(vfr, 9_000_000L));
    }

    // ══════════════════════════════════════════════════════════════
    //  3. ComputeRulerMajorStepUs (both overloads)
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void ComputeRulerMajorStepUs_HandlesInvalidInputsAndSelectsReadableSteps()
    {
        // Guard against zero / negative / non-finite density or dimensions
        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(0.0));
        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(-0.001));
        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(double.NaN));
        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(double.PositiveInfinity));
        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(0L, 800.0));
        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(1_500_000L, 0.0));
        Assert.Equal(500_000L, TimelineMath.ComputeRulerMajorStepUs(1_500_000L, double.NaN));

        // Ultra-wide zoom -> smallest 50ms step
        Assert.Equal(50_000L, TimelineMath.ComputeRulerMajorStepUs(1_000_000L, 2400.0, minLabelGapPx: 68.0));

        // 1.5s @ 750px -> 0.0005 px/us -> minStep = 68 / 0.0005 = 136_000 us -> 200_000 us (0.2s)
        Assert.Equal(200_000L, TimelineMath.ComputeRulerMajorStepUs(1_500_000L, 750.0, minLabelGapPx: 68.0));

        // 3s @ 400px -> minStep = 510_000 us -> 1_000_000 us (1.0s)
        Assert.Equal(1_000_000L, TimelineMath.ComputeRulerMajorStepUs(3_000_000L, 400.0, minLabelGapPx: 68.0));

        // Long 10-minute+ timeline -> rounds up to whole minutes >= 10m
        long veryLong = TimelineMath.ComputeRulerMajorStepUs(pixelsPerUs: 0.00000005, minLabelGapPx: 76.0);
        Assert.True(veryLong >= 600_000_000L);
        Assert.Equal(0L, veryLong % 60_000_000L);

        // Invalid minLabelGapPx falls back to 76px default
        Assert.Equal(
            TimelineMath.ComputeRulerMajorStepUs(0.0002, 76.0),
            TimelineMath.ComputeRulerMajorStepUs(0.0002, double.NaN));
        Assert.Equal(
            TimelineMath.ComputeRulerMajorStepUs(0.0002, 76.0),
            TimelineMath.ComputeRulerMajorStepUs(0.0002, -10.0));

        // Monotonicity with respect to gap size and zoom density
        long compactGap = TimelineMath.ComputeRulerMajorStepUs(2_000_000L, 800.0, minLabelGapPx: 40.0);
        long wideGap = TimelineMath.ComputeRulerMajorStepUs(2_000_000L, 800.0, minLabelGapPx: 140.0);
        Assert.True(wideGap >= compactGap);

        long zoomedIn = TimelineMath.ComputeRulerMajorStepUs(pixelsPerUs: 0.001, minLabelGapPx: 76.0);
        long zoomedOut = TimelineMath.ComputeRulerMajorStepUs(pixelsPerUs: 0.0001, minLabelGapPx: 76.0);
        Assert.True(zoomedOut >= zoomedIn);
    }

    // ══════════════════════════════════════════════════════════════
    //  4. ComputePlaybackPageScrollOffset
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void ComputePlaybackPageScrollOffset_AdvancesPagesCleanlyWithoutJitter()
    {
        // No overflow or degenerate dimensions -> 0
        Assert.Equal(0.0, TimelineMath.ComputePlaybackPageScrollOffset(50.0, 800.0, 800.0, 400.0), 6);
        Assert.Equal(0.0, TimelineMath.ComputePlaybackPageScrollOffset(50.0, 0.0, 2000.0, 400.0), 6);
        Assert.Equal(0.0, TimelineMath.ComputePlaybackPageScrollOffset(50.0, 500.0, 2000.0, double.NaN), 6);

        // Playhead comfortably inside viewport -> scroll stays unchanged (zero jitter)
        Assert.Equal(200.0, TimelineMath.ComputePlaybackPageScrollOffset(
            currentScrollOffset: 200.0,
            viewportWidth: 500.0,
            canvasWidth: 2000.0,
            playheadCanvasX: 450.0,
            rightTriggerMarginPx: 24.0,
            leftLeadPaddingPx: 36.0), 6);

        // Playhead crosses right trigger margin (200 + 500 - 24 = 676) -> pages forward to playhead - 36
        Assert.Equal(650.0, TimelineMath.ComputePlaybackPageScrollOffset(
            currentScrollOffset: 200.0,
            viewportWidth: 500.0,
            canvasWidth: 2000.0,
            playheadCanvasX: 686.0,
            rightTriggerMarginPx: 24.0,
            leftLeadPaddingPx: 36.0), 6);

        // Playhead near canvas right edge -> clamped to maxScroll (1500)
        Assert.Equal(1500.0, TimelineMath.ComputePlaybackPageScrollOffset(
            currentScrollOffset: 200.0,
            viewportWidth: 500.0,
            canvasWidth: 2000.0,
            playheadCanvasX: 1990.0,
            rightTriggerMarginPx: 24.0,
            leftLeadPaddingPx: 36.0), 6);

        // Loop wrap back to left of viewport -> scrolls cleanly to 0
        Assert.Equal(0.0, TimelineMath.ComputePlaybackPageScrollOffset(
            currentScrollOffset: 800.0,
            viewportWidth: 500.0,
            canvasWidth: 2000.0,
            playheadCanvasX: 14.0,
            rightTriggerMarginPx: 24.0,
            leftLeadPaddingPx: 36.0), 6);

        // Jump leftward to mid-canvas off-screen -> positions with leftLeadPaddingPx
        Assert.Equal(164.0, TimelineMath.ComputePlaybackPageScrollOffset(
            currentScrollOffset: 800.0,
            viewportWidth: 500.0,
            canvasWidth: 2000.0,
            playheadCanvasX: 200.0,
            rightTriggerMarginPx: 24.0,
            leftLeadPaddingPx: 36.0), 6);
    }

    // ══════════════════════════════════════════════════════════════
    //  5. ComputeMinimalRevealScrollOffset
    // ══════════════════════════════════════════════════════════════

    [Fact]
    public void ComputeMinimalRevealScrollOffset_PerformsMinimalClampedReveal()
    {
        // No scroll room or invalid viewport -> 0
        Assert.Equal(0.0, TimelineMath.ComputeMinimalRevealScrollOffset(40.0, 800.0, 100.0, 200.0, 800.0), 6);
        Assert.Equal(0.0, TimelineMath.ComputeMinimalRevealScrollOffset(40.0, 1.0, 100.0, 200.0, 2000.0), 6);
        Assert.Equal(0.0, TimelineMath.ComputeMinimalRevealScrollOffset(40.0, double.NaN, 100.0, 200.0, 2000.0), 6);

        // Target already fully visible inside [200+2, 700-2] -> unchanged
        Assert.Equal(200.0, TimelineMath.ComputeMinimalRevealScrollOffset(
            currentScrollOffset: 200.0,
            viewportWidth: 500.0,
            targetLeftX: 250.0,
            targetRightX: 600.0,
            canvasWidth: 2000.0,
            edgePaddingPx: 24.0), 6);

        // Target extends past right edge -> minimal shift right so targetRightX + pad aligns with viewport right
        Assert.Equal(276.0, TimelineMath.ComputeMinimalRevealScrollOffset(
            currentScrollOffset: 0.0,
            viewportWidth: 500.0,
            targetLeftX: 300.0,
            targetRightX: 752.0,
            canvasWidth: 2000.0,
            edgePaddingPx: 24.0), 6);

        // Target off to the left -> minimal shift left so targetLeftX - pad aligns with viewport left
        Assert.Equal(126.0, TimelineMath.ComputeMinimalRevealScrollOffset(
            currentScrollOffset: 600.0,
            viewportWidth: 500.0,
            targetLeftX: 150.0,
            targetRightX: 250.0,
            canvasWidth: 2000.0,
            edgePaddingPx: 24.0), 6);

        // Target near start or end clamps cleanly to [0, maxScroll]
        Assert.Equal(0.0, TimelineMath.ComputeMinimalRevealScrollOffset(600.0, 500.0, 10.0, 60.0, 2000.0, 24.0), 6);
        Assert.Equal(1500.0, TimelineMath.ComputeMinimalRevealScrollOffset(0.0, 500.0, 1950.0, 1995.0, 2000.0, 24.0), 6);
    }
}
