using System;
using System.Collections.Generic;
using System.Linq;

namespace LivePhotoBox.Models;

/// <summary>
/// 第 1 层纯 C# 时间轴交互拖拽模式。
/// </summary>
public enum TimelineDragMode
{
    None = 0,
    Scrub = 1,
    TrimStart = 2,
    TrimEnd = 3,
    RangeSelect = 4,
    AudioRangeNew = 5,
    AudioRangeStart = 6,
    AudioRangeEnd = 7
}

/// <summary>
/// 拖拽越界自动滚屏速度档位（按越界距离分段定档匀速滚动，非手部位移增量耦合）。
/// </summary>
public enum TimelineAutoScrollTier
{
    None = 0,
    Slow = 1,
    Medium = 2,
    Fast = 3
}

/// <summary>
/// 时间轴封面引脚命中类别。
/// </summary>
public enum TimelineCoverPinKind
{
    None = 0,
    Original = 1,
    Current = 2
}

/// <summary>
/// 与 UI 框架解耦的光标提示。
/// </summary>
public enum TimelineCursorKind
{
    Default = 0,
    Hand = 1,
    SizeWestEast = 2,
    IBeam = 3
}

/// <summary>
/// 与 UI 框架解耦的指针修饰键。
/// </summary>
[Flags]
public enum TimelinePointerModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4
}

/// <summary>
/// 指针交互产生的纯数据动作指令（严格正交解耦：标尺播放头、视频帧选择、音频自由时间选区）。
/// </summary>
public enum TimelinePointerActionKind
{
    None = 0,
    JumpToOriginalCover = 1,
    JumpToCurrentCover = 2,
    ScrubFrame = 3,
    PreviewTrim = 4,
    CommitTrim = 5,
    SelectSingleFrame = 6,
    ToggleFrameSelection = 7,
    SelectFrameRange = 8,
    AlignPlayheadToFrame = 9,
    SelectAudioRange = 10,
    ClearAudioSelection = 11
}

/// <summary>
/// 闭区间帧范围 [FirstFrameIndex, LastFrameIndex]（空范围时 IsEmpty == true）。
/// </summary>
public readonly record struct TimelineFrameRange(int FirstFrameIndex, int LastFrameIndex)
{
    public static TimelineFrameRange Empty => new(-1, -1);
    public bool IsEmpty => FirstFrameIndex < 0 || LastFrameIndex < FirstFrameIndex;
    public int Count => IsEmpty ? 0 : (LastFrameIndex - FirstFrameIndex + 1);
}

/// <summary>
/// 连续删帧区间，用于时间轴高亮、批量恢复与播放实时跳过计算。
/// </summary>
public readonly record struct TimelineDeletedSegment(int StartFrameIndex, int EndFrameIndex)
{
    public int Count => EndFrameIndex >= StartFrameIndex ? (EndFrameIndex - StartFrameIndex + 1) : 0;
}

/// <summary>
/// 帧边界对齐后的裁剪几何结果。
/// </summary>
public readonly record struct TimelineTrimGeometry(
    int StartBoundary,
    int EndBoundary,
    double StartEdgeX,
    double EndEdgeX);

/// <summary>
/// PR 风格左对齐播放头及其当前帧宽度横杠几何描述。
/// HeadX 为播放头竖线 X 坐标；FrameLeftX 为当前帧左边界；SpanRightX 为顶部帧宽指示横杠右端点。
/// </summary>
public readonly record struct TimelinePlayheadSpan(
    double HeadX,
    double FrameLeftX,
    double SpanRightX,
    int ActiveFrameIndex);

/// <summary>
/// 锚定缩放计算结果。
/// </summary>
public readonly record struct TimelineZoomResult(
    double ZoomFactor,
    double ScrollOffsetX,
    DesktopTimelineLayout Layout,
    bool Changed);

/// <summary>
/// 时间轴输入只读事实快照（供第 1 层状态机纯函数式决策，零 UI 依赖）。
/// </summary>
public readonly record struct TimelineInteractionSnapshot(
    int FrameCount,
    IReadOnlyList<long> FrameStartUs,
    long TotalDurationUs,
    int SelectedFrameIndex,
    int CurrentCoverFrameIndex,
    int OriginalCoverFrameIndex,
    bool ShowOriginalCoverMarker,
    long EffectiveTrimStartUs,
    long EffectiveTrimEndUs,
    bool CanEditTrim,
    bool IsPlaying,
    long PlaybackPositionUs,
    int PlayheadFrameIndex = -1,
    long PlayheadPositionUs = -1L,
    TimelineAudioRange SelectedAudioRange = default,
    IReadOnlyList<TimelineAudioRange>? MutedAudioRanges = null);

/// <summary>
/// 第 1 层状态机返回的指针动作指令。
/// </summary>
public readonly record struct TimelinePointerAction(
    TimelinePointerActionKind Kind,
    int FrameIndex,
    long TrimStartUs,
    long TrimEndUs,
    TimelineCursorKind Cursor,
    bool CapturePointer,
    bool ReleasePointer,
    bool StopPlayback,
    bool NeedsRepaint,
    int AnchorFrameIndex = -1,
    long TargetTimeUs = 0L,
    TimelineAudioRange AudioRange = default);

/// <summary>
/// 第 1 层：纯 C# 企业级 NLE 时间轴数学与交互状态机（零 UI 框架依赖）。
/// 核心设计：
///   1. 三层正交职责：标尺轨管 Playhead、视频胶片轨管离散帧选区、音频声波轨管连续微秒选区；
///   2. Premiere Pro 风格帧左边界对齐播放头 + 帧宽横杠几何计算，播放/暂停零跳变；
///   3. 贯通视频+音频双轨的外置 [ ] 裁剪手柄与 7px 关键锚点磁吸（Shift 临时旁路）；
///   4. 越界三档定速自动滚屏（Slow / Medium / Fast）与放大播放整页自动跟进计算。
/// </summary>
public sealed class TimelineInteractionStateMachine
{
    public const double DefaultHorizontalPadding = 24.0;
    public const double DefaultProportionalBaseFrameWidth = 52.0;
    public const double DefaultRulerHeight = 22.0;
    public const double DefaultFilmstripTop = 24.0;
    public const double DefaultFilmstripHeight = 52.0;
    public const double DefaultFilmstripBottom = DefaultFilmstripTop + DefaultFilmstripHeight;
    public const double DefaultWaveformTop = 78.0;
    public const double DefaultWaveformHeight = 38.0;
    public const double DefaultWaveformBottom = DefaultWaveformTop + DefaultWaveformHeight;
    public const double DefaultTrimOuterTolerancePx = 11.0;
    public const double DefaultTrimInnerTolerancePx = 2.5;
    public const double DefaultCoverPinHitTolerancePx = 10.0;
    public const double DefaultCoverPinHitMinY = 10.0;
    public const double DefaultCoverPinHitMaxY = DefaultFilmstripTop + 7.0;
    public const double DefaultRangeDragThresholdPx = 5.0;
    public const double DefaultAudioDragThresholdPx = 4.0;
    public const double DefaultAudioEdgeHitTolerancePx = 7.0;
    public const double DefaultSnapTolerancePx = 7.0;

    public const double AutoScrollSlowSpeedPxPerSec = 180.0;
    public const double AutoScrollMediumSpeedPxPerSec = 480.0;
    public const double AutoScrollFastSpeedPxPerSec = 1080.0;

    private double _zoomFactor = DesktopTimelineMath.MinZoomFactor;
    private TimelineDisplayMode _displayMode = TimelineDisplayMode.FitToWidth;

    private TimelineDragMode _dragMode;
    private int _trimDragStartBoundary;
    private int _trimDragEndBoundary;
    private long _trimDragStartUs;
    private long _trimDragEndUs;

    private double _rangePressStartX;
    private int _selectionAnchorIndex = -1;
    private bool _rangeDragActivated;

    private double _audioPressStartX;
    private long _audioAnchorUs;
    private bool _audioDragActivated;
    private TimelineAudioRange _liveAudioRange;

    private double? _hoverCanvasX;
    private double? _hoverCanvasY;
    private double? _activeSnapGuideX;
    private TimelineTrimHandleHit _hoveredTrimHandle;
    private TimelineCoverPinKind _hoveredCoverPin;
    private int _hoveredFrameIndex = -1;

    public double ZoomFactor => _zoomFactor;
    public TimelineDisplayMode DisplayMode => _displayMode;
    public TimelineDragMode DragMode => _dragMode;
    public double? HoverCanvasX => _hoverCanvasX;
    public double? HoverCanvasY => _hoverCanvasY;
    public double? ActiveSnapGuideX => _activeSnapGuideX;
    public TimelineTrimHandleHit HoveredTrimHandle => _hoveredTrimHandle;
    public TimelineCoverPinKind HoveredCoverPin => _hoveredCoverPin;
    public int HoveredFrameIndex => _hoveredFrameIndex;
    public int SelectionAnchorIndex => _selectionAnchorIndex;
    public int TrimDragStartBoundary => _trimDragStartBoundary;
    public int TrimDragEndBoundary => _trimDragEndBoundary;
    public long TrimDragStartUs => _trimDragStartUs;
    public long TrimDragEndUs => _trimDragEndUs;
    public TimelineAudioRange LiveAudioRange => _liveAudioRange;
    public bool IsDragging => _dragMode != TimelineDragMode.None;

    public void ResetForNewDocument()
    {
        _zoomFactor = DesktopTimelineMath.MinZoomFactor;
        _dragMode = TimelineDragMode.None;
        _trimDragStartBoundary = 0;
        _trimDragEndBoundary = 0;
        _trimDragStartUs = 0;
        _trimDragEndUs = 0;
        _rangePressStartX = 0;
        _selectionAnchorIndex = -1;
        _rangeDragActivated = false;
        _audioPressStartX = 0;
        _audioAnchorUs = 0;
        _audioDragActivated = false;
        _liveAudioRange = TimelineAudioRange.Empty;
        _activeSnapGuideX = null;
        ClearHoverState();
    }

    public void SetSelectionAnchor(int frameIndex)
    {
        _selectionAnchorIndex = frameIndex;
    }

    public double GetMaxZoomFactor(double viewportWidth, int frameCount) =>
        DesktopTimelineMath.ComputeDynamicMaxZoom(viewportWidth, frameCount);

    public DesktopTimelineLayout ComputeLayout(
        double viewportWidth,
        int frameCount,
        double horizontalPadding = DefaultHorizontalPadding,
        double proportionalBaseFrameWidth = DefaultProportionalBaseFrameWidth)
    {
        double maxZoom = GetMaxZoomFactor(viewportWidth, frameCount);
        return DesktopTimelineMath.ComputeLayoutWithMaxZoom(
            viewportWidth,
            _zoomFactor,
            frameCount,
            _displayMode,
            maxZoom,
            proportionalBaseFrameWidth,
            horizontalPadding);
    }

    public TimelineDisplayMode ToggleDisplayMode()
    {
        _displayMode = _displayMode == TimelineDisplayMode.FitToWidth
            ? TimelineDisplayMode.FrameProportional
            : TimelineDisplayMode.FitToWidth;
        return _displayMode;
    }

    public void SetDisplayMode(TimelineDisplayMode mode)
    {
        _displayMode = mode;
    }

    public TimelineZoomResult ApplyZoomAnchored(
        double delta,
        double anchorViewportX,
        double oldScrollOffset,
        double viewportWidth,
        int frameCount,
        double horizontalPadding = DefaultHorizontalPadding,
        double proportionalBaseFrameWidth = DefaultProportionalBaseFrameWidth)
    {
        double maxZoom = GetMaxZoomFactor(viewportWidth, frameCount);
        double nextZoom = DesktopTimelineMath.ClampZoom(_zoomFactor + delta, maxZoom);
        DesktopTimelineLayout oldLayout = ComputeLayout(viewportWidth, frameCount, horizontalPadding, proportionalBaseFrameWidth);
        if (Math.Abs(nextZoom - _zoomFactor) < 0.0001)
        {
            return new TimelineZoomResult(_zoomFactor, Math.Max(0.0, oldScrollOffset), oldLayout, Changed: false);
        }

        _zoomFactor = nextZoom;
        DesktopTimelineLayout newLayout = ComputeLayout(viewportWidth, frameCount, horizontalPadding, proportionalBaseFrameWidth);
        double newScroll = DesktopTimelineMath.ComputeAnchoredScrollOffset(
            oldScrollOffset,
            anchorViewportX,
            oldLayout.CanvasWidth,
            newLayout.CanvasWidth,
            viewportWidth);

        return new TimelineZoomResult(_zoomFactor, newScroll, newLayout, Changed: true);
    }

    public TimelineZoomResult ResetZoomAnchored(
        double anchorViewportX,
        double oldScrollOffset,
        double viewportWidth,
        int frameCount,
        double horizontalPadding = DefaultHorizontalPadding,
        double proportionalBaseFrameWidth = DefaultProportionalBaseFrameWidth)
    {
        return ApplyZoomAnchored(
            DesktopTimelineMath.MinZoomFactor - _zoomFactor,
            anchorViewportX,
            oldScrollOffset,
            viewportWidth,
            frameCount,
            horizontalPadding,
            proportionalBaseFrameWidth);
    }

    public static TimelineFrameRange ComputeVisibleFrameRange(
        DesktopTimelineLayout layout,
        double scrollOffsetX,
        double viewportWidth,
        int frameCount,
        int prefetchMarginFrames = 0,
        IReadOnlyList<long>? frameStartUs = null,
        long totalDurationUs = 0L)
    {
        if (frameCount <= 0 || layout.FrameWidth <= 0)
            return TimelineFrameRange.Empty;

        double safeScroll = double.IsFinite(scrollOffsetX) && scrollOffsetX > 0 ? scrollOffsetX : 0.0;
        double safeViewport = double.IsFinite(viewportWidth) && viewportWidth > 0 ? viewportWidth : layout.CanvasWidth;

        int first = DesktopTimelineMath.XToFrameIndexByPts(safeScroll, frameCount, frameStartUs, totalDurationUs, layout);
        int last = DesktopTimelineMath.XToFrameIndexByPts(safeScroll + safeViewport, frameCount, frameStartUs, totalDurationUs, layout);
        if (first < 0 || last < 0)
            return TimelineFrameRange.Empty;

        int margin = Math.Max(0, prefetchMarginFrames);
        int clampedFirst = Math.Clamp(first - margin, 0, frameCount - 1);
        int clampedLast = Math.Clamp(last + margin, clampedFirst, frameCount - 1);
        return new TimelineFrameRange(clampedFirst, clampedLast);
    }

    public static TimelineFrameRange ComputeSlidingPreviewWindow(int anchorFrameIndex, int frameCount, int radius = 6)
    {
        if (frameCount <= 0)
            return TimelineFrameRange.Empty;

        int safeAnchor = Math.Clamp(anchorFrameIndex, 0, frameCount - 1);
        int safeRadius = Math.Max(0, radius);
        int first = Math.Clamp(safeAnchor - safeRadius, 0, frameCount - 1);
        int last = Math.Clamp(safeAnchor + safeRadius, first, frameCount - 1);
        return new TimelineFrameRange(first, last);
    }

    public static IReadOnlyList<TimelineDeletedSegment> ComputeDeletedSegments(
        int frameCount,
        IReadOnlySet<int>? deletedFrameIndices)
    {
        if (frameCount <= 0 || deletedFrameIndices == null || deletedFrameIndices.Count == 0)
            return Array.Empty<TimelineDeletedSegment>();

        var valid = new List<int>(deletedFrameIndices.Count);
        foreach (int idx in deletedFrameIndices)
        {
            if (idx >= 0 && idx < frameCount)
                valid.Add(idx);
        }

        if (valid.Count == 0)
            return Array.Empty<TimelineDeletedSegment>();

        valid.Sort();
        var segments = new List<TimelineDeletedSegment>();
        int segStart = valid[0];
        int segEnd = valid[0];

        for (int i = 1; i < valid.Count; i++)
        {
            int cur = valid[i];
            if (cur == segEnd)
                continue;
            if (cur == segEnd + 1)
            {
                segEnd = cur;
            }
            else
            {
                segments.Add(new TimelineDeletedSegment(segStart, segEnd));
                segStart = cur;
                segEnd = cur;
            }
        }
        segments.Add(new TimelineDeletedSegment(segStart, segEnd));
        return segments;
    }

    public static bool CanToggleDeleteFrame(int frameIndex, int frameCount, IReadOnlySet<int>? deletedFrameIndices)
    {
        if (frameCount <= 0 || frameIndex < 0 || frameIndex >= frameCount)
            return false;

        int deletedCount = 0;
        bool alreadyDeleted = false;
        if (deletedFrameIndices != null)
        {
            foreach (int idx in deletedFrameIndices)
            {
                if (idx >= 0 && idx < frameCount)
                {
                    deletedCount++;
                    if (idx == frameIndex)
                        alreadyDeleted = true;
                }
            }
        }

        return alreadyDeleted || (frameCount - deletedCount) > 1;
    }

    public static (bool ShouldDelete, IReadOnlyList<int> TargetIndices) ResolveBatchDeleteOrRestore(
        IReadOnlyCollection<int> targetIndices,
        int frameCount,
        IReadOnlySet<int>? currentlyDeleted)
    {
        if (frameCount <= 0 || targetIndices == null || targetIndices.Count == 0)
            return (true, Array.Empty<int>());

        var uniqueValid = targetIndices
            .Where(i => i >= 0 && i < frameCount)
            .Distinct()
            .OrderBy(i => i)
            .ToList();
        if (uniqueValid.Count == 0)
            return (true, Array.Empty<int>());

        int existingDeletedCount = 0;
        if (currentlyDeleted != null)
        {
            foreach (int d in currentlyDeleted)
            {
                if (d >= 0 && d < frameCount)
                    existingDeletedCount++;
            }
        }

        var undeletedInSelection = uniqueValid
            .Where(i => currentlyDeleted == null || !currentlyDeleted.Contains(i))
            .ToList();

        if (undeletedInSelection.Count == 0)
            return (false, uniqueValid);

        int maxAllowedNewDeletes = Math.Max(0, (frameCount - existingDeletedCount) - 1);
        if (maxAllowedNewDeletes <= 0)
            return (true, Array.Empty<int>());

        if (undeletedInSelection.Count > maxAllowedNewDeletes)
            undeletedInSelection = undeletedInSelection.Take(maxAllowedNewDeletes).ToList();

        return (true, undeletedInSelection);
    }

    public static bool TryResolveDeletedPlaybackSkipUs(
        long currentPlaybackUs,
        IReadOnlyList<long> frameStartUs,
        long totalDurationUs,
        long effectiveEndUs,
        IReadOnlySet<int>? deletedFrameIndices,
        out long skipTargetUs)
    {
        skipTargetUs = currentPlaybackUs;
        int count = frameStartUs?.Count ?? 0;
        if (count <= 1 || totalDurationUs <= 0 || deletedFrameIndices == null || deletedFrameIndices.Count == 0)
            return false;

        int curIdx = DesktopTimelineMath.TimeUsToContainingFrameIndex(Math.Max(0L, currentPlaybackUs), frameStartUs!);
        if (curIdx < 0 || !deletedFrameIndices.Contains(curIdx))
            return false;

        int nextValid = curIdx + 1;
        while (nextValid < count && deletedFrameIndices.Contains(nextValid))
            nextValid++;

        long boundEnd = effectiveEndUs > 0 ? Math.Min(totalDurationUs, effectiveEndUs) : totalDurationUs;
        long target = nextValid < count ? frameStartUs![nextValid] : boundEnd;
        if (target <= currentPlaybackUs + 2_000L)
            return false;

        skipTargetUs = Math.Min(target, boundEnd);
        return true;
    }

    public static double ComputeMinimalRevealScrollOffset(
        double currentScrollOffset,
        double viewportWidth,
        double targetLeftX,
        double targetRightX,
        double canvasWidth,
        double edgePaddingPx = 24.0)
    {
        double maxScroll = Math.Max(0.0, canvasWidth - viewportWidth);
        if (maxScroll <= 1.0 || viewportWidth <= 2.0)
            return 0.0;

        double safeCur = Math.Clamp(currentScrollOffset, 0.0, maxScroll);
        double pad = Math.Clamp(edgePaddingPx, 4.0, viewportWidth * 0.25);

        if (targetLeftX >= safeCur + 2.0 && targetRightX <= safeCur + viewportWidth - 2.0)
            return safeCur;

        if (targetLeftX < safeCur + 2.0)
            return Math.Clamp(targetLeftX - pad, 0.0, maxScroll);

        return Math.Clamp(targetRightX + pad - viewportWidth, 0.0, maxScroll);
    }

    /// <summary>
    /// 放大态播放整页自动跟进（Page Auto-Scroll）：
    /// 当播放头向右越过视口末端或回环跳回视口左侧时，按整页平滑推进滚动偏移。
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
        if (maxScroll <= 1.0 || viewportWidth <= 4.0 || !double.IsFinite(playheadCanvasX))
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

    // ══════════════════════════════════════════════════════════════
    //  Premiere Pro 风格：帧左边界对齐播放头 + 当前帧横杠指示翼
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 计算时间线播放头（Playhead）当前 X 坐标：
    /// 暂停/选帧态严格左对齐于当前帧起始边界（FrameBoundaryToXByPts），第 0 帧即 0.00s，播放启停 0px 跳变。
    /// </summary>
    public static double GetPlayheadCanvasX(in TimelineInteractionSnapshot snapshot, DesktopTimelineLayout layout)
    {
        if (snapshot.FrameCount <= 0)
            return layout.TrackLeft;

        if (snapshot.IsPlaying && snapshot.TotalDurationUs > 0)
            return DesktopTimelineMath.TimeUsToX(Math.Max(0L, snapshot.PlaybackPositionUs), snapshot.TotalDurationUs, layout);

        int phIdx = snapshot.PlayheadFrameIndex;
        if (phIdx >= 0 && phIdx < snapshot.FrameCount)
        {
            return DesktopTimelineMath.FrameBoundaryToXByPts(
                phIdx,
                snapshot.FrameCount,
                snapshot.FrameStartUs,
                snapshot.TotalDurationUs,
                layout);
        }

        if (snapshot.PlayheadPositionUs >= 0 && snapshot.TotalDurationUs > 0)
            return DesktopTimelineMath.TimeUsToX(snapshot.PlayheadPositionUs, snapshot.TotalDurationUs, layout);

        return layout.TrackLeft;
    }

    /// <summary>
    /// 计算播放头竖线与向右延伸的当前帧宽度横杠（Frame Width Span Bar）：
    /// 缩小时保留最小可见短翼（默认 6.5px），放大逐帧时精确覆盖 [LeftX, RightX] 当前帧宽度。
    /// </summary>
    public static TimelinePlayheadSpan GetPlayheadFrameSpan(
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout,
        double minTailWidthPx = 6.5)
    {
        if (snapshot.FrameCount <= 0)
            return new TimelinePlayheadSpan(layout.TrackLeft, layout.TrackLeft, layout.TrackLeft, -1);

        double headX = GetPlayheadCanvasX(in snapshot, layout);
        int activeIdx;
        if (snapshot.IsPlaying && snapshot.FrameStartUs != null && snapshot.FrameStartUs.Count == snapshot.FrameCount)
        {
            activeIdx = DesktopTimelineMath.TimeUsToContainingFrameIndex(
                Math.Max(0L, snapshot.PlaybackPositionUs), snapshot.FrameStartUs);
        }
        else
        {
            activeIdx = snapshot.PlayheadFrameIndex >= 0
                ? Math.Clamp(snapshot.PlayheadFrameIndex, 0, snapshot.FrameCount - 1)
                : 0;
        }

        if (activeIdx < 0 || activeIdx >= snapshot.FrameCount)
            return new TimelinePlayheadSpan(headX, headX, headX, -1);

        double frameLeft = DesktopTimelineMath.FrameBoundaryToXByPts(
            activeIdx, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
        double frameRight = DesktopTimelineMath.FrameBoundaryToXByPts(
            activeIdx + 1, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);

        double barOrigin = snapshot.IsPlaying ? headX : frameLeft;
        double trackRight = layout.TrackLeft + layout.TrackWidth;
        double desiredRight = Math.Max(barOrigin + Math.Max(0.0, minTailWidthPx), frameRight);
        double spanRight = Math.Clamp(desiredRight, barOrigin, trackRight);

        return new TimelinePlayheadSpan(headX, frameLeft, spanRight, activeIdx);
    }

    public static TimelineTrimGeometry ResolveFrameSnappedTrimGeometry(
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout)
    {
        int count = snapshot.FrameCount;
        long totalUs = snapshot.TotalDurationUs;
        if (count <= 0 || totalUs <= 0 || snapshot.FrameStartUs.Count == 0)
            return new TimelineTrimGeometry(0, 0, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);

        int startB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(snapshot.EffectiveTrimStartUs, snapshot.FrameStartUs, totalUs);
        int endB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(snapshot.EffectiveTrimEndUs, snapshot.FrameStartUs, totalUs);
        var (clampedStart, clampedEnd) = DesktopTimelineMath.ClampTrimBoundaries(startB, endB, count, editingStart: true, minSpanFrames: 1);

        double startX = DesktopTimelineMath.FrameBoundaryToXByPts(clampedStart, count, snapshot.FrameStartUs, totalUs, layout);
        double endX = DesktopTimelineMath.FrameBoundaryToXByPts(clampedEnd, count, snapshot.FrameStartUs, totalUs, layout);
        return new TimelineTrimGeometry(clampedStart, clampedEnd, startX, endX);
    }

    public static TimelineCoverPinKind HitTestCoverPin(
        double x,
        double y,
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout,
        double minY = DefaultCoverPinHitMinY,
        double maxY = DefaultCoverPinHitMaxY,
        double tolerancePx = DefaultCoverPinHitTolerancePx)
    {
        if (y < minY || y > maxY || snapshot.FrameCount <= 0 || !double.IsFinite(x))
            return TimelineCoverPinKind.None;

        double distCurr = double.MaxValue;
        if (snapshot.CurrentCoverFrameIndex >= 0 && snapshot.CurrentCoverFrameIndex < snapshot.FrameCount)
        {
            double cx = DesktopTimelineMath.FrameCenterXByPts(
                snapshot.CurrentCoverFrameIndex, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
            distCurr = Math.Abs(x - cx);
        }

        double distOrig = double.MaxValue;
        if (snapshot.ShowOriginalCoverMarker &&
            snapshot.OriginalCoverFrameIndex >= 0 &&
            snapshot.OriginalCoverFrameIndex < snapshot.FrameCount)
        {
            double ox = DesktopTimelineMath.FrameCenterXByPts(
                snapshot.OriginalCoverFrameIndex, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
            distOrig = Math.Abs(x - ox);
        }

        bool hitCurr = distCurr <= tolerancePx;
        bool hitOrig = distOrig <= tolerancePx;
        if (hitCurr && hitOrig)
            return distCurr <= distOrig ? TimelineCoverPinKind.Current : TimelineCoverPinKind.Original;
        if (hitCurr)
            return TimelineCoverPinKind.Current;
        if (hitOrig)
            return TimelineCoverPinKind.Original;
        return TimelineCoverPinKind.None;
    }

    // ══════════════════════════════════════════════════════════════
    //  磁吸吸附（Magnetic Snapping）
    // ══════════════════════════════════════════════════════════════

    private static double SnapCanvasXForDrag(
        double rawX,
        TimelineDragMode dragMode,
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout,
        TimelinePointerModifiers modifiers,
        out double? snappedGuideX,
        double tolerancePx = DefaultSnapTolerancePx)
    {
        snappedGuideX = null;
        if (!double.IsFinite(rawX) || tolerancePx <= 0 || modifiers.HasFlag(TimelinePointerModifiers.Shift))
            return rawX;

        double bestDist = tolerancePx + 0.001;
        double bestX = rawX;

        void Consider(double candidateX)
        {
            if (!double.IsFinite(candidateX))
                return;
            double d = Math.Abs(rawX - candidateX);
            if (d <= tolerancePx && d < bestDist)
            {
                bestDist = d;
                bestX = candidateX;
            }
        }

        // 1. Playhead landmark (for Trim handles & Audio range edges)
        if (dragMode is TimelineDragMode.TrimStart or TimelineDragMode.TrimEnd or
            TimelineDragMode.AudioRangeNew or TimelineDragMode.AudioRangeStart or TimelineDragMode.AudioRangeEnd)
        {
            Consider(GetPlayheadCanvasX(in snapshot, layout));
        }

        // 2. Trim In / Out boundaries (for Playhead Scrub & Audio range edges)
        if (snapshot.CanEditTrim && snapshot.TotalDurationUs > 0)
        {
            TimelineTrimGeometry trim = ResolveFrameSnappedTrimGeometry(in snapshot, layout);
            if (dragMode != TimelineDragMode.TrimStart)
                Consider(trim.StartEdgeX);
            if (dragMode != TimelineDragMode.TrimEnd)
                Consider(trim.EndEdgeX);
        }

        // 3. Cover & Original Cover frame left boundaries
        if (snapshot.CurrentCoverFrameIndex >= 0 && snapshot.CurrentCoverFrameIndex < snapshot.FrameCount)
        {
            Consider(DesktopTimelineMath.FrameBoundaryToXByPts(
                snapshot.CurrentCoverFrameIndex, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout));
        }
        if (snapshot.ShowOriginalCoverMarker &&
            snapshot.OriginalCoverFrameIndex >= 0 &&
            snapshot.OriginalCoverFrameIndex < snapshot.FrameCount)
        {
            Consider(DesktopTimelineMath.FrameBoundaryToXByPts(
                snapshot.OriginalCoverFrameIndex, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout));
        }

        // 4. Muted audio range boundaries (when selecting audio or scrubbing)
        if (snapshot.MutedAudioRanges != null && snapshot.TotalDurationUs > 0 &&
            dragMode is TimelineDragMode.AudioRangeNew or TimelineDragMode.AudioRangeStart or TimelineDragMode.AudioRangeEnd or TimelineDragMode.Scrub)
        {
            for (int i = 0; i < snapshot.MutedAudioRanges.Count; i++)
            {
                TimelineAudioRange mr = snapshot.MutedAudioRanges[i];
                if (!mr.IsEmpty)
                {
                    Consider(DesktopTimelineMath.TimeUsToX(mr.StartUs, snapshot.TotalDurationUs, layout));
                    Consider(DesktopTimelineMath.TimeUsToX(mr.EndUs, snapshot.TotalDurationUs, layout));
                }
            }
        }

        if (bestDist <= tolerancePx)
            snappedGuideX = bestX;

        return bestX;
    }

    // ══════════════════════════════════════════════════════════════
    //  指针按下 / 移动 / 释放 决策
    // ══════════════════════════════════════════════════════════════

    public TimelinePointerAction OnPointerPressed(
        double x,
        double y,
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout,
        TimelinePointerModifiers modifiers = TimelinePointerModifiers.None,
        int clickCount = 1)
    {
        if (snapshot.FrameCount <= 0)
            return NoOpAction(TimelineCursorKind.Default);

        _activeSnapGuideX = null;
        TimelinePlayheadSpan phSpan = GetPlayheadFrameSpan(in snapshot, layout);
        double playheadX = phSpan.HeadX;
        int hitIdx = DesktopTimelineMath.XToFrameIndexByPts(x, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
        long frameAlignedUs = DesktopTimelineMath.FrameBoundaryToTimeUs(Math.Max(0, hitIdx), snapshot.FrameStartUs, snapshot.TotalDurationUs);
        long hitTimeUs = DesktopTimelineMath.XToTimeUs(x, snapshot.TotalDurationUs, layout);

        // 1. Playhead cap + horizontal frame wing on top ruler grabs Playhead directly
        double capGrabRight = Math.Max(playheadX + 9.0, Math.Min(phSpan.SpanRightX + 2.0, playheadX + 22.0));
        if (y >= 0.0 && y <= 15.0 && x >= playheadX - 9.0 && x <= capGrabRight)
        {
            _dragMode = TimelineDragMode.Scrub;
            _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
            _hoverCanvasY = y;
            _hoveredFrameIndex = hitIdx;
            int grabIdx = phSpan.ActiveFrameIndex >= 0 ? phSpan.ActiveFrameIndex : hitIdx;
            long grabUs = DesktopTimelineMath.FrameBoundaryToTimeUs(Math.Max(0, grabIdx), snapshot.FrameStartUs, snapshot.TotalDurationUs);
            return new TimelinePointerAction(
                TimelinePointerActionKind.ScrubFrame,
                grabIdx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Hand,
                CapturePointer: true,
                ReleasePointer: false,
                StopPlayback: true,
                NeedsRepaint: true,
                TargetTimeUs: grabUs);
        }

        // 2. Cover pins take priority in ruler-filmstrip boundary band
        TimelineCoverPinKind pinHit = HitTestCoverPin(x, y, in snapshot, layout);
        if (pinHit == TimelineCoverPinKind.Original)
        {
            return new TimelinePointerAction(
                TimelinePointerActionKind.JumpToOriginalCover,
                snapshot.OriginalCoverFrameIndex,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Hand,
                CapturePointer: false,
                ReleasePointer: false,
                StopPlayback: true,
                NeedsRepaint: true);
        }
        if (pinHit == TimelineCoverPinKind.Current)
        {
            return new TimelinePointerAction(
                TimelinePointerActionKind.JumpToCurrentCover,
                snapshot.CurrentCoverFrameIndex,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Hand,
                CapturePointer: false,
                ReleasePointer: false,
                StopPlayback: true,
                NeedsRepaint: true);
        }

        // 3. Outboard Trim In/Out bracket handles spanning BOTH Video Filmstrip AND Audio Waveform!
        if (snapshot.CanEditTrim &&
            snapshot.TotalDurationUs > 0 &&
            y >= DefaultFilmstripTop - 4.0 &&
            y <= DefaultWaveformBottom + 4.0)
        {
            TimelineTrimGeometry trim = ResolveFrameSnappedTrimGeometry(in snapshot, layout);
            TimelineTrimHandleHit hit = DesktopTimelineMath.HitTestOutboardTrimHandle(
                x, trim.StartEdgeX, trim.EndEdgeX, DefaultTrimOuterTolerancePx, DefaultTrimInnerTolerancePx);
            if (hit != TimelineTrimHandleHit.None)
            {
                _dragMode = hit == TimelineTrimHandleHit.Start ? TimelineDragMode.TrimStart : TimelineDragMode.TrimEnd;
                _trimDragStartBoundary = trim.StartBoundary;
                _trimDragEndBoundary = trim.EndBoundary;
                _trimDragStartUs = snapshot.EffectiveTrimStartUs;
                _trimDragEndUs = snapshot.EffectiveTrimEndUs;
                _hoveredTrimHandle = hit;

                int previewFrameIdx = _dragMode == TimelineDragMode.TrimStart
                    ? Math.Clamp(trim.StartBoundary, 0, snapshot.FrameCount - 1)
                    : Math.Clamp(trim.EndBoundary - 1, 0, snapshot.FrameCount - 1);

                return new TimelinePointerAction(
                    TimelinePointerActionKind.PreviewTrim,
                    previewFrameIdx,
                    _trimDragStartUs,
                    _trimDragEndUs,
                    TimelineCursorKind.SizeWestEast,
                    CapturePointer: true,
                    ReleasePointer: false,
                    StopPlayback: true,
                    NeedsRepaint: true);
            }
        }

        // 4. Top Ruler lane (Y < FilmstripTop) or Alt+Click anywhere -> Scrub Playhead!
        if (y < DefaultFilmstripTop || modifiers.HasFlag(TimelinePointerModifiers.Alt))
        {
            _dragMode = TimelineDragMode.Scrub;
            _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
            _hoverCanvasY = y;
            _hoveredFrameIndex = hitIdx;

            return new TimelinePointerAction(
                TimelinePointerActionKind.ScrubFrame,
                hitIdx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Default,
                CapturePointer: true,
                ReleasePointer: false,
                StopPlayback: true,
                NeedsRepaint: true,
                TargetTimeUs: frameAlignedUs);
        }

        // 5. Audio Waveform Lane (Y >= WaveformTop - 1): Free-Form Continuous Microsecond Audio Selection!
        if (y >= DefaultWaveformTop - 1.0)
        {
            _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
            _hoverCanvasY = y;
            _hoveredFrameIndex = hitIdx;

            // Double-click on waveform explicitly aligns Playhead to that frame/time
            if (clickCount >= 2)
            {
                return new TimelinePointerAction(
                    TimelinePointerActionKind.AlignPlayheadToFrame,
                    hitIdx,
                    snapshot.EffectiveTrimStartUs,
                    snapshot.EffectiveTrimEndUs,
                    TimelineCursorKind.Default,
                    CapturePointer: false,
                    ReleasePointer: false,
                    StopPlayback: true,
                    NeedsRepaint: true,
                    AnchorFrameIndex: hitIdx,
                    TargetTimeUs: frameAlignedUs);
            }

            // Resize existing audio selection edges if within tolerance
            if (!snapshot.SelectedAudioRange.IsEmpty && snapshot.TotalDurationUs > 0)
            {
                TimelineTrimHandleHit audioEdgeHit = HitTestAudioSelectionEdge(
                    x, snapshot.SelectedAudioRange, snapshot.TotalDurationUs, layout);
                if (audioEdgeHit != TimelineTrimHandleHit.None)
                {
                    _dragMode = audioEdgeHit == TimelineTrimHandleHit.Start
                        ? TimelineDragMode.AudioRangeStart
                        : TimelineDragMode.AudioRangeEnd;
                    _audioAnchorUs = audioEdgeHit == TimelineTrimHandleHit.Start
                        ? snapshot.SelectedAudioRange.EndUs
                        : snapshot.SelectedAudioRange.StartUs;
                    _audioDragActivated = true;
                    _liveAudioRange = snapshot.SelectedAudioRange;

                    return new TimelinePointerAction(
                        TimelinePointerActionKind.SelectAudioRange,
                        hitIdx,
                        snapshot.EffectiveTrimStartUs,
                        snapshot.EffectiveTrimEndUs,
                        TimelineCursorKind.SizeWestEast,
                        CapturePointer: true,
                        ReleasePointer: false,
                        StopPlayback: false,
                        NeedsRepaint: true,
                        AudioRange: _liveAudioRange);
                }

                // Shift+Click extends existing audio selection
                if (modifiers.HasFlag(TimelinePointerModifiers.Shift))
                {
                    long curStart = snapshot.SelectedAudioRange.StartUs;
                    long curEnd = snapshot.SelectedAudioRange.EndUs;
                    long anchor = Math.Abs(hitTimeUs - curStart) >= Math.Abs(hitTimeUs - curEnd) ? curStart : curEnd;
                    _dragMode = hitTimeUs < anchor ? TimelineDragMode.AudioRangeStart : TimelineDragMode.AudioRangeEnd;
                    _audioAnchorUs = anchor;
                    _audioDragActivated = true;
                    _liveAudioRange = BuildClampedAudioRange(anchor, hitTimeUs, snapshot.TotalDurationUs);

                    return new TimelinePointerAction(
                        TimelinePointerActionKind.SelectAudioRange,
                        hitIdx,
                        snapshot.EffectiveTrimStartUs,
                        snapshot.EffectiveTrimEndUs,
                        TimelineCursorKind.IBeam,
                        CapturePointer: true,
                        ReleasePointer: false,
                        StopPlayback: false,
                        NeedsRepaint: true,
                        AudioRange: _liveAudioRange);
                }
            }

            // Start sweeping a new free-form audio range (Playhead stays untouched!)
            _dragMode = TimelineDragMode.AudioRangeNew;
            _audioPressStartX = x;
            _audioAnchorUs = hitTimeUs;
            _audioDragActivated = false;
            _liveAudioRange = TimelineAudioRange.Empty;

            return new TimelinePointerAction(
                TimelinePointerActionKind.None,
                hitIdx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.IBeam,
                CapturePointer: true,
                ReleasePointer: false,
                StopPlayback: false,
                NeedsRepaint: true);
        }

        // 6. Video Filmstrip Lane (Y in [FilmstripTop, WaveformTop)): Discrete Frame Selection!
        _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
        _hoverCanvasY = y;
        _hoveredFrameIndex = hitIdx;

        if (clickCount >= 2)
        {
            _selectionAnchorIndex = hitIdx;
            return new TimelinePointerAction(
                TimelinePointerActionKind.AlignPlayheadToFrame,
                hitIdx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Default,
                CapturePointer: false,
                ReleasePointer: false,
                StopPlayback: true,
                NeedsRepaint: true,
                AnchorFrameIndex: hitIdx,
                TargetTimeUs: frameAlignedUs);
        }

        if (modifiers.HasFlag(TimelinePointerModifiers.Control))
        {
            if (_selectionAnchorIndex < 0)
                _selectionAnchorIndex = hitIdx;
            return new TimelinePointerAction(
                TimelinePointerActionKind.ToggleFrameSelection,
                hitIdx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Default,
                CapturePointer: false,
                ReleasePointer: false,
                StopPlayback: false,
                NeedsRepaint: true,
                AnchorFrameIndex: _selectionAnchorIndex);
        }

        if (modifiers.HasFlag(TimelinePointerModifiers.Shift))
        {
            int anchor = _selectionAnchorIndex >= 0
                ? _selectionAnchorIndex
                : (snapshot.SelectedFrameIndex >= 0 ? snapshot.SelectedFrameIndex : hitIdx);
            _selectionAnchorIndex = anchor;
            _dragMode = TimelineDragMode.RangeSelect;
            _rangePressStartX = x;
            _rangeDragActivated = true;

            return new TimelinePointerAction(
                TimelinePointerActionKind.SelectFrameRange,
                hitIdx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Default,
                CapturePointer: true,
                ReleasePointer: false,
                StopPlayback: false,
                NeedsRepaint: true,
                AnchorFrameIndex: anchor);
        }

        _selectionAnchorIndex = hitIdx;
        _dragMode = TimelineDragMode.RangeSelect;
        _rangePressStartX = x;
        _rangeDragActivated = false;

        return new TimelinePointerAction(
            TimelinePointerActionKind.SelectSingleFrame,
            hitIdx,
            snapshot.EffectiveTrimStartUs,
            snapshot.EffectiveTrimEndUs,
            TimelineCursorKind.Default,
            CapturePointer: true,
            ReleasePointer: false,
            StopPlayback: false,
            NeedsRepaint: true,
            AnchorFrameIndex: hitIdx);
    }

    public TimelinePointerAction OnPointerMoved(
        double x,
        double y,
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout,
        TimelinePointerModifiers modifiers = TimelinePointerModifiers.None)
    {
        if (snapshot.FrameCount <= 0)
        {
            ClearHoverState();
            return NoOpAction(TimelineCursorKind.Default);
        }

        _hoverCanvasY = y;

        if (_dragMode == TimelineDragMode.Scrub)
        {
            double snappedX = SnapCanvasXForDrag(x, _dragMode, in snapshot, layout, modifiers, out _activeSnapGuideX);
            _hoverCanvasX = Math.Clamp(snappedX, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
            int idx = DesktopTimelineMath.XToFrameIndexByPts(snappedX, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
            long timeUs = DesktopTimelineMath.FrameBoundaryToTimeUs(Math.Max(0, idx), snapshot.FrameStartUs, snapshot.TotalDurationUs);
            _hoveredFrameIndex = idx;

            return new TimelinePointerAction(
                TimelinePointerActionKind.ScrubFrame,
                idx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Default,
                CapturePointer: false,
                ReleasePointer: false,
                StopPlayback: false,
                NeedsRepaint: true,
                TargetTimeUs: timeUs);
        }

        if (_dragMode == TimelineDragMode.RangeSelect)
        {
            _activeSnapGuideX = null;
            _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
            int idx = DesktopTimelineMath.XToFrameIndexByPts(x, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
            _hoveredFrameIndex = idx;
            int anchor = _selectionAnchorIndex >= 0 ? _selectionAnchorIndex : idx;

            if (!_rangeDragActivated && Math.Abs(x - _rangePressStartX) >= DefaultRangeDragThresholdPx)
            {
                _rangeDragActivated = true;
            }

            if (_rangeDragActivated)
            {
                return new TimelinePointerAction(
                    TimelinePointerActionKind.SelectFrameRange,
                    idx,
                    snapshot.EffectiveTrimStartUs,
                    snapshot.EffectiveTrimEndUs,
                    TimelineCursorKind.Default,
                    CapturePointer: false,
                    ReleasePointer: false,
                    StopPlayback: false,
                    NeedsRepaint: true,
                    AnchorFrameIndex: anchor);
            }

            return new TimelinePointerAction(
                TimelinePointerActionKind.None,
                idx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                TimelineCursorKind.Default,
                CapturePointer: false,
                ReleasePointer: false,
                StopPlayback: false,
                NeedsRepaint: true,
                AnchorFrameIndex: anchor);
        }

        if (_dragMode is TimelineDragMode.AudioRangeNew or TimelineDragMode.AudioRangeStart or TimelineDragMode.AudioRangeEnd)
        {
            double snappedX = SnapCanvasXForDrag(x, _dragMode, in snapshot, layout, modifiers, out _activeSnapGuideX);
            _hoverCanvasX = Math.Clamp(snappedX, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
            int idx = DesktopTimelineMath.XToFrameIndexByPts(snappedX, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
            _hoveredFrameIndex = idx;

            if (_dragMode == TimelineDragMode.AudioRangeNew &&
                !_audioDragActivated &&
                Math.Abs(x - _audioPressStartX) >= DefaultAudioDragThresholdPx)
            {
                _audioDragActivated = true;
            }

            TimelineCursorKind audioCursor = _dragMode == TimelineDragMode.AudioRangeNew
                ? TimelineCursorKind.IBeam
                : TimelineCursorKind.SizeWestEast;

            if (_audioDragActivated && snapshot.TotalDurationUs > 0)
            {
                long curUs = DesktopTimelineMath.XToTimeUs(snappedX, snapshot.TotalDurationUs, layout);
                _liveAudioRange = BuildClampedAudioRange(_audioAnchorUs, curUs, snapshot.TotalDurationUs);
                return new TimelinePointerAction(
                    TimelinePointerActionKind.SelectAudioRange,
                    idx,
                    snapshot.EffectiveTrimStartUs,
                    snapshot.EffectiveTrimEndUs,
                    audioCursor,
                    CapturePointer: false,
                    ReleasePointer: false,
                    StopPlayback: false,
                    NeedsRepaint: true,
                    AudioRange: _liveAudioRange);
            }

            return new TimelinePointerAction(
                TimelinePointerActionKind.None,
                idx,
                snapshot.EffectiveTrimStartUs,
                snapshot.EffectiveTrimEndUs,
                audioCursor,
                CapturePointer: false,
                ReleasePointer: false,
                StopPlayback: false,
                NeedsRepaint: true);
        }

        if (_dragMode is TimelineDragMode.TrimStart or TimelineDragMode.TrimEnd)
        {
            if (snapshot.TotalDurationUs > 0 && snapshot.FrameStartUs.Count > 0)
            {
                double snappedX = SnapCanvasXForDrag(x, _dragMode, in snapshot, layout, modifiers, out _activeSnapGuideX);
                int snappedBoundary = DesktopTimelineMath.SnapXToFrameBoundaryByPts(
                    snappedX, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
                bool editingStart = _dragMode == TimelineDragMode.TrimStart;
                var (startB, endB) = DesktopTimelineMath.ClampTrimBoundaries(
                    editingStart ? snappedBoundary : _trimDragStartBoundary,
                    editingStart ? _trimDragEndBoundary : snappedBoundary,
                    snapshot.FrameCount,
                    editingStart,
                    minSpanFrames: 1);

                _trimDragStartBoundary = startB;
                _trimDragEndBoundary = endB;
                _trimDragStartUs = DesktopTimelineMath.FrameBoundaryToTimeUs(startB, snapshot.FrameStartUs, snapshot.TotalDurationUs);
                _trimDragEndUs = DesktopTimelineMath.FrameBoundaryToTimeUs(endB, snapshot.FrameStartUs, snapshot.TotalDurationUs);

                // Align snap guide precisely to final clamped frame boundary if active
                if (_activeSnapGuideX.HasValue)
                {
                    int finalB = editingStart ? startB : endB;
                    _activeSnapGuideX = DesktopTimelineMath.FrameBoundaryToXByPts(
                        finalB, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);
                }

                int previewFrameIdx = editingStart
                    ? Math.Clamp(startB, 0, snapshot.FrameCount - 1)
                    : Math.Clamp(endB - 1, 0, snapshot.FrameCount - 1);
                _hoveredFrameIndex = previewFrameIdx;

                return new TimelinePointerAction(
                    TimelinePointerActionKind.PreviewTrim,
                    previewFrameIdx,
                    _trimDragStartUs,
                    _trimDragEndUs,
                    TimelineCursorKind.SizeWestEast,
                    CapturePointer: false,
                    ReleasePointer: false,
                    StopPlayback: false,
                    NeedsRepaint: true);
            }
            return NoOpAction(TimelineCursorKind.SizeWestEast);
        }

        // Pure hover state update
        _activeSnapGuideX = null;
        _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
        TimelineCursorKind cursor = UpdateHoverTargets(x, y, in snapshot, layout);
        return new TimelinePointerAction(
            TimelinePointerActionKind.None,
            _hoveredFrameIndex,
            snapshot.EffectiveTrimStartUs,
            snapshot.EffectiveTrimEndUs,
            cursor,
            CapturePointer: false,
            ReleasePointer: false,
            StopPlayback: false,
            NeedsRepaint: true);
    }

    public TimelinePointerAction OnPointerReleased(
        double x,
        double y,
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout,
        bool commitTrim = true)
    {
        TimelineDragMode prevMode = _dragMode;
        if (prevMode == TimelineDragMode.None)
            return NoOpAction(TimelineCursorKind.Default);

        bool wasAudioDragActivated = _audioDragActivated;
        long audioClickUs = _audioAnchorUs;

        _dragMode = TimelineDragMode.None;
        _rangeDragActivated = false;
        _audioDragActivated = false;
        _liveAudioRange = TimelineAudioRange.Empty;
        _activeSnapGuideX = null;

        TimelineCursorKind nextCursor = snapshot.FrameCount > 0
            ? UpdateHoverTargets(x, y, in snapshot, layout)
            : TimelineCursorKind.Default;

        if (commitTrim && prevMode is TimelineDragMode.TrimStart or TimelineDragMode.TrimEnd)
        {
            return new TimelinePointerAction(
                TimelinePointerActionKind.CommitTrim,
                _hoveredFrameIndex,
                _trimDragStartUs,
                _trimDragEndUs,
                nextCursor,
                CapturePointer: false,
                ReleasePointer: true,
                StopPlayback: false,
                NeedsRepaint: true);
        }

        // Plain single click on Audio Waveform without dragging:
        // If clicked inside an already-muted audio range -> select that muted span for instant restore!
        // Otherwise -> clear any active audio selection cleanly without moving Playhead!
        if (prevMode == TimelineDragMode.AudioRangeNew && !wasAudioDragActivated)
        {
            if (snapshot.MutedAudioRanges != null)
            {
                for (int i = 0; i < snapshot.MutedAudioRanges.Count; i++)
                {
                    TimelineAudioRange mr = snapshot.MutedAudioRanges[i];
                    if (mr.Contains(audioClickUs))
                    {
                        return new TimelinePointerAction(
                            TimelinePointerActionKind.SelectAudioRange,
                            _hoveredFrameIndex,
                            snapshot.EffectiveTrimStartUs,
                            snapshot.EffectiveTrimEndUs,
                            nextCursor,
                            CapturePointer: false,
                            ReleasePointer: true,
                            StopPlayback: false,
                            NeedsRepaint: true,
                            AudioRange: mr);
                    }
                }
            }

            if (!snapshot.SelectedAudioRange.IsEmpty)
            {
                return new TimelinePointerAction(
                    TimelinePointerActionKind.ClearAudioSelection,
                    _hoveredFrameIndex,
                    snapshot.EffectiveTrimStartUs,
                    snapshot.EffectiveTrimEndUs,
                    nextCursor,
                    CapturePointer: false,
                    ReleasePointer: true,
                    StopPlayback: false,
                    NeedsRepaint: true);
            }
        }

        return new TimelinePointerAction(
            TimelinePointerActionKind.None,
            _hoveredFrameIndex,
            snapshot.EffectiveTrimStartUs,
            snapshot.EffectiveTrimEndUs,
            nextCursor,
            CapturePointer: false,
            ReleasePointer: true,
            StopPlayback: false,
            NeedsRepaint: true);
    }

    // ══════════════════════════════════════════════════════════════
    //  越界三档定速自动滚屏（按距离分段定档匀速滚动，非手部位移耦合）
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 计算拖拽时指针在视口边缘或窗口外的自动滚动档位与定常速度（px/s）：
    /// 即使鼠标停在窗口外静止不动，仍按所在段落档位稳定自动滚动；回到视口安全区则立即归零。
    /// </summary>
    public static (TimelineAutoScrollTier Tier, double VelocityPxPerSec) ComputeEdgeAutoScrollVelocity(
        double pointerViewportX,
        double viewportWidth,
        double innerEdgeZonePx = 20.0)
    {
        if (!double.IsFinite(pointerViewportX) || !double.IsFinite(viewportWidth) || viewportWidth <= 8.0)
            return (TimelineAutoScrollTier.None, 0.0);

        double zone = Math.Clamp(innerEdgeZonePx, 6.0, viewportWidth * 0.18);
        double rightStart = viewportWidth - zone;

        if (pointerViewportX > rightStart)
        {
            double overhang = pointerViewportX - rightStart;
            return ResolveTierPositive(overhang);
        }

        if (pointerViewportX < zone)
        {
            double overhang = zone - pointerViewportX;
            var (tier, speed) = ResolveTierPositive(overhang);
            return (tier, -speed);
        }

        return (TimelineAutoScrollTier.None, 0.0);
    }

    private static (TimelineAutoScrollTier Tier, double SpeedPxPerSec) ResolveTierPositive(double overhangPx)
    {
        if (overhangPx <= 0.0)
            return (TimelineAutoScrollTier.None, 0.0);
        if (overhangPx <= 36.0)
            return (TimelineAutoScrollTier.Slow, AutoScrollSlowSpeedPxPerSec);
        if (overhangPx <= 110.0)
            return (TimelineAutoScrollTier.Medium, AutoScrollMediumSpeedPxPerSec);
        return (TimelineAutoScrollTier.Fast, AutoScrollFastSpeedPxPerSec);
    }

    /// <summary>
    /// 根据定档速度与帧间隔时间推进滚动条偏移量，并严格夹持在 [0, maxScroll]。
    /// </summary>
    public static double AdvanceAutoScrollOffset(
        double currentScrollOffset,
        double viewportWidth,
        double canvasWidth,
        double velocityPxPerSec,
        double dtSeconds)
    {
        double maxScroll = Math.Max(0.0, canvasWidth - viewportWidth);
        if (maxScroll <= 0.5 || viewportWidth <= 2.0 || !double.IsFinite(currentScrollOffset))
            return 0.0;

        double safeCur = Math.Clamp(currentScrollOffset, 0.0, maxScroll);
        if (!double.IsFinite(velocityPxPerSec) || Math.Abs(velocityPxPerSec) < 0.1 ||
            !double.IsFinite(dtSeconds) || dtSeconds <= 0.0)
        {
            return safeCur;
        }

        double clampedDt = Math.Clamp(dtSeconds, 0.001, 0.05);
        return Math.Clamp(safeCur + velocityPxPerSec * clampedDt, 0.0, maxScroll);
    }

    public bool CancelDrag()
    {
        if (_dragMode == TimelineDragMode.None)
            return false;
        _dragMode = TimelineDragMode.None;
        _rangeDragActivated = false;
        _audioDragActivated = false;
        _liveAudioRange = TimelineAudioRange.Empty;
        _activeSnapGuideX = null;
        return true;
    }

    public bool OnPointerExited()
    {
        if (_dragMode != TimelineDragMode.None)
            return false;

        bool hadHover = _hoverCanvasX.HasValue ||
                        _hoveredTrimHandle != TimelineTrimHandleHit.None ||
                        _hoveredCoverPin != TimelineCoverPinKind.None ||
                        _hoveredFrameIndex >= 0;
        ClearHoverState();
        return hadHover;
    }

    public void ClearHoverState()
    {
        _hoverCanvasX = null;
        _hoverCanvasY = null;
        _activeSnapGuideX = null;
        _hoveredTrimHandle = TimelineTrimHandleHit.None;
        _hoveredCoverPin = TimelineCoverPinKind.None;
        _hoveredFrameIndex = -1;
    }

    private static TimelineTrimHandleHit HitTestAudioSelectionEdge(
        double x,
        TimelineAudioRange range,
        long totalDurationUs,
        DesktopTimelineLayout layout,
        double tolerancePx = DefaultAudioEdgeHitTolerancePx)
    {
        if (range.IsEmpty || totalDurationUs <= 0 || !double.IsFinite(x))
            return TimelineTrimHandleHit.None;

        double sx = DesktopTimelineMath.TimeUsToX(range.StartUs, totalDurationUs, layout);
        double ex = DesktopTimelineMath.TimeUsToX(range.EndUs, totalDurationUs, layout);
        return DesktopTimelineMath.HitTestTrimHandle(x, sx, ex, tolerancePx);
    }

    private static TimelineAudioRange BuildClampedAudioRange(long anchorUs, long currentUs, long totalDurationUs)
    {
        long maxUs = Math.Max(DesktopTimelineMath.MinValidAudioRangeSpanUs, totalDurationUs);
        long lo = Math.Clamp(Math.Min(anchorUs, currentUs), 0L, maxUs);
        long hi = Math.Clamp(Math.Max(anchorUs, currentUs), 0L, maxUs);
        if (hi - lo < DesktopTimelineMath.MinValidAudioRangeSpanUs)
        {
            if (hi + DesktopTimelineMath.MinValidAudioRangeSpanUs <= maxUs)
                hi = lo + DesktopTimelineMath.MinValidAudioRangeSpanUs;
            else
                lo = Math.Max(0L, hi - DesktopTimelineMath.MinValidAudioRangeSpanUs);
        }
        return new TimelineAudioRange(lo, hi);
    }

    private TimelineCursorKind UpdateHoverTargets(
        double x,
        double y,
        in TimelineInteractionSnapshot snapshot,
        DesktopTimelineLayout layout)
    {
        _hoveredCoverPin = HitTestCoverPin(x, y, in snapshot, layout);
        _hoveredTrimHandle = TimelineTrimHandleHit.None;
        _hoveredFrameIndex = DesktopTimelineMath.XToFrameIndexByPts(
            x, snapshot.FrameCount, snapshot.FrameStartUs, snapshot.TotalDurationUs, layout);

        TimelinePlayheadSpan phSpan = GetPlayheadFrameSpan(in snapshot, layout);
        double capGrabRight = Math.Max(phSpan.HeadX + 9.0, Math.Min(phSpan.SpanRightX + 2.0, phSpan.HeadX + 22.0));
        if (y >= 0.0 && y <= 15.0 && x >= phSpan.HeadX - 9.0 && x <= capGrabRight)
            return TimelineCursorKind.Hand;

        if (_hoveredCoverPin == TimelineCoverPinKind.None &&
            snapshot.CanEditTrim &&
            snapshot.TotalDurationUs > 0 &&
            y >= DefaultFilmstripTop - 4.0 &&
            y <= DefaultWaveformBottom + 4.0)
        {
            TimelineTrimGeometry trim = ResolveFrameSnappedTrimGeometry(in snapshot, layout);
            _hoveredTrimHandle = DesktopTimelineMath.HitTestOutboardTrimHandle(
                x, trim.StartEdgeX, trim.EndEdgeX, DefaultTrimOuterTolerancePx, DefaultTrimInnerTolerancePx);
        }

        if (_hoveredTrimHandle != TimelineTrimHandleHit.None)
            return TimelineCursorKind.SizeWestEast;
        if (_hoveredCoverPin != TimelineCoverPinKind.None)
            return TimelineCursorKind.Hand;

        if (y >= DefaultWaveformTop - 1.0 && y <= DefaultWaveformBottom + 2.0)
        {
            if (!snapshot.SelectedAudioRange.IsEmpty && snapshot.TotalDurationUs > 0)
            {
                TimelineTrimHandleHit edgeHit = HitTestAudioSelectionEdge(
                    x, snapshot.SelectedAudioRange, snapshot.TotalDurationUs, layout);
                if (edgeHit != TimelineTrimHandleHit.None)
                    return TimelineCursorKind.SizeWestEast;
            }
            return TimelineCursorKind.IBeam;
        }

        return TimelineCursorKind.Default;
    }

    private static TimelinePointerAction NoOpAction(TimelineCursorKind cursor) =>
        new(TimelinePointerActionKind.None, -1, 0L, 0L, cursor, false, false, false, false);
}
