using System;
using System.Collections.Generic;

namespace LivePhotoBox.Models;

/// <summary>
/// 编辑页时间轴展示模式：连续时间片段模式（<see cref="FitToWidth"/>）或逐帧等宽卡片模式（<see cref="FrameProportional"/>）。
/// </summary>
public enum TimelineDisplayMode
{
    FitToWidth = 0,
    FrameProportional = 1
}

/// <summary>
/// 闭区间帧索引范围，用于胶片条缩略图按需预取。
/// </summary>
public readonly record struct TimelineFrameRange(int FirstFrameIndex, int LastFrameIndex)
{
    public static TimelineFrameRange Empty => new(-1, -1);
    public bool IsEmpty => FirstFrameIndex < 0 || LastFrameIndex < FirstFrameIndex;
    public int Count => IsEmpty ? 0 : LastFrameIndex - FirstFrameIndex + 1;
}

/// <summary>
/// Canonical pure timeline math helpers (Single Source of Truth for Core and GUI Waves 3–5).
/// Zero UI framework dependencies and deterministic across VFR/CFR timelines.
/// </summary>
public static class TimelineMath
{
    private static readonly long[] RulerMajorStepCandidatesUs =
    [
        50_000L,      // 0.05s
        100_000L,     // 0.1s
        200_000L,     // 0.2s
        250_000L,     // 0.25s
        500_000L,     // 0.5s
        1_000_000L,   // 1s
        2_000_000L,   // 2s
        5_000_000L,   // 5s
        10_000_000L,  // 10s
        15_000_000L,  // 15s
        30_000_000L,  // 30s
        60_000_000L,  // 1m
        120_000_000L, // 2m
        300_000_000L, // 5m
        600_000_000L  // 10m
    ];

    /// <summary>
    /// Finds the frame index <c>i</c> containing <paramref name="targetUs"/> such that
    /// <c>frameStartUs[i] &lt;= targetUs &lt; frameStartUs[i + 1]</c> via O(log N) binary search.
    /// Returns <c>-1</c> when <paramref name="frameStartUs"/> is null or empty.
    /// </summary>
    public static int FindContainingFrameIndex(IReadOnlyList<long>? frameStartUs, long targetUs)
    {
        int count = frameStartUs?.Count ?? 0;
        if (count <= 0)
            return -1;
        if (targetUs <= frameStartUs![0])
            return 0;
        if (targetUs >= frameStartUs[count - 1])
            return count - 1;

        int lo = 0;
        int hi = count - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo + 1) >> 1);
            if (frameStartUs[mid] <= targetUs)
                lo = mid;
            else
                hi = mid - 1;
        }
        return lo;
    }

    /// <summary>
    /// Finds the frame index whose PTS in <paramref name="frameStartUs"/> is closest to
    /// <paramref name="targetUs"/> using O(log N) binary search on monotonic non-negative arrays
    /// (with safe O(N) fallback if sentinel negative or non-monotonic entries are present).
    /// Ties favor the earliest matching frame index. Returns <c>-1</c> when empty.
    /// </summary>
    public static int FindNearestFrameIndex(IReadOnlyList<long>? frameStartUs, long targetUs)
    {
        int count = frameStartUs?.Count ?? 0;
        if (count <= 0)
            return -1;
        if (count == 1)
            return 0;

        if (frameStartUs![0] >= 0 && frameStartUs[count - 1] >= frameStartUs[0])
        {
            int lo = 0;
            int hi = count - 1;
            bool monotonic = true;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                long cur = frameStartUs[mid];
                long next = frameStartUs[mid + 1];
                if (cur < 0 || next < cur)
                {
                    monotonic = false;
                    break;
                }
                if (cur < targetUs)
                    lo = mid + 1;
                else
                    hi = mid;
            }

            if (monotonic && frameStartUs[lo] >= 0)
            {
                int best = lo;
                ulong bestDiff = UnsignedAbsDiff(frameStartUs[lo], targetUs);

                int prev = lo - 1;
                while (prev >= 0 && frameStartUs[prev] < 0)
                    prev--;
                if (prev >= 0)
                {
                    ulong prevDiff = UnsignedAbsDiff(frameStartUs[prev], targetUs);
                    // Preserve earlier index on exact tie.
                    if (prevDiff <= bestDiff)
                        best = prev;
                }

                // If multiple identical PTS entries share the best distance, return the earliest one.
                while (best > 0 && frameStartUs[best - 1] == frameStartUs[best])
                    best--;
                return best;
            }
        }

        int linearBest = 0;
        ulong linearBestDiff = ulong.MaxValue;
        for (int i = 0; i < count; i++)
        {
            long pts = frameStartUs[i];
            if (pts < 0) continue;

            ulong diff = UnsignedAbsDiff(pts, targetUs);
            if (diff < linearBestDiff)
            {
                linearBestDiff = diff;
                linearBest = i;
            }
        }
        return linearBest;
    }

    /// <summary>
    /// Computes the major ruler tick interval in microseconds for a given pixel density
    /// (<paramref name="pixelsPerUs"/>) so adjacent labels stay at least
    /// <paramref name="minLabelGapPx"/> apart.
    /// </summary>
    public static long ComputeRulerMajorStepUs(double pixelsPerUs, double minLabelGapPx = 76.0)
    {
        if (!double.IsFinite(pixelsPerUs) || pixelsPerUs <= 0.0)
            return 500_000L;

        double safeGapPx = double.IsFinite(minLabelGapPx) && minLabelGapPx > 0.0 ? minLabelGapPx : 76.0;
        double minStepUs = Math.Max(50_000.0, safeGapPx / pixelsPerUs);

        for (int i = 0; i < RulerMajorStepCandidatesUs.Length; i++)
        {
            if (RulerMajorStepCandidatesUs[i] >= minStepUs)
                return RulerMajorStepCandidatesUs[i];
        }

        long minutes = (long)Math.Ceiling(minStepUs / 60_000_000.0);
        return Math.Max(600_000_000L, minutes * 60_000_000L);
    }

    /// <summary>
    /// Computes the major ruler tick interval in microseconds from total duration and track pixel width.
    /// </summary>
    public static long ComputeRulerMajorStepUs(long totalDurationUs, double trackWidthPx, double minLabelGapPx = 76.0)
    {
        if (totalDurationUs <= 0L || !double.IsFinite(trackWidthPx) || trackWidthPx <= 0.0)
            return 500_000L;

        return ComputeRulerMajorStepUs(trackWidthPx / totalDurationUs, minLabelGapPx);
    }

    /// <summary>
    /// Computes page-advance horizontal scroll offset during zoomed playback so the playhead
    /// stays comfortably visible without jarring per-frame jitter.
    /// </summary>
    public static double ComputePlaybackPageScrollOffset(
        double currentScrollOffset,
        double viewportWidth,
        double canvasWidth,
        double playheadCanvasX,
        double rightTriggerMarginPx = 24.0,
        double leftLeadPaddingPx = 36.0)
    {
        double maxScroll = Math.Max(0.0, canvasWidth - viewportWidth);
        if (maxScroll <= 1.0 || !double.IsFinite(viewportWidth) || viewportWidth <= 4.0 || !double.IsFinite(playheadCanvasX))
            return 0.0;

        double safeCur = Math.Clamp(double.IsFinite(currentScrollOffset) ? currentScrollOffset : 0.0, 0.0, maxScroll);
        double triggerMargin = Math.Clamp(rightTriggerMarginPx, 4.0, viewportWidth * 0.25);
        double leadPad = Math.Clamp(leftLeadPaddingPx, 8.0, viewportWidth * 0.3);

        if (playheadCanvasX > safeCur + viewportWidth - triggerMargin)
            return Math.Clamp(playheadCanvasX - leadPad, 0.0, maxScroll);

        if (playheadCanvasX < safeCur + 4.0)
            return Math.Clamp(playheadCanvasX - leadPad, 0.0, maxScroll);

        return safeCur;
    }

    /// <summary>
    /// Computes the minimal horizontal scroll offset change needed to bring
    /// [<paramref name="targetLeftX"/>, <paramref name="targetRightX"/>] into the visible viewport.
    /// </summary>
    public static double ComputeMinimalRevealScrollOffset(
        double currentScrollOffset,
        double viewportWidth,
        double targetLeftX,
        double targetRightX,
        double canvasWidth,
        double edgePaddingPx = 24.0)
    {
        double maxScroll = Math.Max(0.0, canvasWidth - viewportWidth);
        if (maxScroll <= 1.0 || !double.IsFinite(viewportWidth) || viewportWidth <= 2.0)
            return 0.0;

        double safeCur = Math.Clamp(double.IsFinite(currentScrollOffset) ? currentScrollOffset : 0.0, 0.0, maxScroll);
        double pad = Math.Clamp(edgePaddingPx, 4.0, viewportWidth * 0.25);

        if (targetLeftX >= safeCur + 2.0 && targetRightX <= safeCur + viewportWidth - 2.0)
            return safeCur;

        if (targetLeftX < safeCur + 2.0)
            return Math.Clamp(targetLeftX - pad, 0.0, maxScroll);

        return Math.Clamp(targetRightX + pad - viewportWidth, 0.0, maxScroll);
    }

    private static ulong UnsignedAbsDiff(long a, long b) =>
        a >= b ? (ulong)(a - b) : (ulong)(b - a);
}
