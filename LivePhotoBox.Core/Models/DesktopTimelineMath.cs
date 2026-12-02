using System;
using System.Collections.Generic;

namespace LivePhotoBox.Models;

/// <summary>
/// 桌面端时间轴的胶片排布模式。
/// </summary>
public enum TimelineDisplayMode
{
    /// <summary>顶格适配：无论窗口宽窄，100% 缩放时整条时间轴左右顶格铺满视口。</summary>
    FitToWidth = 0,

    /// <summary>等比逐帧：每一帧保持独立方格缩略图比例（不压缩），超出视口时可流畅横向滚动。</summary>
    FrameProportional = 1
}

/// <summary>
/// 桌面端 Win2D 时间轴单坐标系几何布局。
/// </summary>
public readonly record struct DesktopTimelineLayout(
    double CanvasWidth,
    double TrackLeft,
    double TrackWidth,
    double FrameWidth,
    double ZoomFactor);

/// <summary>
/// 裁剪入/出点手柄命中结果。
/// </summary>
public enum TimelineTrimHandleHit
{
    None = 0,
    Start = 1,
    End = 2
}

/// <summary>
/// 纯桌面端高精度时间轴（Win2D）坐标映射、缩放、标尺步长与手柄命中纯函数集合。
/// 无任何 UI 框架依赖，可直接进行单元测试。
/// </summary>
public static class DesktopTimelineMath
{
    public const double MinZoomFactor = 1.0;
    public const double MaxZoomFactor = 4.0;

    /// <summary>
    /// 将缩放系数夹持到合法桌面区间 [1.0, 4.0]。
    /// </summary>
    public static double ClampZoom(double zoomFactor)
    {
        if (!double.IsFinite(zoomFactor))
            return MinZoomFactor;
        return Math.Clamp(zoomFactor, MinZoomFactor, MaxZoomFactor);
    }

    /// <summary>
    /// 基于视口宽度、缩放倍数与总帧数计算统一轨道坐标系。
    /// </summary>
    public static DesktopTimelineLayout ComputeLayout(
        double viewportWidth,
        double zoomFactor,
        int frameCount,
        double horizontalPadding = 14.0)
    {
        double safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 480.0;
        double safePadding = double.IsFinite(horizontalPadding) && horizontalPadding >= 0 ? horizontalPadding : 0.0;
        double clampedZoom = ClampZoom(zoomFactor);

        double canvasWidth = Math.Max(safeViewport, Math.Round(safeViewport * clampedZoom));
        double trackWidth = Math.Max(1.0, canvasWidth - safePadding * 2.0);
        int safeCount = Math.Max(1, frameCount);
        double frameWidth = trackWidth / safeCount;

        return new DesktopTimelineLayout(
            CanvasWidth: canvasWidth,
            TrackLeft: safePadding,
            TrackWidth: trackWidth,
            FrameWidth: frameWidth,
            ZoomFactor: clampedZoom);
    }

    /// <summary>
    /// 基于指定显示模式（顶格适配 vs 等比逐帧）计算桌面时间轴统一轨道坐标系。
    /// </summary>
    public static DesktopTimelineLayout ComputeLayout(
        double viewportWidth,
        double zoomFactor,
        int frameCount,
        TimelineDisplayMode displayMode,
        double proportionalBaseFrameWidth = 52.0,
        double horizontalPadding = 14.0)
    {
        if (displayMode != TimelineDisplayMode.FrameProportional)
            return ComputeLayout(viewportWidth, zoomFactor, frameCount, horizontalPadding);

        double safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 480.0;
        double safePadding = double.IsFinite(horizontalPadding) && horizontalPadding >= 0 ? horizontalPadding : 0.0;
        double safeBase = double.IsFinite(proportionalBaseFrameWidth) && proportionalBaseFrameWidth > 4.0
            ? proportionalBaseFrameWidth
            : 52.0;
        double clampedZoom = ClampZoom(zoomFactor);
        int safeCount = Math.Max(1, frameCount);

        double frameWidth = Math.Max(12.0, Math.Round(safeBase * clampedZoom));
        double trackWidth = safeCount * frameWidth;
        double canvasWidth = Math.Max(safeViewport, trackWidth + safePadding * 2.0);

        return new DesktopTimelineLayout(
            CanvasWidth: canvasWidth,
            TrackLeft: safePadding,
            TrackWidth: trackWidth,
            FrameWidth: frameWidth,
            ZoomFactor: clampedZoom);
    }

    /// <summary>
    /// 将画布 X 坐标吸附到最近的离散帧边界索引 boundaryIndex ∈ [0, frameCount]。
    /// </summary>
    public static int SnapXToFrameBoundary(double x, int frameCount, DesktopTimelineLayout layout)
    {
        if (frameCount <= 0 || layout.FrameWidth <= 0 || !double.IsFinite(x))
            return 0;

        int raw = (int)Math.Round((x - layout.TrackLeft) / layout.FrameWidth, MidpointRounding.AwayFromZero);
        return Math.Clamp(raw, 0, frameCount);
    }

    /// <summary>
    /// 将帧边界索引 boundaryIndex ∈ [0, frameCount] 转换为精确微秒时间戳。
    /// 边界 0 对应 0us，边界 frameCount 对应 totalDurationUs，中间边界对应下一帧起点时间。
    /// </summary>
    public static long FrameBoundaryToTimeUs(
        int boundaryIndex,
        IReadOnlyList<long> frameStartUs,
        long totalDurationUs)
    {
        long safeTotal = Math.Max(0L, totalDurationUs);
        int count = frameStartUs?.Count ?? 0;
        if (count <= 0 || boundaryIndex <= 0)
            return 0L;
        if (boundaryIndex >= count)
            return safeTotal;

        long ts = frameStartUs![boundaryIndex];
        return Math.Clamp(ts, 0L, safeTotal);
    }

    /// <summary>
    /// 将微秒时间戳吸附回最近的离散帧边界索引 boundaryIndex ∈ [0, frameCount]。
    /// </summary>
    public static int TimeUsToNearestFrameBoundary(
        long timeUs,
        IReadOnlyList<long> frameStartUs,
        long totalDurationUs)
    {
        int count = frameStartUs?.Count ?? 0;
        if (count <= 0)
            return 0;

        long safeTotal = Math.Max(0L, totalDurationUs);
        long clamped = Math.Clamp(timeUs, 0L, safeTotal);

        int bestIdx = 0;
        long bestDiff = Math.Abs(clamped - 0L);

        for (int i = 1; i < count; i++)
        {
            long candidate = Math.Clamp(frameStartUs![i], 0L, safeTotal);
            long diff = Math.Abs(clamped - candidate);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }

        long endDiff = Math.Abs(clamped - safeTotal);
        if (endDiff <= bestDiff)
            bestIdx = count;

        return bestIdx;
    }

    /// <summary>
    /// 夹持裁剪起止帧边界，保证至少保留 minSpanFrames 帧（默认 1 帧）且不越界。
    /// </summary>
    public static (int StartBoundary, int EndBoundary) ClampTrimBoundaries(
        int startBoundary,
        int endBoundary,
        int frameCount,
        bool editingStart,
        int minSpanFrames = 1)
    {
        if (frameCount <= 0)
            return (0, 0);

        int safeMin = Math.Clamp(minSpanFrames, 1, frameCount);
        int s = Math.Clamp(startBoundary, 0, frameCount - safeMin);
        int e = Math.Clamp(endBoundary, safeMin, frameCount);

        if (editingStart)
        {
            if (s > e - safeMin)
                s = Math.Max(0, e - safeMin);
        }
        else
        {
            if (e < s + safeMin)
                e = Math.Min(frameCount, s + safeMin);
        }

        return (s, e);
    }

    /// <summary>
    /// 获取第 frameIndex 帧的中心 X 坐标。
    /// </summary>
    public static double FrameIndexToCenterX(int frameIndex, int frameCount, DesktopTimelineLayout layout)
    {
        if (frameCount <= 0)
            return layout.TrackLeft;
        int clamped = Math.Clamp(frameIndex, 0, frameCount - 1);
        return layout.TrackLeft + (clamped + 0.5) * layout.FrameWidth;
    }

    /// <summary>
    /// 获取帧边界 boundaryIndex ∈ [0, frameCount] 的 X 坐标。
    /// </summary>
    public static double FrameBoundaryToX(int boundaryIndex, int frameCount, DesktopTimelineLayout layout)
    {
        if (frameCount <= 0)
            return layout.TrackLeft;
        int clamped = Math.Clamp(boundaryIndex, 0, frameCount);
        return layout.TrackLeft + clamped * layout.FrameWidth;
    }

    /// <summary>
    /// 将画布 X 坐标映射为 0-based 帧索引；无帧时返回 -1。
    /// </summary>
    public static int XToFrameIndex(double x, int frameCount, DesktopTimelineLayout layout)
    {
        if (frameCount <= 0 || layout.FrameWidth <= 0 || !double.IsFinite(x))
            return -1;
        int raw = (int)Math.Floor((x - layout.TrackLeft) / layout.FrameWidth);
        return Math.Clamp(raw, 0, frameCount - 1);
    }

    /// <summary>
    /// 将微秒时间戳映射到轨道 X 坐标。
    /// </summary>
    public static double TimeUsToX(long timeUs, long totalDurationUs, DesktopTimelineLayout layout)
    {
        if (totalDurationUs <= 0)
            return layout.TrackLeft;
        double ratio = Math.Clamp(timeUs / (double)totalDurationUs, 0.0, 1.0);
        return layout.TrackLeft + ratio * layout.TrackWidth;
    }

    /// <summary>
    /// 将轨道 X 坐标映射回微秒时间戳。
    /// </summary>
    public static long XToTimeUs(double x, long totalDurationUs, DesktopTimelineLayout layout)
    {
        if (totalDurationUs <= 0 || layout.TrackWidth <= 0 || !double.IsFinite(x))
            return 0L;
        double ratio = Math.Clamp((x - layout.TrackLeft) / layout.TrackWidth, 0.0, 1.0);
        return (long)Math.Round(ratio * totalDurationUs);
    }

    /// <summary>
    /// 命中检测桌面裁剪入/出点纤细手柄；当两个手柄距离极近时，优先命中距离更近的一侧。
    /// </summary>
    public static TimelineTrimHandleHit HitTestTrimHandle(
        double x,
        double startEdgeX,
        double endEdgeX,
        double tolerancePx = 8.0)
    {
        if (!double.IsFinite(x) || tolerancePx <= 0)
            return TimelineTrimHandleHit.None;

        double distStart = Math.Abs(x - startEdgeX);
        double distEnd = Math.Abs(x - endEdgeX);

        bool hitStart = distStart <= tolerancePx;
        bool hitEnd = distEnd <= tolerancePx;

        if (hitStart && hitEnd)
            return distStart <= distEnd ? TimelineTrimHandleHit.Start : TimelineTrimHandleHit.End;
        if (hitStart)
            return TimelineTrimHandleHit.Start;
        if (hitEnd)
            return TimelineTrimHandleHit.End;
        return TimelineTrimHandleHit.None;
    }

    /// <summary>
    /// 根据轨道总时长与可用宽度，计算顶部时间标尺的主刻度间隔（微秒），避免刻度文字重叠。
    /// </summary>
    public static long ComputeRulerMajorStepUs(long totalDurationUs, double trackWidthPx, double minLabelSpacingPx = 68.0)
    {
        if (totalDurationUs <= 0 || trackWidthPx <= 0)
            return 500_000L;

        double pxPerSec = trackWidthPx / (totalDurationUs / 1_000_000.0);
        if (!double.IsFinite(pxPerSec) || pxPerSec <= 0)
            return 500_000L;

        double minStepSec = Math.Max(0.05, minLabelSpacingPx / pxPerSec);
        long[] candidatesUs =
        {
            50_000L,    // 0.05s
            100_000L,   // 0.1s
            200_000L,   // 0.2s
            250_000L,   // 0.25s
            500_000L,   // 0.5s
            1_000_000L, // 1.0s
            2_000_000L, // 2.0s
            5_000_000L  // 5.0s
        };

        foreach (long candidate in candidatesUs)
        {
            if (candidate / 1_000_000.0 >= minStepSec)
                return candidate;
        }

        return 10_000_000L;
    }

    /// <summary>
    /// 计算缩放后维持锚点（如鼠标 X 或当前播放头）不跳动的新水平滚动偏移量。
    /// </summary>
    public static double ComputeAnchoredScrollOffset(
        double oldScrollOffset,
        double anchorViewportX,
        double oldCanvasWidth,
        double newCanvasWidth,
        double viewportWidth)
    {
        if (oldCanvasWidth <= 0 || newCanvasWidth <= viewportWidth)
            return 0.0;

        double contentAnchorX = oldScrollOffset + anchorViewportX;
        double ratio = Math.Clamp(contentAnchorX / oldCanvasWidth, 0.0, 1.0);
        double targetOffset = ratio * newCanvasWidth - anchorViewportX;
        double maxScroll = Math.Max(0.0, newCanvasWidth - viewportWidth);
        return Math.Clamp(targetOffset, 0.0, maxScroll);
    }
}
