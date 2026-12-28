using System;
using System.Collections.Generic;

namespace LivePhotoBox.Models;

/// <summary>
/// 两个相邻时间轴封面标记胶囊的水平定位结果（像素）。
/// </summary>
public readonly record struct CoverPinLayout(double FirstLeft, double SecondLeft);

/// <summary>
/// 静态主图与动态视频帧的分辨率差异评估结果。
/// </summary>
public readonly record struct ResolutionComparisonHint(
    bool HasMeaningfulDifference,
    int StillWidth,
    int StillHeight,
    int VideoWidth,
    int VideoHeight);

/// <summary>
/// 第 2 步时间轴播放对齐、动态封面标记防碰撞定位与分辨率差异评估纯函数集合。
/// </summary>
public static class EditTimelineMetrics
{
    /// <summary>
    /// 在给定 PTS（微秒）序列中寻找距离目标时间戳最近的帧索引；空序列返回 -1。
    /// 差值完全相同时保留先出现的帧，兼容非严格单调或含 -1 特殊帧的序列。
    /// </summary>
    public static int FindNearestFrameIndex(IReadOnlyList<long> framePtsUs, long targetPtsUs)
    {
        if (framePtsUs == null || framePtsUs.Count == 0)
            return -1;
        if (framePtsUs.Count == 1)
            return 0;

        // Exact O(N) scan for short sequences (preserves -1 / non-monotonic contract in <300ns);
        // O(log N) binary search for long (>256) monotonic video probe arrays with overflow-safe ulong distance.
        int n = framePtsUs.Count;
        if (n >= 256 && framePtsUs[0] >= 0 && framePtsUs[n - 1] >= framePtsUs[0])
        {
            int lo = 0, hi = n - 1;
            bool monotonic = true;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                long mp = framePtsUs[mid];
                long mpNext = framePtsUs[mid + 1];
                if (mp < 0 || mpNext < mp)
                {
                    monotonic = false;
                    break;
                }
                if (mp < targetPtsUs)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            if (monotonic && framePtsUs[lo] >= 0)
            {
                static ulong UnsignedAbsDiff(long a, long b) =>
                    a >= b ? (ulong)(a - b) : (ulong)(b - a);

                int best = lo;
                ulong bestD = UnsignedAbsDiff(framePtsUs[lo], targetPtsUs);
                int prevIdx = lo - 1;
                while (prevIdx >= 0 && framePtsUs[prevIdx] < 0)
                    prevIdx--;
                if (prevIdx >= 0)
                {
                    ulong prevD = UnsignedAbsDiff(framePtsUs[prevIdx], targetPtsUs);
                    // Preserve earlier index on tie.
                    if (prevD <= bestD)
                    {
                        best = prevIdx;
                        bestD = prevD;
                    }
                }
                while (best > 0 && framePtsUs[best - 1] == framePtsUs[best])
                    best--;
                return best;
            }
        }

        int bestIndex = 0;
        long bestDiff = long.MaxValue;
        for (int i = 0; i < n; i++)
        {
            long pts = framePtsUs[i];
            if (pts < 0) continue;

            long diff = pts >= targetPtsUs ? pts - targetPtsUs : targetPtsUs - pts;
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    /// <summary>
    /// 将帧索引归一化到 [0, 1] 轨道比例；不足两帧时居中返回 0.5。
    /// </summary>
    public static double ComputeNormalizedPosition(int frameIndex, int totalFrames)
    {
        if (totalFrames <= 1)
            return 0.5;

        int clamped = Math.Clamp(frameIndex, 0, totalFrames - 1);
        return Math.Clamp(clamped / (double)(totalFrames - 1), 0.0, 1.0);
    }

    /// <summary>
    /// 在给定轨道宽度内按比例居中放置两个标记胶囊，若间距小于 minGap 则保持相对顺序推开并夹持在边界内。
    /// </summary>
    public static CoverPinLayout ComputeNonOverlappingPinOffsets(
        double trackWidth,
        double firstRatio,
        double firstWidth,
        double secondRatio,
        double secondWidth,
        double minGap = 6.0)
    {
        if (!double.IsFinite(trackWidth) || trackWidth <= 0)
            return new CoverPinLayout(0, 0);

        double safeFirstWidth = Math.Max(0, double.IsFinite(firstWidth) ? firstWidth : 0);
        double safeSecondWidth = Math.Max(0, double.IsFinite(secondWidth) ? secondWidth : 0);
        double safeGap = Math.Max(0, double.IsFinite(minGap) ? minGap : 0);

        double clampedR1 = Math.Clamp(double.IsFinite(firstRatio) ? firstRatio : 0.5, 0.0, 1.0);
        double clampedR2 = Math.Clamp(double.IsFinite(secondRatio) ? secondRatio : 0.5, 0.0, 1.0);

        double maxFirstLeft = Math.Max(0.0, trackWidth - safeFirstWidth);
        double maxSecondLeft = Math.Max(0.0, trackWidth - safeSecondWidth);

        double firstLeft = Math.Clamp(clampedR1 * trackWidth - safeFirstWidth / 2.0, 0.0, maxFirstLeft);
        double secondLeft = Math.Clamp(clampedR2 * trackWidth - safeSecondWidth / 2.0, 0.0, maxSecondLeft);

        bool firstOnLeft = clampedR1 <= clampedR2;
        if (firstOnLeft)
        {
            ResolvePairOverlap(
                ref firstLeft, safeFirstWidth, maxFirstLeft,
                ref secondLeft, safeSecondWidth, maxSecondLeft,
                safeGap, trackWidth);
        }
        else
        {
            ResolvePairOverlap(
                ref secondLeft, safeSecondWidth, maxSecondLeft,
                ref firstLeft, safeFirstWidth, maxFirstLeft,
                safeGap, trackWidth);
        }

        return new CoverPinLayout(firstLeft, secondLeft);
    }

    /// <summary>
    /// 判断静态主图与动态视频分辨率是否存在感知明显的差异（如 12MP/24MP 静态图 vs 1080p 视频）。
    /// </summary>
    public static ResolutionComparisonHint BuildResolutionComparisonHint(
        int stillWidth,
        int stillHeight,
        int videoWidth,
        int videoHeight)
    {
        if (stillWidth <= 0 || stillHeight <= 0 || videoWidth <= 0 || videoHeight <= 0)
            return new ResolutionComparisonHint(false, stillWidth, stillHeight, videoWidth, videoHeight);

        if (stillWidth == videoWidth && stillHeight == videoHeight)
            return new ResolutionComparisonHint(false, stillWidth, stillHeight, videoWidth, videoHeight);

        double stillArea = (double)stillWidth * stillHeight;
        double videoArea = (double)videoWidth * videoHeight;
        double areaRatio = Math.Max(stillArea, videoArea) / Math.Min(stillArea, videoArea);

        double widthDiffRatio = Math.Abs(stillWidth - videoWidth) / (double)Math.Min(stillWidth, videoWidth);
        double heightDiffRatio = Math.Abs(stillHeight - videoHeight) / (double)Math.Min(stillHeight, videoHeight);

        bool meaningful = areaRatio >= 1.15 || widthDiffRatio > 0.10 || heightDiffRatio > 0.10;
        return new ResolutionComparisonHint(meaningful, stillWidth, stillHeight, videoWidth, videoHeight);
    }

    private static void ResolvePairOverlap(
        ref double leftPos,
        double leftWidth,
        double leftMax,
        ref double rightPos,
        double rightWidth,
        double rightMax,
        double minGap,
        double trackWidth)
    {
        double currentGap = rightPos - (leftPos + leftWidth);
        if (currentGap >= minGap)
            return;

        double needed = minGap - currentGap;
        double shiftLeft = Math.Min(leftPos, needed / 2.0);
        leftPos -= shiftLeft;
        double remaining = needed - shiftLeft;

        double shiftRight = Math.Min(Math.Max(0.0, rightMax - rightPos), remaining);
        rightPos += shiftRight;
        remaining -= shiftRight;

        if (remaining > 0)
        {
            double extraLeft = Math.Min(leftPos, remaining);
            leftPos -= extraLeft;
        }

        leftPos = Math.Clamp(leftPos, 0.0, leftMax);
        rightPos = Math.Clamp(Math.Max(rightPos, leftPos + leftWidth + minGap), 0.0, rightMax);
        if (rightPos - (leftPos + leftWidth) < minGap && trackWidth >= leftWidth + rightWidth + minGap)
        {
            leftPos = Math.Clamp(rightPos - minGap - leftWidth, 0.0, leftMax);
        }
    }
}
