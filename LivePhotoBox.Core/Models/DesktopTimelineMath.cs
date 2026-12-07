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
/// 视觉胶片轨道上的单个等比代表帧瓦片几何描述（与离散逻辑帧解耦，消除窄帧条形码效应）。
/// </summary>
public readonly record struct TimelineVisualTile(
    double LeftX,
    double RightX,
    int RepresentativeFrameIndex);

/// <summary>
/// 连续微秒音频区间 [StartUs, EndUs]（不受视频离散帧边界限制）。
/// </summary>
public readonly record struct TimelineAudioRange(long StartUs, long EndUs)
{
    public static TimelineAudioRange Empty => new(0L, 0L);
    public bool IsEmpty => EndUs <= StartUs || EndUs <= 0L;
    public long DurationUs => IsEmpty ? 0L : (EndUs - Math.Max(0L, StartUs));
    public bool Contains(long timeUs) => !IsEmpty && timeUs >= StartUs && timeUs <= EndUs;
    public bool Overlaps(TimelineAudioRange other) => !IsEmpty && !other.IsEmpty && StartUs < other.EndUs && EndUs > other.StartUs;
}

/// <summary>
/// 纯桌面端高精度时间轴（Win2D）坐标映射、缩放、标尺步长与手柄命中纯函数集合。
/// 无任何 UI 框架依赖，可直接进行单元测试。
/// </summary>
public static class DesktopTimelineMath
{
    public const double MinZoomFactor = 1.0;
    public const double MaxZoomFactor = 4.0;
    public const double MaxAdaptiveZoomFactor = 64.0;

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
    /// 将缩放系数夹持到动态上限区间 [1.0, maxZoomFactor]。
    /// </summary>
    public static double ClampZoom(double zoomFactor, double maxZoomFactor)
    {
        double safeMax = double.IsFinite(maxZoomFactor)
            ? Math.Clamp(maxZoomFactor, MaxZoomFactor, MaxAdaptiveZoomFactor)
            : MaxZoomFactor;
        if (!double.IsFinite(zoomFactor))
            return MinZoomFactor;
        return Math.Clamp(zoomFactor, MinZoomFactor, safeMax);
    }

    /// <summary>
    /// 根据总帧数与视口宽度动态计算自适应最大缩放倍数，保证即使长视频放大到底时单帧也可展开至可点选宽度。
    /// </summary>
    public static double ComputeDynamicMaxZoom(
        double viewportWidth,
        int frameCount,
        double targetExpandedFrameWidthPx = 56.0)
    {
        double safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 64.0 ? viewportWidth : 480.0;
        int safeCount = Math.Max(1, frameCount);
        double needed = (safeCount * Math.Max(24.0, targetExpandedFrameWidthPx)) / safeViewport;
        return Math.Clamp(Math.Ceiling(needed * 2.0) * 0.5, MaxZoomFactor, MaxAdaptiveZoomFactor);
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

    /// <summary>
    /// 支持自适应最大缩放上限的统一轨道布局计算。
    /// </summary>
    public static DesktopTimelineLayout ComputeLayoutWithMaxZoom(
        double viewportWidth,
        double zoomFactor,
        int frameCount,
        TimelineDisplayMode displayMode,
        double maxZoomFactor,
        double proportionalBaseFrameWidth = 52.0,
        double horizontalPadding = 18.0)
    {
        double safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : 480.0;
        double safePadding = double.IsFinite(horizontalPadding) && horizontalPadding >= 0 ? horizontalPadding : 0.0;
        double clampedZoom = ClampZoom(zoomFactor, maxZoomFactor);
        int safeCount = Math.Max(1, frameCount);

        if (displayMode == TimelineDisplayMode.FrameProportional)
        {
            double safeBase = double.IsFinite(proportionalBaseFrameWidth) && proportionalBaseFrameWidth > 4.0
                ? proportionalBaseFrameWidth
                : 52.0;
            double propFrameW = Math.Max(12.0, Math.Round(safeBase * clampedZoom));
            double propTrackW = safeCount * propFrameW;
            double propCanvasW = Math.Max(safeViewport, propTrackW + safePadding * 2.0);
            return new DesktopTimelineLayout(
                CanvasWidth: propCanvasW,
                TrackLeft: safePadding,
                TrackWidth: propTrackW,
                FrameWidth: propFrameW,
                ZoomFactor: clampedZoom);
        }

        double canvasWidth = Math.Max(safeViewport, Math.Round(safeViewport * clampedZoom));
        double trackWidth = Math.Max(1.0, canvasWidth - safePadding * 2.0);
        double frameWidth = trackWidth / safeCount;
        return new DesktopTimelineLayout(
            CanvasWidth: canvasWidth,
            TrackLeft: safePadding,
            TrackWidth: trackWidth,
            FrameWidth: frameWidth,
            ZoomFactor: clampedZoom);
    }

    // ══════════════════════════════════════════════════════════════
    //  VFR 真实微秒时间轴坐标映射（标尺 / 声波 / 胶片 / 播放头 100% 统一坐标系）
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 获取离散帧边界 boundaryIndex ∈ [0, frameCount] 在统一时间主轴上的 X 坐标。
    /// 当提供有效递增 PTS 时严格按微秒线性映射，与顶部标尺和底部声波完全对齐；无 PTS 时平滑回退等分。
    /// </summary>
    public static double FrameBoundaryToXByPts(
        int boundaryIndex,
        int frameCount,
        IReadOnlyList<long>? frameStartUs,
        long totalDurationUs,
        DesktopTimelineLayout layout)
    {
        if (frameCount <= 0)
            return layout.TrackLeft;

        int clamped = Math.Clamp(boundaryIndex, 0, frameCount);
        if (totalDurationUs <= 0 || frameStartUs == null || frameStartUs.Count != frameCount)
            return FrameBoundaryToX(clamped, frameCount, layout);

        if (clamped == 0)
            return layout.TrackLeft;
        if (clamped >= frameCount)
            return layout.TrackLeft + layout.TrackWidth;

        long ts = Math.Clamp(frameStartUs[clamped], 0L, totalDurationUs);
        return TimeUsToX(ts, totalDurationUs, layout);
    }

    /// <summary>
    /// 获取第 frameIndex 帧在统一时间主轴上的视觉中心 X 坐标。
    /// </summary>
    public static double FrameCenterXByPts(
        int frameIndex,
        int frameCount,
        IReadOnlyList<long>? frameStartUs,
        long totalDurationUs,
        DesktopTimelineLayout layout)
    {
        if (frameCount <= 0)
            return layout.TrackLeft;

        int clamped = Math.Clamp(frameIndex, 0, frameCount - 1);
        double left = FrameBoundaryToXByPts(clamped, frameCount, frameStartUs, totalDurationUs, layout);
        double right = FrameBoundaryToXByPts(clamped + 1, frameCount, frameStartUs, totalDurationUs, layout);
        return (left + right) * 0.5;
    }

    /// <summary>
    /// 通过 O(log N) 二分查找将画布 X 坐标精确映射为当前时刻所属的 0-based 帧索引（完美兼容 VFR 变帧率）。
    /// </summary>
    public static int XToFrameIndexByPts(
        double x,
        int frameCount,
        IReadOnlyList<long>? frameStartUs,
        long totalDurationUs,
        DesktopTimelineLayout layout)
    {
        if (frameCount <= 0 || layout.TrackWidth <= 0 || !double.IsFinite(x))
            return -1;

        if (totalDurationUs <= 0 || frameStartUs == null || frameStartUs.Count != frameCount)
            return XToFrameIndex(x, frameCount, layout);

        if (x <= layout.TrackLeft)
            return 0;
        if (x >= layout.TrackLeft + layout.TrackWidth)
            return frameCount - 1;

        long targetUs = XToTimeUs(x, totalDurationUs, layout);
        return TimeUsToContainingFrameIndex(targetUs, frameStartUs);
    }

    /// <summary>
    /// 二分查找给定微秒时间戳所在的帧索引 i（满足 frameStartUs[i] &lt;= timeUs &lt; frameStartUs[i+1]）。
    /// </summary>
    public static int TimeUsToContainingFrameIndex(long timeUs, IReadOnlyList<long> frameStartUs)
    {
        int count = frameStartUs?.Count ?? 0;
        if (count <= 0)
            return -1;
        if (timeUs <= frameStartUs![0])
            return 0;
        if (timeUs >= frameStartUs[count - 1])
            return count - 1;

        int lo = 0;
        int hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            long midUs = frameStartUs[mid];
            if (midUs <= timeUs)
                lo = mid + 1;
            else
                hi = mid - 1;
        }
        return Math.Clamp(hi, 0, count - 1);
    }

    /// <summary>
    /// 将画布 X 坐标吸附到统一时间主轴上最近的离散帧边界 boundaryIndex ∈ [0, frameCount]。
    /// </summary>
    public static int SnapXToFrameBoundaryByPts(
        double x,
        int frameCount,
        IReadOnlyList<long>? frameStartUs,
        long totalDurationUs,
        DesktopTimelineLayout layout)
    {
        if (frameCount <= 0 || layout.TrackWidth <= 0 || !double.IsFinite(x))
            return 0;

        if (totalDurationUs <= 0 || frameStartUs == null || frameStartUs.Count != frameCount)
            return SnapXToFrameBoundary(x, frameCount, layout);

        long targetUs = XToTimeUs(x, totalDurationUs, layout);
        int idx = TimeUsToContainingFrameIndex(targetUs, frameStartUs);
        if (idx < 0)
            return 0;

        long leftUs = idx == 0 ? 0L : Math.Clamp(frameStartUs[idx], 0L, totalDurationUs);
        long rightUs = (idx + 1) >= frameCount ? totalDurationUs : Math.Clamp(frameStartUs[idx + 1], leftUs, totalDurationUs);
        return (targetUs - leftUs) <= (rightUs - targetUs) ? idx : (idx + 1);
    }

    /// <summary>
    /// 外置偏置裁剪手柄命中测试：左 [ 手柄主要向外侧延伸，右 ] 手柄主要向外侧延伸，
    /// 仅向帧内侵入极小 innerTolerancePx，彻底解决首尾帧被裁剪手柄遮挡无法点击选中的顽疾。
    /// </summary>
    public static TimelineTrimHandleHit HitTestOutboardTrimHandle(
        double x,
        double startEdgeX,
        double endEdgeX,
        double outerTolerancePx = 11.0,
        double innerTolerancePx = 2.5)
    {
        if (!double.IsFinite(x) || outerTolerancePx <= 0)
            return TimelineTrimHandleHit.None;

        bool hitStart = x >= (startEdgeX - outerTolerancePx) && x <= (startEdgeX + innerTolerancePx);
        bool hitEnd = x >= (endEdgeX - innerTolerancePx) && x <= (endEdgeX + outerTolerancePx);

        if (hitStart && hitEnd)
        {
            double distStart = Math.Abs(x - startEdgeX);
            double distEnd = Math.Abs(x - endEdgeX);
            return distStart <= distEnd ? TimelineTrimHandleHit.Start : TimelineTrimHandleHit.End;
        }
        if (hitStart)
            return TimelineTrimHandleHit.Start;
        if (hitEnd)
            return TimelineTrimHandleHit.End;
        return TimelineTrimHandleHit.None;
    }

    /// <summary>
    /// 计算可视区内的等比胶片代表帧瓦片列表：
    /// - 缩小时按视频真实宽高比生成 14~24 张清晰瓦片（消灭 2px 条形码效应与全帧解码风暴）；
    /// - 放大到单帧平均宽度 >= 34px 时平滑切换为 1:1 逐帧独立卡片。
    /// </summary>
    public static IReadOnlyList<TimelineVisualTile> ComputeVisualFilmstripTiles(
        DesktopTimelineLayout layout,
        double scrollOffsetX,
        double viewportWidth,
        int frameCount,
        IReadOnlyList<long>? frameStartUs,
        long totalDurationUs,
        double videoAspectRatio = 1.333,
        double filmstripHeight = 52.0,
        double prefetchMarginPx = 160.0)
    {
        if (frameCount <= 0 || layout.TrackWidth <= 1.0)
            return Array.Empty<TimelineVisualTile>();

        double safeScroll = double.IsFinite(scrollOffsetX) && scrollOffsetX > 0 ? scrollOffsetX : 0.0;
        double safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : layout.CanvasWidth;
        double visLeft = Math.Max(layout.TrackLeft, safeScroll - Math.Max(0.0, prefetchMarginPx));
        double visRight = Math.Min(layout.TrackLeft + layout.TrackWidth, safeScroll + safeViewport + Math.Max(0.0, prefetchMarginPx));
        if (visRight <= visLeft)
            return Array.Empty<TimelineVisualTile>();

        // Per-frame card mode when zoomed in sufficiently or in FrameProportional mode
        if (layout.FrameWidth >= 34.0)
        {
            int firstIdx = XToFrameIndexByPts(visLeft, frameCount, frameStartUs, totalDurationUs, layout);
            int lastIdx = XToFrameIndexByPts(visRight, frameCount, frameStartUs, totalDurationUs, layout);
            if (firstIdx < 0 || lastIdx < firstIdx)
                return Array.Empty<TimelineVisualTile>();

            var perFrame = new List<TimelineVisualTile>(lastIdx - firstIdx + 1);
            for (int i = firstIdx; i <= lastIdx; i++)
            {
                double lx = FrameBoundaryToXByPts(i, frameCount, frameStartUs, totalDurationUs, layout);
                double rx = FrameBoundaryToXByPts(i + 1, frameCount, frameStartUs, totalDurationUs, layout);
                if (rx > lx + 0.25)
                    perFrame.Add(new TimelineVisualTile(lx, rx, i));
            }
            return perFrame;
        }

        // Key-Tile overview mode: crisp aspect-proportioned tiles
        double clampedAspect = double.IsFinite(videoAspectRatio) && videoAspectRatio > 0.2
            ? Math.Clamp(videoAspectRatio, 0.68, 1.85)
            : 1.333;
        double idealTileW = Math.Clamp(filmstripHeight * clampedAspect, 36.0, 84.0);
        int tileCount = Math.Clamp((int)Math.Round(layout.TrackWidth / idealTileW), 1, frameCount);
        double actualTileW = layout.TrackWidth / tileCount;

        int firstTile = Math.Clamp((int)Math.Floor((visLeft - layout.TrackLeft) / actualTileW), 0, tileCount - 1);
        int lastTile = Math.Clamp((int)Math.Floor((visRight - layout.TrackLeft - 0.001) / actualTileW), firstTile, tileCount - 1);

        var tiles = new List<TimelineVisualTile>(lastTile - firstTile + 1);
        for (int t = firstTile; t <= lastTile; t++)
        {
            double lx = layout.TrackLeft + t * actualTileW;
            double rx = t == tileCount - 1
                ? (layout.TrackLeft + layout.TrackWidth)
                : (layout.TrackLeft + (t + 1) * actualTileW);
            double midX = (lx + rx) * 0.5;
            int repIdx = XToFrameIndexByPts(midX, frameCount, frameStartUs, totalDurationUs, layout);
            tiles.Add(new TimelineVisualTile(lx, rx, Math.Clamp(repIdx, 0, frameCount - 1)));
        }
        return tiles;
    }

    // ══════════════════════════════════════════════════════════════
    //  连续微秒音频区间归并与切换运算（支持任意重叠区间并集/差集）
    // ══════════════════════════════════════════════════════════════

    public const long MinValidAudioRangeSpanUs = 5_000L;

    /// <summary>
    /// 归一化并升序归并重叠或相邻的连续音频微秒区间。
    /// </summary>
    public static IReadOnlyList<TimelineAudioRange> NormalizeAudioRanges(
        IEnumerable<TimelineAudioRange>? ranges,
        long totalDurationUs = 0L,
        long mergeGapToleranceUs = 2_000L)
    {
        if (ranges == null)
            return Array.Empty<TimelineAudioRange>();

        long maxBound = totalDurationUs > 0 ? totalDurationUs : long.MaxValue;
        var sorted = new List<TimelineAudioRange>();
        foreach (TimelineAudioRange r in ranges)
        {
            if (r.EndUs <= r.StartUs)
                continue;
            long s = Math.Clamp(r.StartUs, 0L, maxBound);
            long e = Math.Clamp(r.EndUs, 0L, maxBound);
            if (e - s >= MinValidAudioRangeSpanUs)
                sorted.Add(new TimelineAudioRange(s, e));
        }

        if (sorted.Count == 0)
            return Array.Empty<TimelineAudioRange>();

        sorted.Sort(static (a, b) =>
        {
            int cmp = a.StartUs.CompareTo(b.StartUs);
            return cmp != 0 ? cmp : a.EndUs.CompareTo(b.EndUs);
        });

        long gap = Math.Max(0L, mergeGapToleranceUs);
        var merged = new List<TimelineAudioRange>(sorted.Count);
        TimelineAudioRange cur = sorted[0];

        for (int i = 1; i < sorted.Count; i++)
        {
            TimelineAudioRange next = sorted[i];
            if (next.StartUs <= cur.EndUs + gap)
            {
                cur = new TimelineAudioRange(cur.StartUs, Math.Max(cur.EndUs, next.EndUs));
            }
            else
            {
                merged.Add(cur);
                cur = next;
            }
        }
        merged.Add(cur);
        return merged;
    }

    /// <summary>
    /// 判断目标音频区间是否已完全被现有消音区间覆盖。
    /// </summary>
    public static bool IsAudioRangeFullyCovered(
        IReadOnlyList<TimelineAudioRange>? existingRanges,
        TimelineAudioRange target,
        long toleranceUs = 2_000L)
    {
        if (target.IsEmpty || existingRanges == null || existingRanges.Count == 0)
            return false;

        IReadOnlyList<TimelineAudioRange> norm = NormalizeAudioRanges(existingRanges);
        foreach (TimelineAudioRange r in norm)
        {
            if (r.StartUs <= target.StartUs + toleranceUs && r.EndUs >= target.EndUs - toleranceUs)
                return true;
        }
        return false;
    }

    /// <summary>
    /// 切换目标连续音频区间的消音/恢复状态：
    /// 若目标区间已被完全消音，则从消音集合中精确挖除（恢复原声）；否则并入消音集合。
    /// </summary>
    public static (bool Muted, IReadOnlyList<TimelineAudioRange> ResultRanges) ToggleAudioMuteRange(
        IReadOnlyList<TimelineAudioRange>? existingRanges,
        TimelineAudioRange target,
        long totalDurationUs)
    {
        long safeTotal = Math.Max(0L, totalDurationUs);
        IReadOnlyList<TimelineAudioRange> current = NormalizeAudioRanges(existingRanges, safeTotal);
        if (target.EndUs <= target.StartUs)
            return (false, current);

        long ts = safeTotal > 0 ? Math.Clamp(target.StartUs, 0L, safeTotal) : Math.Max(0L, target.StartUs);
        long te = safeTotal > 0 ? Math.Clamp(target.EndUs, 0L, safeTotal) : Math.Max(ts, target.EndUs);
        if (te - ts < MinValidAudioRangeSpanUs)
            return (false, current);

        var clampedTarget = new TimelineAudioRange(ts, te);
        if (IsAudioRangeFullyCovered(current, clampedTarget))
        {
            // Subtract clampedTarget from current muted spans (unmute / restore)
            var remaining = new List<TimelineAudioRange>(current.Count + 1);
            foreach (TimelineAudioRange r in current)
            {
                if (!r.Overlaps(clampedTarget))
                {
                    remaining.Add(r);
                    continue;
                }

                if (r.StartUs + MinValidAudioRangeSpanUs <= clampedTarget.StartUs)
                    remaining.Add(new TimelineAudioRange(r.StartUs, clampedTarget.StartUs));
                if (clampedTarget.EndUs + MinValidAudioRangeSpanUs <= r.EndUs)
                    remaining.Add(new TimelineAudioRange(clampedTarget.EndUs, r.EndUs));
            }
            return (false, NormalizeAudioRanges(remaining, safeTotal));
        }

        // Union clampedTarget into muted spans
        var combined = new List<TimelineAudioRange>(current.Count + 1);
        combined.AddRange(current);
        combined.Add(clampedTarget);
        return (true, NormalizeAudioRanges(combined, safeTotal));
    }

    /// <summary>
    /// 判断给定微秒时间戳是否落在任意已消音音频区间内。
    /// </summary>
    public static bool IsTimeInAudioRanges(long timeUs, IReadOnlyList<TimelineAudioRange>? ranges)
    {
        if (ranges == null || ranges.Count == 0)
            return false;
        for (int i = 0; i < ranges.Count; i++)
        {
            TimelineAudioRange r = ranges[i];
            if (!r.IsEmpty && timeUs >= r.StartUs && timeUs <= r.EndUs)
                return true;
        }
        return false;
    }
}
