using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using LivePhotoBox.Media;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.Models;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 悬停胶片帧缩略图放大镜浮层数据。
/// </summary>
public readonly record struct TimelineHoverLoupeInfo(
    int FrameIndex,
    double ViewportX,
    string Caption,
    string? BadgeText = null,
    bool IsDeletedBadge = false,
    string? OverrideImagePath = null);

/// <summary>
/// 剪映式片段波纹时间轴画布控件（Clip-First Ripple NLE）：
///   1. 彻底移除 V/A 轨道头徽章、全局 [ ] 裁剪括号与红斜线僵尸层，空间全部还给视频胶片与声波；
///   2. 单击即选中整段 Clip（独立圆角卡片 + 2px 切缝 + 选中态左右 6px 无损收边把手）；
///   3. 拖拽片段左右边无损收放（含向外拉回源素材），拖拽片段主体支持换序（带插入线预览）；
///   4. 拖拽标尺/播放头带 7px 磁吸（吸附切缝、封面帧、首尾），标尺与时间码全程显示剪后有效时长；
///   5. 音频轨按 AudioClip 渲染真实切片声波，支持联动高亮、单段静音灰线、独立选中与边缘裁剪。
/// </summary>
public sealed class EditTimelineCanvas : Control
{
    public const double CanvasHeightDip = 120.0;
    public const double BasePixelsPerSecond = 240.0;
    public const double MinZoomFactor = 0.15;
    public const double MaxZoomFactor = 16.0;
    private const double TrackHorizontalPadding = 10.0;
    private const double RulerHeight = 22.0;
    private const double FilmstripTop = 26.0;
    private const double FilmstripHeight = 52.0;
    private const double FilmstripBottom = FilmstripTop + FilmstripHeight;
    private const double WaveformTop = 83.0;
    private const double WaveformHeight = 30.0;
    private const double WaveformBottom = WaveformTop + WaveformHeight;
    private const double CoverPinCenterY = FilmstripTop - 2.0;
    private const double EdgeHitThresholdPx = 7.0;
    private const double SnapThresholdPx = 7.0;
    private const double ReorderDragThresholdPx = 8.0;
    private const double ProportionalBaseFrameWidth = 44.0;

    // 逐帧精修模式固定正方形帧卡布局（禁用缩放，仅横向滚屏）
    private const double FrameGridCardSize = 56.0;
    private const double FrameGridCardGap = 4.0;
    private const double FrameGridPitch = FrameGridCardSize + FrameGridCardGap;
    private const double FrameGridTop = 16.0;
    private const double FrameGridBottom = FrameGridTop + FrameGridCardSize;

    private enum CanvasDragKind
    {
        None = 0,
        ScrubPlayhead = 1,
        TrimVideoStart = 2,
        TrimVideoEnd = 3,
        TrimAudioStart = 4,
        TrimAudioEnd = 5,
        ReorderVideoClip = 6,
        ReorderAudioClip = 7,
        ReorderFrame = 20,
        MiddlePan = 8
    }

    private EditViewModel? _viewModel;
    private double _viewportLeft;
    private double _viewportWidth = 480.0;
    private double _zoomFactor = 1.0;
    private bool _needsInitialFit = true;
    private TimelineDisplayMode _displayMode = TimelineDisplayMode.FitToWidth;
    private TimeSpan? _livePlaybackPosition;
    private IPointer? _capturedPointer;
    private Visual? _viewportReference;

    // 16ms 三档定速越界自动滚屏
    private DispatcherTimer? _autoScrollTimer;
    private long _lastAutoScrollTimestamp;
    private bool _hasLastPointerViewportX;
    private double _lastPointerViewportX;

    // 指针与拖拽状态
    private CanvasDragKind _dragKind = CanvasDragKind.None;
    private Guid _dragClipId;
    private int _dragOrigClipIndex = -1;
    private double _dragStartCanvasX;
    private double _dragCurrentCanvasX;
    private double _dragGrabOffsetX;
    private double _dragStartViewportX;
    private double _dragStartScrollOffsetX;
    private double _dragStartPixelsPerUs;
    private long _dragAnchorUs;
    private long _dragTrimInitialPlayheadUs;
    private long _dragTrimInitialEdgeTimelineUs;
    private bool _reorderDraggingActive;
    private int _reorderTargetIndex = -1;

    // 悬停、边缘方向指示与吸附状态
    private double? _hoverCanvasX;
    private double? _hoverCanvasY;
    private Guid? _hoveredVideoClipId;
    private Guid? _hoveredAudioClipId;
    private Guid? _hoveredEdgeClipId;
    private bool _hoveredEdgeIsStart;
    private bool _hoveredEdgeIsAudio;
    private double? _activeSnapGuideX;
    private int _hoveredFrameSliceIndex = -1;
    private int _imageDropBoundary = -1;
    private object? _imageDropTransfer;
    private string[] _imageDropPaths = [];
    private int _dragDropHoverSliceIndex = -1;

    private static Cursor? _trimStartBracketCursor;
    private static Cursor? _trimEndBracketCursor;
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor SizeAllCursor = new(StandardCursorType.SizeAll);
    private const int MaxExternalImageThumbs = 48;

    private readonly Dictionary<(string Text, bool IsDark, Color BrushColor), FormattedText> _rulerTextCache = new();
    private readonly Dictionary<(string Text, bool IsDark, Color BrushColor), FormattedText> _badgeTextCache = new();
    private readonly Dictionary<string, Bitmap?> _externalImageThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _externalImageLastUsedEpoch = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _externalImageThumbLru = new();
    private int _renderPassEpoch;
    private readonly Dictionary<(string Path, int Bucket), WriteableBitmap?> _externalVideoThumbCache = new();
    private readonly HashSet<(string Path, int Bucket)> _externalVideoThumbPending = new();
    private int _externalCacheGeneration;

    public double ZoomFactor => _zoomFactor;
    public TimelineDisplayMode DisplayMode => _displayMode;
    public bool IsPointerDragging => _dragKind != CanvasDragKind.None;

    public void ToggleDisplayMode()
    {
        SetDisplayMode(_displayMode == TimelineDisplayMode.FitToWidth
            ? TimelineDisplayMode.FrameProportional
            : TimelineDisplayMode.FitToWidth);
    }

    public void SetDisplayMode(TimelineDisplayMode mode)
    {
        if (_displayMode == mode)
            return;
        _displayMode = mode;
        InvalidateVisual();
    }

    public Visual? ViewportReference
    {
        get => _viewportReference;
        set => _viewportReference = value;
    }

    public event Action? UserSeekStarted;
    public event Action<string?>? HoverReadoutChanged;
    public event Action<TimelineHoverLoupeInfo?>? HoverLoupeChanged;
    public event Action<ProjectedVideoClip, long, Point>? VideoClipContextMenuRequested;
    public event Action<ProjectedAudioClip, long, Point>? AudioClipContextMenuRequested;
    public event Action<int, Point>? FrameGridContextMenuRequested;
    public event Action? FrameDurationRequested;
    public event Action<double>? ScrollOffsetRequested;

    private readonly record struct Palette(
        IBrush TrackBg,
        IBrush RulerBg,
        IPen RulerBorderPen,
        IPen RulerMajorTickPen,
        IPen RulerMinorTickPen,
        IBrush RulerTextBrush,
        IBrush PlaceholderEven,
        IBrush PlaceholderOdd,
        IPen ClipIdleBorderPen,
        IPen ClipHoverBorderPen,
        IPen ClipSelectedBorderPen,
        IPen LinkedAudioBorderPen,
        IBrush ClipHandleBrush,
        IPen ClipHandleGripPen,
        IBrush StaticClipBadgeBg,
        IBrush StaticClipBadgeFg,
        IBrush ReorderGhostFill,
        IPen ReorderInsertPen,
        IBrush CurrentPinFill,
        IPen PinStrokePen,
        IBrush StarFill,
        IBrush AudioTrackBg,
        IBrush AudioMutedBg,
        IPen AudioGridLinePen,
        IBrush AudioEmptyTextBrush,
        IBrush WaveformActive,
        IBrush WaveformPeakCap,
        IBrush WaveformClipAccent,
        IBrush WaveformDimmed,
        IPen WaveformBaselinePen,
        IPen HoverGhostPen,
        IPen SnapGuidePen,
        IBrush PlayheadSpanTint,
        IBrush PlayheadSpanBarBrush,
        IBrush PlayheadFill,
        IPen PlayheadLinePen,
        IPen PlayheadHaloPen,
        IPen PlayheadCapStrokePen,
        IBrush ReplacedBadgeBg,
        IPen DropInsertPen,
        IBrush FrameDropTintBrush,
        IBrush FrameSelectedTintBrush);

    private static Palette LightPalette = CreatePalette(isDark: false);
    private static Palette DarkPalette = CreatePalette(isDark: true);
    private static readonly Typeface UiTypeface = new(LpbTypography.UiFontFamily);
    private static readonly Typeface UiSemiBoldTypeface = new(LpbTypography.UiFontFamily, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly StreamGeometry UnitPlayheadCapGeometry = CreateUnitPlayheadCapGeometry();
    private static readonly StreamGeometry UnitFivePointStarGeometry = CreateUnitFivePointStarGeometry();

    static EditTimelineCanvas()
    {
        LpbSystemAccent.AccentChanged += (_, _) =>
        {
            LightPalette = CreatePalette(isDark: false);
            DarkPalette = CreatePalette(isDark: true);
        };
    }

    public EditTimelineCanvas()
    {
        Height = CanvasHeightDip;
        ClipToBounds = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        TextOptions.SetBaselinePixelAlignment(this, BaselinePixelAlignment.Aligned);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnCanvasDragOver);
        AddHandler(DragDrop.DragOverEvent, OnCanvasDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnCanvasDragLeave);
        AddHandler(DragDrop.DropEvent, OnCanvasDrop);
    }

    public void AttachViewModel(EditViewModel? vm)
    {
        _viewModel = vm;
        InvalidateVisual();
    }

    public void ResetForNewDocument()
    {
        _zoomFactor = 1.0;
        _needsInitialFit = true;
        CancelActiveDrag();
        ClearExternalImageCache();
        InvalidateVisual();
    }

    /// <summary>
    /// 一键缩放到刚好适配视口（两边严丝合缝顶住、不留白边，对标 PR 的 \ 键）。
    /// </summary>
    public bool FitToViewport()
    {
        if (!TryComputeFitZoomFactor(out double fitZoom))
            return false;

        _zoomFactor = fitZoom;
        _needsInitialFit = false;
        InvalidateVisual();
        return true;
    }

    public bool IsFittedToViewport()
    {
        if (!TryComputeFitZoomFactor(out double fitZoom))
            return false;
        return Math.Abs(_zoomFactor - fitZoom) < 0.001;
    }

    private bool TryComputeFitZoomFactor(out double fitZoom)
    {
        fitZoom = 1.0;
        long effUs = GetEffectiveTotalUs();
        if (effUs <= 0L || _viewportWidth <= TrackHorizontalPadding * 2.0 + 10.0)
            return false;

        double targetTrackW = Math.Max(40.0, _viewportWidth - TrackHorizontalPadding * 2.0);
        double effSec = effUs / 1_000_000.0;
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel != null)
        {
            double fps = _viewModel.EffectiveTimelineFps;
            double estFrames = Math.Max(1.0, effSec * fps);
            fitZoom = Math.Clamp(targetTrackW / (estFrames * ProportionalBaseFrameWidth), MinZoomFactor, MaxZoomFactor);
        }
        else
        {
            fitZoom = Math.Clamp((targetTrackW / effSec) / BasePixelsPerSecond, MinZoomFactor, MaxZoomFactor);
        }
        return true;
    }

    private void OnSystemAccentChanged(object? sender, EventArgs e)
    {
        _rulerTextCache.Clear();
        _badgeTextCache.Clear();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LpbSystemAccent.AccentChanged -= OnSystemAccentChanged;
        LpbSystemAccent.AccentChanged += OnSystemAccentChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LpbSystemAccent.AccentChanged -= OnSystemAccentChanged;
        CancelActiveDrag();
        StopAutoScrollTimer();
        ClearExternalImageCache();
        base.OnDetachedFromVisualTree(e);
    }

    public void SetZoomFactor(double zoom)
    {
        _zoomFactor = Math.Clamp(zoom, MinZoomFactor, MaxZoomFactor);
        _needsInitialFit = false;
        InvalidateVisual();
    }

    public void UpdateViewport(double viewportLeft, double viewportWidth)
    {
        _viewportLeft = Math.Max(0.0, viewportLeft);
        if (viewportWidth > 1.0)
            _viewportWidth = viewportWidth;
        if (_needsInitialFit && GetEffectiveTotalUs() > 0L && _viewportWidth > TrackHorizontalPadding * 2.0 + 10.0)
        {
            FitToViewport();
            return;
        }
        InvalidateVisual();
    }

    public void SyncPlaybackPosition(TimeSpan? position)
    {
        _livePlaybackPosition = position;
        InvalidateVisual();
    }

    private double GetPixelsPerUs()
    {
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel != null)
        {
            double fps = _viewModel.EffectiveTimelineFps;
            return (fps * ProportionalBaseFrameWidth * _zoomFactor) / 1_000_000.0;
        }

        // PR 式绝对固定比例尺（100% = 240 px/s，15%~1600% 自由缩放）：
        // 拖拽裁剪/分割/波纹删除绝不改变比例尺与缩放百分比；缩小可自然留白，放大可超出画布滚屏。
        return (BasePixelsPerSecond * _zoomFactor) / 1_000_000.0;
    }

    private IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> GetFrameGridSlices(EditViewModel vm)
    {
        return vm.CurrentTimelineProjection.ComputeEffectiveFrameSlices(
            vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs, vm.EffectiveTimelineFps);
    }

    private static Rect GetFrameGridCardRect(int sliceIndex)
    {
        double x = TrackHorizontalPadding + sliceIndex * FrameGridPitch;
        return new Rect(x, FrameGridTop, FrameGridCardSize, FrameGridCardSize);
    }

    private bool HitTestFrameGridCard(Point pos, int sliceCount, out int sliceIndex)
    {
        sliceIndex = -1;
        if (sliceCount <= 0 || pos.Y < FrameGridTop - 4.0 || pos.Y > FrameGridBottom + 24.0)
            return false;

        double relX = pos.X - TrackHorizontalPadding;
        if (relX < -4.0)
            return false;

        int candidate = Math.Clamp((int)Math.Floor(Math.Max(0.0, relX) / FrameGridPitch), 0, sliceCount - 1);
        Rect cardRect = GetFrameGridCardRect(candidate);
        if (pos.X >= cardRect.X - 3.0 && pos.X <= cardRect.Right + 3.0)
        {
            sliceIndex = candidate;
            return true;
        }
        return false;
    }

    public double GetCanvasWidth()
    {
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel is { HasEffectiveMotionVideo: true } vm)
        {
            int sliceCount = GetFrameGridSlices(vm).Count;
            double gridW = sliceCount > 0
                ? sliceCount * FrameGridCardSize + Math.Max(0, sliceCount - 1) * FrameGridCardGap
                : 0.0;
            return Math.Max(_viewportWidth, TrackHorizontalPadding * 2.0 + gridW + 28.0);
        }

        long effUs = GetEffectiveTotalUs();
        double contentW = effUs > 0L ? effUs * GetPixelsPerUs() : 0.0;
        return Math.Max(_viewportWidth, TrackHorizontalPadding * 2.0 + contentW);
    }

    private double GetTrackWidth()
    {
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel is { HasEffectiveMotionVideo: true } vm)
        {
            int sliceCount = GetFrameGridSlices(vm).Count;
            return Math.Max(1.0, sliceCount * FrameGridCardSize + Math.Max(0, sliceCount - 1) * FrameGridCardGap);
        }

        long effUs = GetEffectiveTotalUs();
        return Math.Max(1.0, effUs * GetPixelsPerUs());
    }

    public double EffectiveUsToCanvasX(long effectiveUs)
    {
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel is { HasEffectiveMotionVideo: true } vm)
        {
            var slices = GetFrameGridSlices(vm);
            if (slices.Count == 0 || effectiveUs <= 0L)
                return TrackHorizontalPadding;
            for (int i = 0; i < slices.Count; i++)
            {
                var sl = slices[i];
                if (effectiveUs < sl.TimelineEndUs || i == slices.Count - 1)
                {
                    Rect r = GetFrameGridCardRect(i);
                    double dur = Math.Max(1.0, sl.TimelineEndUs - sl.TimelineStartUs);
                    double u = Math.Clamp((effectiveUs - sl.TimelineStartUs) / dur, 0.0, 1.0);
                    return r.X + u * r.Width;
                }
            }
            return TrackHorizontalPadding;
        }

        if (effectiveUs <= 0L) return TrackHorizontalPadding;
        return TrackHorizontalPadding + effectiveUs * GetPixelsPerUs();
    }

    public long CanvasXToEffectiveUs(double canvasX)
    {
        if (_displayMode == TimelineDisplayMode.FrameProportional && _viewModel is { HasEffectiveMotionVideo: true } vm)
        {
            var slices = GetFrameGridSlices(vm);
            if (slices.Count == 0) return 0L;
            int idx = Math.Clamp((int)Math.Floor(Math.Max(0.0, canvasX - TrackHorizontalPadding) / FrameGridPitch), 0, slices.Count - 1);
            return slices[idx].TimelineStartUs;
        }

        long totalUs = GetEffectiveTotalUs();
        double ppu = GetPixelsPerUs();
        if (ppu <= 0.0) return 0L;
        long rulerMaxUs = Math.Max(totalUs, (long)Math.Floor(Math.Max(0.0, GetCanvasWidth() - TrackHorizontalPadding) / ppu));
        long raw = (long)Math.Round((canvasX - TrackHorizontalPadding) / ppu);
        return Math.Clamp(raw, 0L, rulerMaxUs);
    }

    private long GetEffectiveTotalUs()
    {
        if (_viewModel == null) return 0L;
        long eff = _viewModel.EffectiveCanvasDurationUs;
        return eff > 0L ? eff : _viewModel.TotalDurationUs;
    }

    public void RequestVisibleTilePrefetch()
    {
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        var proj = vm.CurrentTimelineProjection;
        long[] pts = vm.GetCachedTimelineFrameStartUs();
        long srcTotal = vm.TotalDurationUs;
        double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
        double tileW = Math.Max(28.0, FilmstripHeight * tileAspect);
        var indices = new HashSet<int>();

        if (_displayMode == TimelineDisplayMode.FrameProportional)
        {
            var slices = GetFrameGridSlices(vm);
            if (slices.Count > 0)
            {
                int first = Math.Max(0, (int)Math.Floor((_viewportLeft - TrackHorizontalPadding) / FrameGridPitch) - 4);
                int last = Math.Min(slices.Count - 1, (int)Math.Ceiling((_viewportLeft + _viewportWidth - TrackHorizontalPadding) / FrameGridPitch) + 4);
                for (int s = first; s <= last; s++)
                {
                    int fIdx = slices[s].SourceFrameIndex;
                    if (fIdx >= 0 && fIdx < vm.TimelineFrames.Count)
                        indices.Add(fIdx);
                }
            }
        }
        else
        {
            for (int c = 0; c < proj.VideoClips.Count; c++)
            {
                var pc = proj.VideoClips[c];
                if (pc.Clip.Kind == TimelineClipKind.FreezeFrame)
                {
                    if (pc.Clip.FreezeSourceFrameIndex >= 0 && pc.Clip.FreezeSourceFrameIndex < vm.TimelineFrames.Count)
                        indices.Add(pc.Clip.FreezeSourceFrameIndex);
                    continue;
                }
                if (pc.Clip.Kind != TimelineClipKind.VideoSource) continue;

                double clipL = EffectiveUsToCanvasX(pc.TimelineStartUs);
                double clipR = EffectiveUsToCanvasX(pc.TimelineEndUs);
                if (clipR < _viewportLeft - 200.0 || clipL > _viewportLeft + _viewportWidth + 200.0)
                    continue;

                int tileCount = Math.Max(1, (int)Math.Ceiling((clipR - clipL) / tileW));
                for (int t = 0; t < tileCount; t++)
                {
                    double u = (t + 0.5) / tileCount;
                    long srcUs = pc.Clip.SourceStartUs + (long)Math.Round(u * pc.Clip.DurationUs);
                    int fIdx = EditTimelineMetrics.FindNearestFrameIndex(pts, srcUs);
                    if (fIdx >= 0 && fIdx < vm.TimelineFrames.Count)
                        indices.Add(fIdx);
                }
            }
        }

        if (vm.CurrentCoverFrameIndex >= 0 && vm.CurrentCoverFrameIndex < vm.TimelineFrames.Count)
            indices.Add(vm.CurrentCoverFrameIndex);
        if (vm.PlayheadFrameIndex >= 0 && vm.PlayheadFrameIndex < vm.TimelineFrames.Count)
            indices.Add(vm.PlayheadFrameIndex);

        if (indices.Count > 0)
            vm.FrameCache.RequestFilmstripIndices(new List<int>(indices));
    }

    public void CancelActiveDrag()
    {
        StopAutoScrollTimer();
        _hasLastPointerViewportX = false;
        if (_dragKind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd or CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
            _viewModel?.CancelClipEdgeTrim();

        _dragKind = CanvasDragKind.None;
        _reorderDraggingActive = false;
        _reorderTargetIndex = -1;
        _activeSnapGuideX = null;
        ReleaseCaptureSafe();
        Cursor = Cursor.Default;
        InvalidateVisual();
    }

    // ══════════════════════════════════════════════════════════════
    //  纯渲染 Render(DrawingContext)
    // ══════════════════════════════════════════════════════════════

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        _renderPassEpoch++;
        double canvasW = Bounds.Width;
        if (canvasW <= 1.0) return;

        bool isDark = ActualThemeVariant == ThemeVariant.Dark;
        Palette p = isDark ? DarkPalette : LightPalette;
        context.FillRectangle(p.TrackBg, new Rect(0, 0, canvasW, CanvasHeightDip));

        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        var proj = vm.CurrentTimelineProjection;
        long effectiveTotalUs = GetEffectiveTotalUs();
        if (effectiveTotalUs <= 0L)
            return;

        if (_displayMode == TimelineDisplayMode.FrameProportional)
        {
            RenderFrameGridMode(context, vm, proj, isDark, p);
            return;
        }

        DrawRulerLane(context, effectiveTotalUs, isDark, p);
        DrawVideoClipsLane(context, vm, proj, isDark, p);
        DrawAudioClipsLane(context, vm, proj, isDark, p);
        if (vm.HasTransferredFrames)
        {
            var slices = proj.ComputeEffectiveFrameSlices(vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs, vm.EffectiveTimelineFps);
            foreach (int i in vm.SelectedFrameSliceIndices)
            {
                if (i < 0 || i >= slices.Count) continue;
                double left = EffectiveUsToCanvasX(slices[i].TimelineStartUs);
                double right = EffectiveUsToCanvasX(slices[i].TimelineEndUs);
                context.DrawRectangle(null, p.ClipSelectedBorderPen,
                    new Rect(left, FilmstripTop, Math.Max(1, right - left), FilmstripHeight));
            }
        }
        DrawFloatingReorderClip(context, vm, proj, isDark, p);
        DrawHoverGhostCursor(context, p);
        DrawMagneticSnapGuide(context, p);
        DrawCoverMarker(context, vm, p);
        DrawPlayhead(context, vm, p);
    }

    /// <summary>
    /// 逐帧精修模式渲染：完全剥离时间标尺与声波轨，每帧占用固定 72×72 正方形画格卡片，禁用缩放，仅支持横向浏览与单帧/多帧交互。
    /// </summary>
    private void RenderFrameGridMode(DrawingContext ctx, EditViewModel vm, TimelineProjection proj, bool isDark, Palette p)
    {
        var slices = GetFrameGridSlices(vm);
        if (slices.Count == 0)
            return;

        bool isZh = LocalizationService.Instance.IsChineseUi;
        int count = vm.TimelineFrames.Count;
        int nearestFallbackDist = Math.Max(10, count / 4);
        long playheadUs = (vm.IsTimelinePlaying && _livePlaybackPosition.HasValue)
            ? Math.Max(0L, _livePlaybackPosition.Value.Ticks / 10L)
            : vm.PlayheadEffectiveUs;

        int playheadSliceIdx = 0;
        for (int i = 0; i < slices.Count; i++)
        {
            if (playheadUs < slices[i].TimelineEndUs || i == slices.Count - 1)
            {
                playheadSliceIdx = i;
                break;
            }
        }

        var covMap = vm.GetEffectiveCoverMapping();
        var accentBrush = p.PlayheadSpanBarBrush;
        var dropTintBrush = p.FrameDropTintBrush;
        var replacedBadgeBg = p.ReplacedBadgeBg;
        var dropPen = p.DropInsertPen;

        int firstVisible = Math.Max(0, (int)Math.Floor((_viewportLeft - TrackHorizontalPadding) / FrameGridPitch) - 1);
        int lastVisible = Math.Min(slices.Count - 1, (int)Math.Ceiling((_viewportLeft + _viewportWidth - TrackHorizontalPadding) / FrameGridPitch) + 1);

        for (int s = firstVisible; s <= lastVisible; s++)
        {
            var sl = slices[s];
            Rect cardRect = GetFrameGridCardRect(s);
            ProjectedVideoClip? pc = (sl.ClipIndex >= 0 && sl.ClipIndex < proj.VideoClips.Count)
                ? proj.VideoClips[sl.ClipIndex]
                : null;

            bool isSelected = vm.SelectedFrameSliceIndices.Contains(s);
            bool isPlayhead = s == playheadSliceIdx;
            bool isHovered = _hoveredFrameSliceIndex == s;
            bool isDropTarget = _dragDropHoverSliceIndex == s;

            if (pc.HasValue && vm.IsFrameContext(pc.Value.Clip))
                ctx.FillRectangle(accentBrush, new Rect(cardRect.X, 12, cardRect.Width, 1));
            // 1. 顶部当前帧激活条（指示当前预览帧）
            if (isPlayhead)
            {
                var topBar = new Rect(cardRect.X + (cardRect.Width - 24.0) * 0.5, 7.0, 24.0, 3.0);
                ctx.FillRectangle(accentBrush, topBar, 1.5f);
            }

            // 2. 正方形圆角卡片主体
            bool isReplaced = false;
            string? tagText = null;
            using (ctx.PushClip(new RoundedRect(cardRect, 6.0)))
            {
                Bitmap? customBmp = null;
                if (pc?.Clip.FrameImagePath is { Length: > 0 } frameImagePath)
                {
                    customBmp = TryGetExternalImageBitmap(frameImagePath);
                    isReplaced = true;
                    tagText = isZh ? "已换" : "Ed";
                }
                else if (sl.SourceFrameIndex >= 0 &&
                    vm.CurrentDraft.ExternallyEditedFrames.TryGetValue(sl.SourceFrameIndex, out string? extFramePath) &&
                    !string.IsNullOrWhiteSpace(extFramePath))
                {
                    customBmp = TryGetExternalImageBitmap(extFramePath);
                    isReplaced = true;
                    tagText = isZh ? "已换" : "Ed";
                }
                else if (pc is { Clip.Kind: TimelineClipKind.ExternalImage })
                {
                    customBmp = TryGetExternalImageBitmap(pc.Value.Clip.AssetPath);
                    tagText = isZh ? "图" : "Img";
                }
                else if (pc is { Clip.Kind: TimelineClipKind.ExternalVideo })
                {
                    long localUs = Math.Max(0L, sl.TimelineStartUs - pc.Value.TimelineStartUs);
                    customBmp = TryGetOrRequestExternalVideoThumb(pc.Value.Clip.AssetPath, pc.Value.Clip.SourceStartUs + localUs, pc.Value.Clip.SourceDurationUs);
                    tagText = isZh ? "片" : "Vid";
                }

                if (customBmp != null)
                {
                    Rect srcRect = ComputeAspectFillSourceRect(customBmp, cardRect.Width, cardRect.Height);
                    ctx.DrawImage(customBmp, srcRect, cardRect);
                }
                else if (!isReplaced && pc?.Clip.Kind != TimelineClipKind.ExternalImage && pc?.Clip.Kind != TimelineClipKind.ExternalVideo)
                {
                    int srcIdx = pc is { Clip.Kind: TimelineClipKind.FreezeFrame }
                        ? Math.Clamp(pc.Value.Clip.FreezeSourceFrameIndex, 0, Math.Max(0, count - 1))
                        : sl.SourceFrameIndex;
                    if (pc is { Clip.Kind: TimelineClipKind.FreezeFrame })
                        tagText = isZh ? "定格" : "Frz";

                    using var lease = srcIdx >= 0
                        ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(srcIdx, out _, nearestFallbackDist)
                        : null;
                    if (lease != null)
                    {
                        Rect srcRect = ComputeAspectFillSourceRect(lease.Bitmap, cardRect.Width, cardRect.Height);
                        ctx.DrawImage(lease.Bitmap, srcRect, cardRect);
                    }
                    else
                    {
                        ctx.FillRectangle((s & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, cardRect);
                    }
                }
                else
                {
                    ctx.FillRectangle((s & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, cardRect);
                }

                if (isDropTarget)
                {
                    ctx.FillRectangle(dropTintBrush, cardRect);
                }
                else if (isSelected && !isPlayhead)
                {
                    ctx.FillRectangle(p.FrameSelectedTintBrush, cardRect);
                }
            }

            // 3. 卡片边框（拖放目标 / 选中 / 播放头 / 悬停 / 常态）
            IPen cardBorder = isDropTarget
                ? dropPen
                : (isSelected || isPlayhead)
                    ? p.ClipSelectedBorderPen
                    : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen);
            double inset = (isSelected || isPlayhead || isDropTarget) ? 1.0 : 0.5;
            ctx.DrawRectangle(
                null,
                cardBorder,
                new Rect(cardRect.X + inset, cardRect.Y + inset, cardRect.Width - inset * 2.0, cardRect.Height - inset * 2.0),
                6.0f,
                6.0f);

            // 4. 左上角状态角标（已替换 / 外部图片 / 定格）
            if (!string.IsNullOrEmpty(tagText))
            {
                FormattedText ftTag = GetOrCreateBadgeText(tagText, isDark, p.StaticClipBadgeFg);
                var tagRect = new Rect(cardRect.X + 4.0, cardRect.Y + 4.0, ftTag.Width + 8.0, 14.0);
                ctx.FillRectangle(isReplaced ? replacedBadgeBg : p.StaticClipBadgeBg, tagRect, 3.0f);
                ctx.DrawText(ftTag, new Point(tagRect.X + 4.0, tagRect.Y + (tagRect.Height - ftTag.Height) * 0.5));
            }

            // 5. 右上角封面星标（仅作当前封面被动指示，设封面统一走工具栏按钮）
            bool isCoverSlice = covMap is { } cover && cover.ClipIndex == sl.ClipIndex &&
                sl.TimelineStartUs <= cover.TimelineUs && cover.TimelineUs < sl.TimelineEndUs;
            if (isCoverSlice)
            {
                Point starCenter = new(cardRect.Right - 9.0, cardRect.Y + 9.0);
                ctx.DrawEllipse(p.CurrentPinFill, p.PinStrokePen, starCenter, 5.5, 5.5);
                using (ctx.PushTransform(Matrix.CreateScale(3.4, 3.4) * Matrix.CreateTranslation(starCenter.X, starCenter.Y)))
                {
                    ctx.DrawGeometry(vm.CoverFollowsFrame ? p.StarFill : null,
                        vm.CoverFollowsFrame ? null : new Pen(p.StarFill, .35), UnitFivePointStarGeometry);
                }
            }

            // The displayed time is the slice length, not the containing video clip.
            string durLabel = EditViewModel.FormatHold(sl.TimelineEndUs - sl.TimelineStartUs);
            var ftDur = GetOrCreateBadgeText(durLabel, isDark, p.StaticClipBadgeFg);
            double badgeW = ftDur.Width + 6;
            var durRect = new Rect(cardRect.Center.X - badgeW * .5, cardRect.Bottom - 15, badgeW, 14);
            ctx.FillRectangle(pc?.Clip.HasCustomTime == true ? replacedBadgeBg : p.StaticClipBadgeBg, durRect, 3);
            ctx.DrawText(ftDur, new Point(durRect.X + 3, durRect.Y + (14 - ftDur.Height) * .5));

            // 6. 卡片下方居中的清晰帧号
            string frameLabel = $"#{s + 1}";
            FormattedText ftNum = GetOrCreateRulerText(
                frameLabel,
                isDark,
                (isSelected || isPlayhead) ? accentBrush : p.RulerTextBrush);
            double labelX = cardRect.X + (cardRect.Width - ftNum.Width) * 0.5;
            double labelY = FrameGridBottom + 4.0;
            ctx.DrawText(ftNum, new Point(labelX, labelY));
            DrawFrameAudioPreview(ctx, vm, proj, cardRect.X, sl.TimelineStartUs, sl.TimelineEndUs, p);
        }

        Rect append = GetAppendFrameButtonRect(slices.Count);
        if (_viewportLeft < append.Right && _viewportLeft + _viewportWidth > append.X)
        {
            ctx.DrawRectangle(p.RulerBg, p.ClipIdleBorderPen, append, 4, 4);
            Point center = append.Center;
            ctx.DrawLine(p.PlayheadLinePen, new Point(center.X - 4, center.Y), new Point(center.X + 4, center.Y));
            ctx.DrawLine(p.PlayheadLinePen, new Point(center.X, center.Y - 4), new Point(center.X, center.Y + 4));
        }

        int boundary = _imageDropBoundary >= 0 ? _imageDropBoundary :
            _dragKind == CanvasDragKind.ReorderFrame && _reorderDraggingActive ? _reorderTargetIndex : -1;
        if (boundary >= 0)
        {
            double x = FrameBoundaryX(boundary, slices.Count);
            ctx.DrawLine(p.ReorderInsertPen, new Point(x, FrameGridTop - 3), new Point(x, FrameGridBottom + 3));
        }
    }

    private void DrawFrameAudioPreview(DrawingContext ctx, EditViewModel vm, TimelineProjection projection,
        double x, long startUs, long endUs, Palette palette)
    {
        if (projection.AudioClips.Count == 0) return;
        var peaks = vm.AudioWaveformPeaks;
        const double centerY = 101;
        ctx.DrawLine(palette.WaveformBaselinePen, new Point(x, centerY), new Point(x + FrameGridPitch, centerY));
        for (int pixel = 1; pixel < FrameGridPitch; pixel += 4)
        {
            long timelineUs = startUs + (long)((endUs - startUs) * pixel / FrameGridPitch);
            var audio = projection.FindAudioClipAt(timelineUs);
            if (audio is not { } segment || segment.Clip.IsSilenceSpacer) continue;
            bool muted = vm.DraftRemoveAudio || segment.Clip.IsMuted;
            double height = 1.5;
            if (string.IsNullOrEmpty(segment.Clip.AssetPath) && peaks.Count > 0)
            {
                long sourceUs = segment.Clip.SourceStartUs + timelineUs - segment.TimelineStartUs;
                int index = Math.Clamp((int)((double)sourceUs / Math.Max(1L, vm.TotalDurationUs) * peaks.Count), 0, peaks.Count - 1);
                height = Math.Max(height, Math.Clamp(peaks[index], 0f, 1f) * 16.0);
            }
            ctx.FillRectangle(muted ? palette.WaveformDimmed : palette.WaveformActive,
                new Rect(x + pixel, centerY - height / 2.0, 2.0, height));
        }
    }

    private static double FrameBoundaryX(int boundary, int frameCount) =>
        TrackHorizontalPadding + boundary * FrameGridPitch -
        (boundary == 0 ? 0 : boundary == frameCount ? FrameGridCardGap : FrameGridCardGap / 2.0);

    private static int GetFrameInsertionBoundary(double x, int frameCount) =>
        Math.Clamp((int)Math.Floor((x - TrackHorizontalPadding + FrameGridPitch / 2.0) / FrameGridPitch), 0, frameCount);

    private static Rect GetAppendFrameButtonRect(int frameCount) =>
        new(TrackHorizontalPadding + frameCount * FrameGridPitch + 4, FrameGridTop + (FrameGridCardSize - 24) / 2, 24, 24);

    private int GetImageDropFrame(Point point, int frameCount)
    {
        if (point.Y < FrameGridTop || point.Y > FrameGridBottom ||
            !HitTestFrameGridCard(point, frameCount, out int index)) return -1;
        Rect card = GetFrameGridCardRect(index);
        return point.X >= card.X + 12.0 && point.X <= card.Right - 12.0 ? index : -1;
    }

    private void DrawRulerLane(DrawingContext ctx, long effectiveTotalUs, bool isDark, Palette p)
    {
        double canvasW = GetCanvasWidth();
        double ppu = GetPixelsPerUs();
        ctx.FillRectangle(p.RulerBg, new Rect(0, 0, canvasW, RulerHeight));
        ctx.DrawLine(p.RulerBorderPen, new Point(0, RulerHeight - 0.5), new Point(canvasW, RulerHeight - 0.5));

        if (ppu <= 0.0) return;
        long rulerMaxUs = Math.Max(effectiveTotalUs, (long)Math.Ceiling((canvasW - TrackHorizontalPadding) / ppu));
        long majorStepUs = DesktopTimelineMath.ComputeRulerMajorStepUs(Math.Max(1L, effectiveTotalUs), Math.Max(1.0, effectiveTotalUs * ppu));
        long minorStepUs = Math.Max(1L, majorStepUs / 4L);
        double visLeft = Math.Max(0.0, _viewportLeft - 60.0);
        double visRight = _viewportLeft + _viewportWidth + 60.0;

        long startStepIdx = Math.Max(0L, (long)Math.Floor((visLeft - TrackHorizontalPadding) / (ppu * minorStepUs)));
        for (long stepIdx = startStepIdx; ; stepIdx++)
        {
            long t = stepIdx * minorStepUs;
            if (t > rulerMaxUs) break;

            double x = Math.Floor(TrackHorizontalPadding + t * ppu) + 0.5;
            if (x < visLeft) continue;
            if (x > visRight) break;

            if (stepIdx % 4 == 0)
            {
                ctx.DrawLine(p.RulerMajorTickPen, new Point(x, 14.0), new Point(x, RulerHeight - 1.0));
                double sec = t / 1_000_000.0;
                string label = majorStepUs < 100_000L
                    ? $"{sec.ToString("F2", CultureInfo.InvariantCulture)}s"
                    : $"{sec.ToString("F1", CultureInfo.InvariantCulture)}s";
                FormattedText ft = GetOrCreateRulerText(label, isDark, p.RulerTextBrush);
                double textX = Math.Min(canvasW - 34.0, x + 3.0);
                ctx.DrawText(ft, new Point(textX, 1.5));
            }
            else
            {
                ctx.DrawLine(p.RulerMinorTickPen, new Point(x, 18.0), new Point(x, RulerHeight - 1.0));
            }
        }
    }

    private bool TryGetAlignedLinkedAudio(TimelineProjection proj, ProjectedVideoClip vc, out ProjectedAudioClip linkedAudio)
    {
        linkedAudio = default;
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            if (pa.Clip.LinkedVideoClipId == vc.Clip.ClipId)
            {
                if (vc.TimelineStartUs == pa.TimelineStartUs && vc.TimelineEndUs == pa.TimelineEndUs)
                {
                    linkedAudio = pa;
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    private bool IsAudioAlignedWithLinkedVideo(TimelineProjection proj, ProjectedAudioClip pa)
    {
        if (!pa.Clip.LinkedVideoClipId.HasValue) return false;
        var vc = proj.FindVideoClip(pa.Clip.LinkedVideoClipId.Value);
        if (!vc.HasValue) return false;
        var groupAudio = GetJoinedGroupAudio(proj, vc.Value.Index);
        return groupAudio.Count > 0 || TryGetAlignedLinkedAudio(proj, vc.Value, out _);
    }

    private void GetVisualClipHorizontalBounds(
        Guid clipId,
        bool isAudio,
        long baseStartUs,
        long baseEndUs,
        double insetL,
        double insetR,
        EditViewModel vm,
        out double origL,
        out double origR,
        out double visL,
        out double visR,
        out bool isBeingTrimmed)
    {
        origL = EffectiveUsToCanvasX(baseStartUs) + insetL;
        origR = Math.Max(origL + 4.0, EffectiveUsToCanvasX(baseEndUs) - insetR);
        visL = origL;
        visR = origR;
        isBeingTrimmed = false;

        if (vm.LiveEdgeTrimVisual is { } trim)
        {
            double ppu = GetPixelsPerUs();
            bool match = (!isAudio && !trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (!isAudio && trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId) ||
                         (isAudio && trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (isAudio && !trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId);
            if (match)
            {
                isBeingTrimmed = true;
                double deltaPx = trim.AppliedDeltaUs * ppu;
                if (trim.IsStartEdge)
                {
                    if (trim.AppliedDeltaUs > 0L)
                    {
                        // 左边缘向内裁短：原地收缩留空，右侧纹丝不动，松手再替补
                        visL = Math.Min(origR - 4.0, origL + deltaPx);
                    }
                    else if (trim.AppliedDeltaUs < 0L)
                    {
                        // 左边缘向外拉回延长：左端锚定不撞前段，实时向右撑开
                        visL = origL;
                        visR = origR + (-deltaPx);
                    }
                }
                else
                {
                    // 右边缘向内裁短（deltaPx < 0）原地留空；向外延长（deltaPx > 0）实时向右撑开
                    visR = Math.Max(origL + 4.0, origR + deltaPx);
                }
            }
            else if (trim.ExtendDeltaUs > 0L && baseStartUs >= trim.OrigClipEndUs)
            {
                // 向外延长时，受影响轨道上位于其后的片段实时向右让位，避免重叠
                bool trackAffected = (!isAudio && (!trim.IsAudioPrimary || trim.LinkedCompanionClipId.HasValue)) ||
                                     (isAudio && (trim.IsAudioPrimary || trim.LinkedCompanionClipId.HasValue));
                if (trackAffected)
                {
                    double shiftPx = trim.ExtendDeltaUs * ppu;
                    visL += shiftPx;
                    visR += shiftPx;
                }
            }
        }
    }

    private void DrawTrimmedGapOverlay(DrawingContext ctx, double origL, double origR, double visL, double visR, double top, double height, Palette p)
    {
        // 左端向内裁切留空 [origL .. visL]
        if (visL > origL + 1.0)
        {
            var gap = new Rect(origL, top, visL - origL, height);
            ctx.FillRectangle(p.AudioMutedBg, gap, 4.0f);
            ctx.DrawRectangle(null, p.ClipIdleBorderPen, gap, 4.0f, 4.0f);
        }
        // 右端向内裁切留空 [visR .. origR]
        if (visR < origR - 1.0)
        {
            var gap = new Rect(visR, top, origR - visR, height);
            ctx.FillRectangle(p.AudioMutedBg, gap, 4.0f);
            ctx.DrawRectangle(null, p.ClipIdleBorderPen, gap, 4.0f, 4.0f);
        }
    }

    private long GetEffectiveVisualSourceStartUs(Guid clipId, bool isAudio, long baseSourceStartUs, EditViewModel vm)
    {
        if (vm.LiveEdgeTrimVisual is { } trim && trim.IsStartEdge)
        {
            bool match = (!isAudio && !trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (!isAudio && trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId) ||
                         (isAudio && trim.IsAudioPrimary && trim.ClipId == clipId) ||
                         (isAudio && !trim.IsAudioPrimary && trim.LinkedCompanionClipId == clipId);
            if (match)
                return Math.Max(0L, baseSourceStartUs + trim.AppliedDeltaUs);
        }
        return baseSourceStartUs;
    }

    private void DrawVideoClipCardContent(
        DrawingContext ctx,
        EditViewModel vm,
        ProjectedVideoClip pc,
        Rect clipRect,
        long[] pts,
        int count,
        double tileW,
        int nearestFallbackDist,
        bool isDark,
        Palette p,
        bool usePerFrameTileGrid,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> effectiveSlices,
        double clipOffsetX = 0.0,
        bool applyRoundedClip = true,
        bool showBadge = true)
    {
        bool isZh = LocalizationService.Instance.IsChineseUi;
        using (applyRoundedClip ? ctx.PushClip(new RoundedRect(clipRect, 5.0)) : ctx.PushClip(clipRect))
        {
            if (pc.Clip.DisplayImagePath is { Length: > 0 } imagePath)
            {
                Bitmap? extBmp = TryGetExternalImageBitmap(imagePath);
                DrawRepeatedThumbTiles(ctx, extBmp, clipRect, tileW, p);
                if (showBadge) DrawStaticClipBadge(ctx, clipRect, $"{(isZh ? "图片" : "Img")} {pc.DurationUs / 1_000_000.0:F1}s", isDark, p);
            }
            else if (pc.Clip.Kind == TimelineClipKind.ExternalVideo)
            {
                double ppu = GetPixelsPerUs();
                long effSrcStartUs = GetEffectiveVisualSourceStartUs(pc.Clip.ClipId, isAudio: false, pc.Clip.SourceStartUs, vm);
                double mediaOriginX = ppu > 0.0 ? clipRect.X - effSrcStartUs * ppu : clipRect.X;
                int tStart = (int)Math.Floor((clipRect.X - mediaOriginX) / tileW);
                int tEnd = (int)Math.Ceiling((clipRect.Right - mediaOriginX) / tileW);
                for (int t = tStart; t < tEnd; t++)
                {
                    double tx = mediaOriginX + t * tileW;
                    if (tx + tileW < _viewportLeft - 20.0 || tx > _viewportLeft + _viewportWidth + 20.0)
                        continue;
                    long srcUs = ppu > 0.0
                        ? Math.Clamp((long)Math.Round(((t + 0.5) * tileW) / ppu), 0L, Math.Max(0L, pc.Clip.SourceDurationUs))
                        : pc.Clip.SourceStartUs;
                    var dest = new Rect(tx, clipRect.Y, tileW + 0.5, clipRect.Height);
                    Bitmap? extThumb = TryGetOrRequestExternalVideoThumb(pc.Clip.AssetPath, srcUs, pc.Clip.SourceDurationUs);
                    if (extThumb != null)
                    {
                        Rect srcRect = ComputeAspectFillSourceRect(extThumb, dest.Width, dest.Height);
                        ctx.DrawImage(extThumb, srcRect, dest);
                    }
                    else
                    {
                        ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                    }
                }
                string name = !string.IsNullOrWhiteSpace(pc.Clip.AssetPath)
                    ? Path.GetFileNameWithoutExtension(pc.Clip.AssetPath)
                    : (isZh ? "外部视频" : "Ext Video");
                if (name.Length > 14) name = name[..14] + "…";
                if (showBadge) DrawStaticClipBadge(ctx, clipRect, $"{name} · {pc.DurationUs / 1_000_000.0:F1}s", isDark, p);
            }
            else if (pc.Clip.Kind == TimelineClipKind.FreezeFrame)
            {
                int fIdx = Math.Clamp(pc.Clip.FreezeSourceFrameIndex, 0, Math.Max(0, count - 1));
                using var lease = vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(fIdx, out _, nearestFallbackDist);
                DrawRepeatedThumbTiles(ctx, lease?.Bitmap, clipRect, tileW, p);
                if (showBadge) DrawStaticClipBadge(ctx, clipRect, $"{(isZh ? "定格" : "Freeze")} {pc.DurationUs / 1_000_000.0:F1}s", isDark, p);
            }
            else if (usePerFrameTileGrid && Math.Abs(clipOffsetX) < 0.01)
            {
                for (int s = 0; s < effectiveSlices.Count; s++)
                {
                    var sl = effectiveSlices[s];
                    if (sl.ClipIndex != pc.Index) continue;
                    double fl = EffectiveUsToCanvasX(sl.TimelineStartUs);
                    double fr = EffectiveUsToCanvasX(sl.TimelineEndUs);
                    if (fr < _viewportLeft - 24.0 || fl > _viewportLeft + _viewportWidth + 24.0)
                        continue;

                    double fw = Math.Max(1.0, fr - fl);
                    var dest = new Rect(fl, clipRect.Y, fw + 0.5, clipRect.Height);
                    Bitmap? replacedBmp = (sl.SourceFrameIndex >= 0 &&
                        vm.CurrentDraft.ExternallyEditedFrames.TryGetValue(sl.SourceFrameIndex, out string? extSlicePath) &&
                        !string.IsNullOrWhiteSpace(extSlicePath))
                        ? TryGetExternalImageBitmap(extSlicePath)
                        : null;
                    if (replacedBmp != null)
                    {
                        Rect srcRect = ComputeAspectFillSourceRect(replacedBmp, dest.Width, dest.Height);
                        ctx.DrawImage(replacedBmp, srcRect, dest);
                    }
                    else
                    {
                        using var lease = sl.SourceFrameIndex >= 0
                            ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(sl.SourceFrameIndex, out _, nearestFallbackDist)
                            : null;
                        if (lease != null)
                        {
                            Rect srcRect = ComputeAspectFillSourceRect(lease.Bitmap, dest.Width, dest.Height);
                            ctx.DrawImage(lease.Bitmap, srcRect, dest);
                        }
                        else
                        {
                            ctx.FillRectangle((s & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                        }
                    }

                    if (fl > clipRect.X + 1.0)
                    {
                        double sepX = Math.Floor(fl) + 0.5;
                        ctx.DrawLine(p.ClipIdleBorderPen, new Point(sepX, clipRect.Y), new Point(sepX, clipRect.Bottom));
                    }

                    if (fw >= 36.0 && sl.SourceFrameIndex >= 0)
                    {
                        string numText = $"#{sl.SourceFrameIndex + 1}";
                        FormattedText ft = GetOrCreateBadgeText(numText, isDark, p.StaticClipBadgeFg);
                        var badgeRect = new Rect(fl + 3.0, clipRect.Bottom - 15.0, ft.Width + 6.0, 12.0);
                        ctx.FillRectangle(p.StaticClipBadgeBg, badgeRect, 3.0f);
                        ctx.DrawText(ft, new Point(badgeRect.X + 3.0, badgeRect.Y + (badgeRect.Height - ft.Height) * 0.5));
                    }
                }
            }
            else
            {
                // 按源时间坐标系固定物理格宽 tileW 平铺：拖边裁切时缩略图纹丝不动，像拉窗帘一样裁剪/露出，零压缩感
                double ppu = GetPixelsPerUs();
                long effSrcStartUs = GetEffectiveVisualSourceStartUs(pc.Clip.ClipId, isAudio: false, pc.Clip.SourceStartUs, vm);
                double mediaOriginX = ppu > 0.0 ? clipRect.X - effSrcStartUs * ppu : clipRect.X;
                int tStart = (int)Math.Floor((clipRect.X - mediaOriginX) / tileW);
                int tEnd = (int)Math.Ceiling((clipRect.Right - mediaOriginX) / tileW);
                for (int t = tStart; t < tEnd; t++)
                {
                    double tx = mediaOriginX + t * tileW;
                    if (tx + tileW < _viewportLeft - 20.0 || tx > _viewportLeft + _viewportWidth + 20.0)
                        continue;

                    long srcUs = ppu > 0.0
                        ? Math.Clamp((long)Math.Round(((t + 0.5) * tileW) / ppu), 0L, Math.Max(0L, pc.Clip.SourceDurationUs))
                        : pc.Clip.SourceStartUs;
                    int repIdx = EditTimelineMetrics.FindNearestFrameIndex(pts, srcUs);
                    var dest = new Rect(tx, clipRect.Y, tileW + 0.5, clipRect.Height);
                    Bitmap? replacedTileBmp = (repIdx >= 0 &&
                        vm.CurrentDraft.ExternallyEditedFrames.TryGetValue(repIdx, out string? extTilePath) &&
                        !string.IsNullOrWhiteSpace(extTilePath))
                        ? TryGetExternalImageBitmap(extTilePath)
                        : null;
                    if (replacedTileBmp != null)
                    {
                        Rect srcRect = ComputeAspectFillSourceRect(replacedTileBmp, dest.Width, dest.Height);
                        ctx.DrawImage(replacedTileBmp, srcRect, dest);
                    }
                    else
                    {
                        using var lease = repIdx >= 0
                            ? vm.FrameCache.TryAcquireFilmstripBitmapOrNearest(repIdx, out _, nearestFallbackDist)
                            : null;
                        if (lease != null)
                        {
                            Rect srcRect = ComputeAspectFillSourceRect(lease.Bitmap, dest.Width, dest.Height);
                            ctx.DrawImage(lease.Bitmap, srcRect, dest);
                        }
                        else
                        {
                            ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
                        }
                    }
                }
            }
        }
    }

    private static (int First, int Last) GetVideoGroupBounds(TimelineProjection projection, int index)
    {
        Guid group = projection.VideoClips[index].Clip.LogicalClipId;
        int first = index;
        int last = index;
        while (first > 0 && projection.VideoClips[first - 1].Clip.LogicalClipId == group) first--;
        while (last < projection.VideoClips.Count - 1 && projection.VideoClips[last + 1].Clip.LogicalClipId == group) last++;
        return (first, last);
    }

    private static IReadOnlyList<ProjectedAudioClip> GetJoinedGroupAudio(TimelineProjection projection, int index)
    {
        var (first, last) = GetVideoGroupBounds(projection, index);
        if (first == last) return [];
        var ids = new HashSet<Guid>();
        for (int i = first; i <= last; i++) ids.Add(projection.VideoClips[i].Clip.ClipId);
        var joined = projection.AudioClips.Where(audio => audio.Clip.LinkedVideoClipId is Guid id && ids.Contains(id))
            .OrderBy(audio => audio.TimelineStartUs).ToArray();
        long next = projection.VideoClips[first].TimelineStartUs;
        foreach (var audio in joined)
        {
            if (audio.TimelineStartUs != next) return [];
            next = audio.TimelineEndUs;
        }
        return next == projection.VideoClips[last].TimelineEndUs ? joined : [];
    }

    private void DrawVideoClipsLane(DrawingContext ctx, EditViewModel vm, TimelineProjection proj, bool isDark, Palette p)
    {
        long[] pts = vm.GetCachedTimelineFrameStartUs();
        int count = vm.TimelineFrames.Count;
        double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
        double tileW = Math.Max(28.0, FilmstripHeight * tileAspect);
        int nearestFallbackDist = Math.Max(10, count / 4);
        double fps = vm.EffectiveTimelineFps;
        var effectiveSlices = proj.ComputeEffectiveFrameSlices(pts, vm.TotalDurationUs, fps);
        double avgFrameWidthPx = effectiveSlices.Count > 0 ? GetTrackWidth() / effectiveSlices.Count : 0.0;
        bool usePerFrameTileGrid = _displayMode == TimelineDisplayMode.FrameProportional || avgFrameWidthPx >= 30.0;

        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            var (first, last) = GetVideoGroupBounds(proj, i);
            if (last > first)
            {
                var tail = proj.VideoClips[last];
                var visual = vm.LiveEdgeTrimVisual;
                long visualStart = visual is { IsStartEdge: true } leftEdge && leftEdge.ClipId == pc.Clip.ClipId
                    ? leftEdge.PreviewEdgeTimelineUs : pc.TimelineStartUs;
                long visualEnd = visual is { IsStartEdge: false } rightEdge && rightEdge.ClipId == tail.Clip.ClipId
                    ? rightEdge.PreviewEdgeTimelineUs : tail.TimelineEndUs;
                double left = EffectiveUsToCanvasX(visualStart);
                double right = EffectiveUsToCanvasX(visualEnd);
                if (right >= _viewportLeft && left <= _viewportLeft + _viewportWidth && right > left)
                {
                    var linkedGroup = GetJoinedGroupAudio(proj, i);
                    bool hasSoundLane = linkedGroup.Count > 0 && linkedGroup.Any(audio => !audio.Clip.IsSilenceSpacer);
                    bool selected = vm.IsVideoClipSelected(pc.Clip.ClipId);
                    bool hovered = proj.FindVideoClip(_hoveredVideoClipId ?? Guid.Empty) is { } hoveredClip &&
                        hoveredClip.Index >= i && hoveredClip.Index <= last;
                    var groupRect = new Rect(left, FilmstripTop, right - left,
                        hasSoundLane ? WaveformBottom - FilmstripTop : FilmstripHeight);
                    using (ctx.PushClip(new RoundedRect(groupRect, 5.0)))
                    {
                        for (int member = i; member <= last; member++)
                        {
                            var piece = proj.VideoClips[member];
                            double start = EffectiveUsToCanvasX(piece.TimelineStartUs);
                            double end = EffectiveUsToCanvasX(piece.TimelineEndUs);
                            if (end <= Math.Max(left, _viewportLeft) || start >= Math.Min(right, _viewportLeft + _viewportWidth)) continue;
                            DrawVideoClipCardContent(ctx, vm, piece,
                                new Rect(start, FilmstripTop, end - start, FilmstripHeight), pts, count, tileW,
                                nearestFallbackDist, isDark, p, usePerFrameTileGrid, effectiveSlices, applyRoundedClip: false, showBadge: false);
                        }
                        bool isImageBatch = !hasSoundLane && Enumerable.Range(first, last - first + 1)
                            .All(index => proj.VideoClips[index].Clip.Kind == TimelineClipKind.ExternalImage);
                        if (isImageBatch)
                            DrawStaticClipBadge(ctx, groupRect,
                                LocalizationService.Instance.IsChineseUi ? "无声图片" : "Silent images", isDark, p);
                        if (hasSoundLane)
                        {
                            foreach (var audio in linkedGroup)
                            {
                                double start = EffectiveUsToCanvasX(audio.TimelineStartUs);
                                double end = EffectiveUsToCanvasX(audio.TimelineEndUs);
                                if (end <= _viewportLeft || start >= _viewportLeft + _viewportWidth) continue;
                                DrawAudioClipCardContent(ctx, vm, audio,
                                    new Rect(start, FilmstripBottom, end - start, WaveformBottom - FilmstripBottom),
                                    vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs), isDark, p, applyRoundedClip: false);
                            }
                            if (groupRect.Width >= 24)
                                DrawChainLinkBadge(ctx, left + 4, FilmstripBottom + 3, p);
                        }
                    }
                    ctx.DrawRectangle(null, selected ? p.ClipSelectedBorderPen : hovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen,
                        groupRect, 5, 5);
                    if ((selected || hovered) && groupRect.Width >= 22)
                    {
                        if (hasSoundLane) DrawUnifiedLinkedEdgeHandles(ctx, groupRect, selected, p);
                        else DrawClipEdgeHandles(ctx, groupRect, selected, p);
                    }
                }
                i = last;
                continue;
            }

            double insetL = i > 0 ? 1.0 : 0.0;
            double insetR = i < proj.VideoClips.Count - 1 ? 1.0 : 0.0;
            GetVisualClipHorizontalBounds(
                pc.Clip.ClipId, isAudio: false, pc.TimelineStartUs, pc.TimelineEndUs, insetL, insetR, vm,
                out double origL, out double origR, out double clipL, out double clipR, out bool isBeingTrimmed);

            if (Math.Max(origR, clipR) < _viewportLeft - 40.0 || Math.Min(origL, clipL) > _viewportLeft + _viewportWidth + 40.0)
                continue;

            ProjectedAudioClip linkedAudio = default;
            bool hasUnifiedLinkedAudio = TryGetAlignedLinkedAudio(proj, pc, out linkedAudio);

            if (hasUnifiedLinkedAudio)
            {
                if (isBeingTrimmed)
                    DrawTrimmedGapOverlay(ctx, origL, origR, clipL, clipR, FilmstripTop, WaveformBottom - FilmstripTop, p);

                var unifiedRect = new Rect(clipL, FilmstripTop, Math.Max(4.0, clipR - clipL), WaveformBottom - FilmstripTop);
                var videoSubRect = new Rect(clipL, FilmstripTop, unifiedRect.Width, FilmstripHeight);
                var audioSubRect = new Rect(clipL, FilmstripBottom, unifiedRect.Width, WaveformBottom - FilmstripBottom);

                bool isSelected = vm.IsVideoClipSelected(pc.Clip.ClipId) || vm.IsAudioClipSelected(linkedAudio.Clip.ClipId);
                bool isHovered = _hoveredVideoClipId == pc.Clip.ClipId || _hoveredAudioClipId == linkedAudio.Clip.ClipId;
                bool isBeingReordered = _dragKind == CanvasDragKind.ReorderVideoClip && _reorderDraggingActive && _dragClipId == pc.Clip.ClipId;

                using (isBeingReordered ? ctx.PushOpacity(0.28) : default)
                using (ctx.PushClip(new RoundedRect(unifiedRect, 5.0)))
                {
                    DrawVideoClipCardContent(
                        ctx, vm, pc, videoSubRect, pts, count, tileW, nearestFallbackDist,
                        isDark, p, usePerFrameTileGrid && !isBeingTrimmed, effectiveSlices,
                        applyRoundedClip: false);
                    DrawAudioClipCardContent(
                        ctx, vm, linkedAudio, audioSubRect, vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs),
                        isDark, p, applyRoundedClip: false);

                    double splitY = Math.Floor(FilmstripBottom) + 0.5;
                    ctx.DrawLine(p.ClipIdleBorderPen, new Point(unifiedRect.X, splitY), new Point(unifiedRect.Right, splitY));

                    if (unifiedRect.Width >= 24.0)
                        DrawChainLinkBadge(ctx, unifiedRect.X + 4.0, FilmstripBottom + 3.0, p);
                }

                IPen unifiedBorder = isSelected ? p.ClipSelectedBorderPen : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen);
                ctx.DrawRectangle(null, unifiedBorder,
                    new Rect(unifiedRect.X + 0.75, unifiedRect.Y + 0.75, Math.Max(2.0, unifiedRect.Width - 1.5), unifiedRect.Height - 1.5),
                    5.0f, 5.0f);

                if ((isSelected || isHovered) && unifiedRect.Width >= 22.0)
                    DrawUnifiedLinkedEdgeHandles(ctx, unifiedRect, isSelected, p);

                bool activeStart =
                    (_dragKind == CanvasDragKind.TrimVideoStart && _dragClipId == pc.Clip.ClipId) ||
                    (_dragKind == CanvasDragKind.TrimAudioStart && _dragClipId == linkedAudio.Clip.ClipId) ||
                    (_dragKind == CanvasDragKind.None && _hoveredEdgeIsStart &&
                     ((!_hoveredEdgeIsAudio && _hoveredEdgeClipId == pc.Clip.ClipId) ||
                      (_hoveredEdgeIsAudio && _hoveredEdgeClipId == linkedAudio.Clip.ClipId)));
                bool activeEnd =
                    (_dragKind == CanvasDragKind.TrimVideoEnd && _dragClipId == pc.Clip.ClipId) ||
                    (_dragKind == CanvasDragKind.TrimAudioEnd && _dragClipId == linkedAudio.Clip.ClipId) ||
                    (_dragKind == CanvasDragKind.None && !_hoveredEdgeIsStart &&
                     ((!_hoveredEdgeIsAudio && _hoveredEdgeClipId == pc.Clip.ClipId) ||
                      (_hoveredEdgeIsAudio && _hoveredEdgeClipId == linkedAudio.Clip.ClipId)));
                if (activeStart) DrawDirectionalTrimBracket(ctx, unifiedRect, isStartEdge: true, p);
                if (activeEnd) DrawDirectionalTrimBracket(ctx, unifiedRect, isStartEdge: false, p);
                continue;
            }

            if (isBeingTrimmed)
                DrawTrimmedGapOverlay(ctx, origL, origR, clipL, clipR, FilmstripTop, FilmstripHeight, p);

            var clipRect = new Rect(clipL, FilmstripTop, Math.Max(4.0, clipR - clipL), FilmstripHeight);
            bool isSelectedSolo = vm.IsVideoClipSelected(pc.Clip.ClipId);
            bool isHoveredSolo = _hoveredVideoClipId == pc.Clip.ClipId;
            bool isBeingReorderedSolo = _dragKind == CanvasDragKind.ReorderVideoClip && _reorderDraggingActive && _dragClipId == pc.Clip.ClipId;

            using (isBeingReorderedSolo ? ctx.PushOpacity(0.28) : default)
            {
                DrawVideoClipCardContent(
                    ctx, vm, pc, clipRect, pts, count, tileW, nearestFallbackDist,
                    isDark, p, usePerFrameTileGrid && !isBeingTrimmed, effectiveSlices);
            }

            IPen borderPen = isSelectedSolo ? p.ClipSelectedBorderPen : (isHoveredSolo ? p.ClipHoverBorderPen : p.ClipIdleBorderPen);
            ctx.DrawRectangle(null, borderPen, new Rect(clipRect.X + 0.75, clipRect.Y + 0.75, Math.Max(2.0, clipRect.Width - 1.5), clipRect.Height - 1.5), 5.0f, 5.0f);

            if ((isSelectedSolo || isHoveredSolo) && clipRect.Width >= 22.0)
                DrawClipEdgeHandles(ctx, clipRect, isSelectedSolo, p);

            bool activeEdgeStart = (_dragKind == CanvasDragKind.TrimVideoStart && _dragClipId == pc.Clip.ClipId) ||
                                   (_dragKind == CanvasDragKind.None && !_hoveredEdgeIsAudio && _hoveredEdgeClipId == pc.Clip.ClipId && _hoveredEdgeIsStart);
            bool activeEdgeEnd = (_dragKind == CanvasDragKind.TrimVideoEnd && _dragClipId == pc.Clip.ClipId) ||
                                 (_dragKind == CanvasDragKind.None && !_hoveredEdgeIsAudio && _hoveredEdgeClipId == pc.Clip.ClipId && !_hoveredEdgeIsStart);
            if (activeEdgeStart) DrawDirectionalTrimBracket(ctx, clipRect, isStartEdge: true, p);
            if (activeEdgeEnd) DrawDirectionalTrimBracket(ctx, clipRect, isStartEdge: false, p);
        }
    }

    private void DrawAudioClipCardContent(
        DrawingContext ctx,
        EditViewModel vm,
        ProjectedAudioClip pa,
        Rect aRect,
        IReadOnlyList<float> peaks,
        long srcTotalUs,
        bool isDark,
        Palette p,
        bool applyRoundedClip = true)
    {
        bool isZh = LocalizationService.Instance.IsChineseUi;
        double aL = aRect.X;
        double aR = aRect.Right;
        double baseY = aRect.Bottom - 3.5;
        double maxBarH = aRect.Height - 7.5;
        const double barW = 2.5;
        const double barPitch = 4.0;
        bool clipMuted = vm.DraftRemoveAudio || pa.Clip.IsMuted || pa.Clip.IsSilenceSpacer;

        using (applyRoundedClip ? ctx.PushClip(new RoundedRect(aRect, 4.0)) : ctx.PushClip(aRect))
        {
            ctx.FillRectangle(clipMuted ? p.AudioMutedBg : p.AudioTrackBg, aRect);
            double midY = Math.Floor(aRect.Y + aRect.Height * 0.5) + 0.5;
            ctx.DrawLine(p.AudioGridLinePen, new Point(aL, midY), new Point(aR, midY));
            ctx.DrawLine(p.WaveformBaselinePen, new Point(aL, Math.Floor(baseY) + 0.5), new Point(aR, Math.Floor(baseY) + 0.5));

            if (clipMuted || peaks.Count == 0)
            {
                if (aRect.Width >= 34.0)
                {
                    string tag = pa.Clip.IsSilenceSpacer ? (isZh ? "静音段" : "Silent") : (isZh ? "已静音" : "Muted");
                    FormattedText ft = GetOrCreateBadgeText(tag, isDark, p.AudioEmptyTextBrush);
                    ctx.DrawText(ft, new Point(aRect.X + (aRect.Width - ft.Width) * 0.5, aRect.Y + (aRect.Height - ft.Height) * 0.5));
                }
            }
            else
            {
                // 按源时间坐标系固定物理柱距 barPitch 渲染声波：拖边裁切时波形纹丝不动，彻底消除挤压变形感
                double ppu = GetPixelsPerUs();
                double volMult = Math.Clamp((vm.DraftVolumePercent / 100.0) * (pa.Clip.VolumePercent / 100.0), 0.0, 2.0);
                long effSrcStartUs = GetEffectiveVisualSourceStartUs(pa.Clip.ClipId, isAudio: true, pa.Clip.SourceStartUs, vm);
                double mediaOriginX = ppu > 0.0 ? aRect.X - effSrcStartUs * ppu : aRect.X;
                double innerL = aL + 1.5;
                double innerR = aR - 1.5;
                if (ppu > 0.0 && innerR > innerL)
                {
                    int colStart = (int)Math.Floor((innerL - mediaOriginX) / barPitch);
                    int colEnd = (int)Math.Ceiling((innerR - mediaOriginX) / barPitch);
                    for (int col = colStart; col < colEnd; col++)
                    {
                        double bx = mediaOriginX + col * barPitch;
                        if (bx + barW < innerL || bx > innerR)
                            continue;
                        if (bx + barW < _viewportLeft - 8.0 || bx > _viewportLeft + _viewportWidth + 8.0)
                            continue;

                        double t0Us = (col * barPitch) / ppu;
                        double t1Us = ((col + 1) * barPitch) / ppu;
                        double u0 = Math.Clamp(t0Us / srcTotalUs, 0.0, 1.0);
                        double u1 = Math.Clamp(t1Us / srcTotalUs, u0, 1.0);
                        double peak = SampleSpectrumPeak(peaks, u0, u1);
                        double level = Math.Clamp(peak * volMult, 0.0, 1.0);
                        double barH = Math.Clamp(2.0 + level * (maxBarH - 2.0), 2.0, maxBarH);
                        double barTop = baseY - barH;
                        ctx.FillRectangle(p.WaveformActive, new Rect(bx, barTop, barW, barH), 1.0f);
                        if (barH >= 6.0)
                        {
                            IBrush capBrush = level >= 0.92 ? p.WaveformClipAccent : p.WaveformPeakCap;
                            ctx.FillRectangle(capBrush, new Rect(bx, barTop, barW, 1.5), 0.75f);
                        }
                    }
                }
            }
        }
    }

    private void DrawAudioClipsLane(DrawingContext ctx, EditViewModel vm, TimelineProjection proj, bool isDark, Palette p)
    {
        bool isZh = LocalizationService.Instance.IsChineseUi;
        double trackW = GetTrackWidth();
        var fullAudioRect = new Rect(TrackHorizontalPadding, WaveformTop, trackW, WaveformHeight);

        if (proj.AudioClips.Count == 0)
        {
            ctx.FillRectangle(p.AudioTrackBg, fullAudioRect, 4.0f);
            string emptyLabel = !vm.HasAudioTrack ? (isZh ? "无音轨" : "No audio") : (isZh ? "已移除音频" : "Audio removed");
            FormattedText ft = GetOrCreateRulerText(emptyLabel, isDark, p.AudioEmptyTextBrush);
            double visCenterX = Math.Clamp(_viewportLeft + _viewportWidth * 0.5, TrackHorizontalPadding + 24.0, Math.Max(TrackHorizontalPadding + 24.0, TrackHorizontalPadding + trackW - 24.0));
            ctx.DrawText(ft, new Point(visCenterX - ft.Width * 0.5, WaveformTop + (WaveformHeight - ft.Height) * 0.5));
            return;
        }

        IReadOnlyList<float> peaks = vm.AudioWaveformPeaks;
        long srcTotalUs = Math.Max(1L, vm.TotalDurationUs);
        double visualVideoEndX = GetVisualVideoTrackEndX(proj, vm);

        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            // 已与视频段合体渲染为一体大卡片的音频段无需重复绘制
            if (IsAudioAlignedWithLinkedVideo(proj, pa))
                continue;

            double insetL = i > 0 ? 1.0 : 0.0;
            double insetR = i < proj.AudioClips.Count - 1 ? 1.0 : 0.0;
            GetVisualClipHorizontalBounds(
                pa.Clip.ClipId, isAudio: true, pa.TimelineStartUs, pa.TimelineEndUs, insetL, insetR, vm,
                out double origL, out double origR, out double aL, out double aR, out bool isBeingTrimmed);

            if (Math.Max(origR, aR) < _viewportLeft - 40.0 || Math.Min(origL, aL) > _viewportLeft + _viewportWidth + 40.0)
                continue;

            if (isBeingTrimmed)
                DrawTrimmedGapOverlay(ctx, origL, origR, aL, aR, WaveformTop, WaveformHeight, p);

            var aRect = new Rect(aL, WaveformTop, Math.Max(4.0, aR - aL), WaveformHeight);
            bool isSelected = vm.IsAudioClipSelected(pa.Clip.ClipId);
            bool isLinkedHighlight = !isSelected && vm.IsAudioLinked && pa.Clip.LinkedVideoClipId.HasValue && vm.IsVideoClipSelected(pa.Clip.LinkedVideoClipId.Value);
            bool isHovered = _hoveredAudioClipId == pa.Clip.ClipId;
            bool isBeingReordered =
                (_dragKind == CanvasDragKind.ReorderAudioClip && _reorderDraggingActive && _dragClipId == pa.Clip.ClipId) ||
                (_dragKind == CanvasDragKind.ReorderVideoClip && _reorderDraggingActive && vm.IsAudioLinked && pa.Clip.LinkedVideoClipId == _dragClipId);

            using (isBeingReordered ? ctx.PushOpacity(0.28) : default)
            {
                DrawAudioClipCardContent(ctx, vm, pa, aRect, peaks, srcTotalUs, isDark, p);
                if (aRect.Right > visualVideoEndX + 1.0)
                    DrawUnplayedAudioTailOverlay(ctx, aRect, visualVideoEndX, isDark, p);
            }

            IPen borderPen = isSelected
                ? p.ClipSelectedBorderPen
                : (isLinkedHighlight ? p.LinkedAudioBorderPen : (isHovered ? p.ClipHoverBorderPen : p.ClipIdleBorderPen));
            ctx.DrawRectangle(null, borderPen, new Rect(aRect.X + 0.75, aRect.Y + 0.75, Math.Max(2.0, aRect.Width - 1.5), aRect.Height - 1.5), 4.0f, 4.0f);

            if ((isSelected || isHovered) && aRect.Width >= 20.0)
                DrawClipEdgeHandles(ctx, aRect, isSelected, p);

            bool activeAudioStart = (_dragKind == CanvasDragKind.TrimAudioStart && _dragClipId == pa.Clip.ClipId) ||
                                    (_dragKind == CanvasDragKind.None && _hoveredEdgeIsAudio && _hoveredEdgeClipId == pa.Clip.ClipId && _hoveredEdgeIsStart);
            bool activeAudioEnd = (_dragKind == CanvasDragKind.TrimAudioEnd && _dragClipId == pa.Clip.ClipId) ||
                                  (_dragKind == CanvasDragKind.None && _hoveredEdgeIsAudio && _hoveredEdgeClipId == pa.Clip.ClipId && !_hoveredEdgeIsStart);
            if (activeAudioStart) DrawDirectionalTrimBracket(ctx, aRect, isStartEdge: true, p);
            if (activeAudioEnd) DrawDirectionalTrimBracket(ctx, aRect, isStartEdge: false, p);

            if (pa.Clip.LinkedVideoClipId.HasValue && aRect.Width >= 24.0)
            {
                DrawChainLinkBadge(ctx, aRect.X + 4.0, aRect.Y + 3.0, p);
            }
        }
    }

    private double GetVisualVideoTrackEndX(TimelineProjection proj, EditViewModel vm)
    {
        if (proj.VideoClips.Count == 0)
            return TrackHorizontalPadding;
        double maxR = TrackHorizontalPadding;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var vc = proj.VideoClips[i];
            double insetL = i > 0 ? 1.0 : 0.0;
            double insetR = i < proj.VideoClips.Count - 1 ? 1.0 : 0.0;
            GetVisualClipHorizontalBounds(
                vc.Clip.ClipId, isAudio: false, vc.TimelineStartUs, vc.TimelineEndUs, insetL, insetR, vm,
                out _, out _, out _, out double visR, out _);
            if (visR > maxR) maxR = visR;
        }
        return maxR;
    }

    /// <summary>
    /// 当音频段超出视频总时长时，对超出部分叠绘灰色半透明遮罩 + 45° 斜线阴影 + 画面终点分界线，直观标示播放时不会播到的尾部。
    /// </summary>
    private void DrawUnplayedAudioTailOverlay(DrawingContext ctx, Rect aRect, double videoEndX, bool isDark, Palette p)
    {
        double tailL = Math.Max(aRect.X, videoEndX);
        double tailW = aRect.Right - tailL;
        if (tailW <= 1.0) return;

        var tailRect = new Rect(tailL, aRect.Y, tailW, aRect.Height);
        using (ctx.PushClip(new RoundedRect(aRect, 4.0)))
        using (ctx.PushClip(tailRect))
        {
            // 1. 灰色半透明压暗层
            IBrush veilBrush = isDark
                ? new SolidColorBrush(Color.FromArgb(155, 16, 18, 22))
                : new SolidColorBrush(Color.FromArgb(145, 210, 214, 222));
            ctx.FillRectangle(veilBrush, tailRect);

            // 2. 45° 细斜线阴影纹理
            IPen hatchPen = new Pen(
                isDark
                    ? new SolidColorBrush(Color.FromArgb(65, 226, 232, 240))
                    : new SolidColorBrush(Color.FromArgb(75, 71, 85, 105)),
                1.0);
            const double spacing = 7.0;
            double h = tailRect.Height;
            for (double x = tailRect.X - h; x < tailRect.Right + h; x += spacing)
            {
                ctx.DrawLine(hatchPen, new Point(x, tailRect.Bottom), new Point(x + h, tailRect.Y));
            }

            // 3. 若音频段跨过视频终点，在切点绘制清晰虚线分界线
            if (videoEndX > aRect.X + 1.0 && videoEndX < aRect.Right - 1.0)
            {
                double cutX = Math.Floor(videoEndX) + 0.5;
                var cutPen = new Pen(
                    isDark
                        ? new SolidColorBrush(Color.FromArgb(175, 148, 163, 184))
                        : new SolidColorBrush(Color.FromArgb(190, 100, 116, 139)),
                    1.2,
                    new DashStyle(new[] { 3.0, 2.0 }, 0.0));
                ctx.DrawLine(cutPen, new Point(cutX, aRect.Y), new Point(cutX, aRect.Bottom));
            }

            // 4. 宽度充足时居中显示柔和说明胶囊
            if (tailW >= 54.0)
            {
                bool isZh = LocalizationService.Instance.IsChineseUi;
                string label = isZh ? "超出画面" : "Past video";
                FormattedText ft = GetOrCreateBadgeText(label, isDark, p.AudioEmptyTextBrush);
                double pillW = ft.Width + 10.0;
                double pillH = 14.0;
                var pill = new Rect(
                    tailRect.X + (tailW - pillW) * 0.5,
                    tailRect.Y + (tailRect.Height - pillH) * 0.5,
                    pillW, pillH);
                IBrush pillBg = isDark
                    ? new SolidColorBrush(Color.FromArgb(185, 24, 27, 34))
                    : new SolidColorBrush(Color.FromArgb(200, 241, 245, 249));
                ctx.FillRectangle(pillBg, pill, 3.0f);
                ctx.DrawText(ft, new Point(pill.X + 5.0, pill.Y + (pillH - ft.Height) * 0.5));
            }
        }
    }

    private static void DrawUnifiedLinkedEdgeHandles(DrawingContext ctx, Rect unifiedRect, bool isSelected, Palette p)
    {
        double hW = isSelected ? 5.5 : 3.5;
        double hH = Math.Max(18.0, unifiedRect.Height - 12.0);
        double hy = unifiedRect.Y + (unifiedRect.Height - hH) * 0.5;

        var leftRect = new Rect(unifiedRect.X + 1.5, hy, hW, hH);
        var rightRect = new Rect(unifiedRect.Right - 1.5 - hW, hy, hW, hH);
        ctx.FillRectangle(p.ClipHandleBrush, leftRect, 2.5f);
        ctx.FillRectangle(p.ClipHandleBrush, rightRect, 2.5f);

        if (isSelected)
        {
            double gxL = leftRect.X + leftRect.Width * 0.5;
            double gxR = rightRect.X + rightRect.Width * 0.5;
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxL, hy + 12.0), new Point(gxL, hy + hH - 12.0));
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxR, hy + 12.0), new Point(gxR, hy + hH - 12.0));
        }
    }

    /// <summary>
    /// 拖拽片段换序时，完整渲染真实尺寸与真实缩略图/波形的浮动片段 + 插入指示线。
    /// </summary>
    private void DrawFloatingReorderClip(DrawingContext ctx, EditViewModel vm, TimelineProjection proj, bool isDark, Palette p)
    {
        if (!_reorderDraggingActive || _reorderTargetIndex < 0)
            return;

        if (_dragKind == CanvasDragKind.ReorderVideoClip)
        {
            var dragVc = proj.FindVideoClip(_dragClipId);
            if (!dragVc.HasValue) return;

            var (first, last) = GetVideoGroupBounds(proj, dragVc.Value.Index);
            if (last > first)
            {
                long groupStart = proj.VideoClips[first].TimelineStartUs;
                double originalX = EffectiveUsToCanvasX(groupStart);
                double shift = _dragCurrentCanvasX - _dragGrabOffsetX
                    - EffectiveUsToCanvasX(dragVc.Value.TimelineStartUs);
                double left = originalX + shift;
                double right = EffectiveUsToCanvasX(proj.VideoClips[last].TimelineEndUs) + shift;
                var audios = GetJoinedGroupAudio(proj, first);
                bool drawAudio = audios.Any(audio => !audio.Clip.IsSilenceSpacer);
                var ghost = new Rect(left, FilmstripTop - 2, Math.Max(1, right - left),
                    drawAudio ? WaveformBottom - FilmstripTop : FilmstripHeight);
                long[] nativePts = vm.GetCachedTimelineFrameStartUs();
                int frameCount = vm.TimelineFrames.Count;
                double tile = Math.Max(28, FilmstripHeight * Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2));
                using (ctx.PushClip(new RoundedRect(ghost, 5)))
                {
                    for (int i = first; i <= last; i++)
                    {
                        var piece = proj.VideoClips[i];
                        double l = EffectiveUsToCanvasX(piece.TimelineStartUs);
                        double r = EffectiveUsToCanvasX(piece.TimelineEndUs);
                        DrawVideoClipCardContent(ctx, vm, piece, new Rect(l + shift, ghost.Y, r - l, FilmstripHeight),
                            nativePts, frameCount, tile, Math.Max(10, frameCount / 4), isDark, p,
                            false, [], clipOffsetX: shift, applyRoundedClip: false, showBadge: false);
                    }
                    if (drawAudio)
                    {
                        foreach (var audio in audios)
                        {
                            double l = EffectiveUsToCanvasX(audio.TimelineStartUs);
                            double r = EffectiveUsToCanvasX(audio.TimelineEndUs);
                            DrawAudioClipCardContent(ctx, vm, audio,
                                new Rect(l + shift, FilmstripBottom - 2, r - l, WaveformBottom - FilmstripBottom),
                                vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs), isDark, p, applyRoundedClip: false);
                        }
                    }
                }
                ctx.DrawRectangle(null, p.ClipSelectedBorderPen, ghost, 5, 5);
                long boundary = _reorderTargetIndex >= proj.VideoClips.Count
                    ? proj.EffectiveVideoDurationUs : proj.VideoClips[_reorderTargetIndex].TimelineStartUs;
                double x = EffectiveUsToCanvasX(boundary);
                ctx.DrawLine(p.ReorderInsertPen, new Point(x, FilmstripTop - 4),
                    new Point(x, (drawAudio ? WaveformBottom : FilmstripBottom) + 4));
                return;
            }

            double origL = EffectiveUsToCanvasX(dragVc.Value.TimelineStartUs);
            double origR = EffectiveUsToCanvasX(dragVc.Value.TimelineEndUs);
            double fullW = Math.Max(16.0, origR - origL);
            double floatL = _dragCurrentCanvasX - _dragGrabOffsetX;

            long[] pts = vm.GetCachedTimelineFrameStartUs();
            int count = vm.TimelineFrames.Count;
            double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
            double tileW = Math.Max(28.0, FilmstripHeight * tileAspect);
            int nearestFallbackDist = Math.Max(10, count / 4);
            var emptySlices = Array.Empty<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)>();

            ProjectedAudioClip linkedA = default;
            bool hasLinkedAudio = vm.IsAudioLinked &&
                                  vm.HasAudioTrack &&
                                  vm.FrameCache.WaveformState != TimelineWaveformState.NoAudio &&
                                  TryGetAlignedLinkedAudio(proj, dragVc.Value, out linkedA);

            if (hasLinkedAudio)
            {
                var floatUnifiedRect = new Rect(floatL, FilmstripTop - 2.0, fullW, WaveformBottom - FilmstripTop);
                var floatVSub = new Rect(floatL, FilmstripTop - 2.0, fullW, FilmstripHeight);
                var floatASub = new Rect(floatL, FilmstripBottom - 2.0, fullW, WaveformBottom - FilmstripBottom);

                using (ctx.PushOpacity(0.94))
                {
                    ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(95, 0, 0, 0)),
                        new Rect(floatUnifiedRect.X + 2.0, floatUnifiedRect.Y + 3.0, floatUnifiedRect.Width, floatUnifiedRect.Height), 5.0f);
                    using (ctx.PushClip(new RoundedRect(floatUnifiedRect, 5.0)))
                    {
                        DrawVideoClipCardContent(
                            ctx, vm, dragVc.Value, floatVSub, pts, count, tileW, nearestFallbackDist,
                            isDark, p, usePerFrameTileGrid: false, emptySlices, clipOffsetX: floatL - origL, applyRoundedClip: false);
                        DrawAudioClipCardContent(
                            ctx, vm, linkedA, floatASub, vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs),
                            isDark, p, applyRoundedClip: false);
                        double splitY = Math.Floor(FilmstripBottom - 2.0) + 0.5;
                        ctx.DrawLine(p.ClipIdleBorderPen, new Point(floatUnifiedRect.X, splitY), new Point(floatUnifiedRect.Right, splitY));
                    }
                    ctx.DrawRectangle(null, p.ClipSelectedBorderPen, floatUnifiedRect, 5.0f, 5.0f);
                }
            }
            else
            {
                var floatVRect = new Rect(floatL, FilmstripTop - 2.0, fullW, FilmstripHeight);
                using (ctx.PushOpacity(0.94))
                {
                    ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
                        new Rect(floatVRect.X + 2.0, floatVRect.Y + 3.0, floatVRect.Width, floatVRect.Height), 5.0f);
                    DrawVideoClipCardContent(
                        ctx, vm, dragVc.Value, floatVRect, pts, count, tileW, nearestFallbackDist,
                        isDark, p, usePerFrameTileGrid: false, emptySlices, clipOffsetX: floatL - origL);
                    ctx.DrawRectangle(null, p.ClipSelectedBorderPen, floatVRect, 5.0f, 5.0f);
                }
            }

            double insertX = _reorderTargetIndex >= proj.VideoClips.Count
                ? EffectiveUsToCanvasX(proj.EffectiveVideoDurationUs)
                : EffectiveUsToCanvasX(proj.VideoClips[_reorderTargetIndex].TimelineStartUs);
            insertX = Math.Floor(insertX) + 0.5;
            double insertBottom = hasLinkedAudio ? WaveformBottom + 4.0 : FilmstripBottom + 4.0;
            ctx.DrawLine(p.ReorderInsertPen, new Point(insertX, FilmstripTop - 4.0), new Point(insertX, insertBottom));
        }
        else if (_dragKind == CanvasDragKind.ReorderAudioClip)
        {
            var dragAc = proj.FindAudioClip(_dragClipId);
            if (!dragAc.HasValue) return;

            double origL = EffectiveUsToCanvasX(dragAc.Value.TimelineStartUs);
            double origR = EffectiveUsToCanvasX(dragAc.Value.TimelineEndUs);
            double fullW = Math.Max(16.0, origR - origL);
            double floatL = _dragCurrentCanvasX - _dragGrabOffsetX;

            var floatARect = new Rect(floatL, WaveformTop - 2.0, fullW, WaveformHeight);
            using (ctx.PushOpacity(0.92))
            {
                ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(80, 0, 0, 0)),
                    new Rect(floatARect.X + 2.0, floatARect.Y + 3.0, floatARect.Width, floatARect.Height), 4.0f);
                DrawAudioClipCardContent(ctx, vm, dragAc.Value, floatARect, vm.AudioWaveformPeaks, Math.Max(1L, vm.TotalDurationUs), isDark, p);
                ctx.DrawRectangle(null, p.ClipSelectedBorderPen, floatARect, 4.0f, 4.0f);
            }

            double insertX = _reorderTargetIndex == _dragOrigClipIndex || _reorderTargetIndex == _dragOrigClipIndex + 1
                ? Math.Max(TrackHorizontalPadding, floatL)
                : _reorderTargetIndex >= proj.AudioClips.Count
                ? EffectiveUsToCanvasX(proj.EffectiveAudioDurationUs)
                : EffectiveUsToCanvasX(proj.AudioClips[_reorderTargetIndex].TimelineStartUs);
            insertX = Math.Floor(insertX) + 0.5;
            ctx.DrawLine(p.ReorderInsertPen, new Point(insertX, WaveformTop - 3.0), new Point(insertX, WaveformBottom + 3.0));
        }
    }

    private static void DrawDirectionalTrimBracket(DrawingContext ctx, Rect rect, bool isStartEdge, Palette p)
    {
        const double armW = 7.0;
        const double thick = 2.5;
        IBrush brush = p.PlayheadSpanBarBrush;
        if (isStartEdge)
        {
            // PR 风格左方括号 [
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Y, thick, rect.Height), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Y, armW, thick), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.X, rect.Bottom - thick, armW, thick), 1.0f);
        }
        else
        {
            // PR 风格右方括号 ]
            ctx.FillRectangle(brush, new Rect(rect.Right - thick, rect.Y, thick, rect.Height), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.Right - armW, rect.Y, armW, thick), 1.0f);
            ctx.FillRectangle(brush, new Rect(rect.Right - armW, rect.Bottom - thick, armW, thick), 1.0f);
        }
    }

    private static void DrawChainLinkBadge(DrawingContext ctx, double x, double y, Palette p)
    {
        var bg = new Rect(x, y, 14.0, 12.0);
        ctx.FillRectangle(p.StaticClipBadgeBg, bg, 3.0f);

        // 两个互扣圆角小环（矢量锁链图标）
        var pen = new Pen(p.StaticClipBadgeFg, 1.25);
        ctx.DrawRectangle(null, pen, new Rect(x + 2.5, y + 3.8, 5.2, 4.4), 2.0f, 2.0f);
        ctx.DrawRectangle(null, pen, new Rect(x + 6.3, y + 3.8, 5.2, 4.4), 2.0f, 2.0f);
    }

    private static void DrawClipEdgeHandles(DrawingContext ctx, Rect rect, bool isSelected, Palette p)
    {
        double hW = isSelected ? 5.5 : 3.5;
        double hH = Math.Min(rect.Height - 8.0, 26.0);
        if (hH < 8.0) return;
        double hy = rect.Y + (rect.Height - hH) * 0.5;

        var leftRect = new Rect(rect.X + 1.5, hy, hW, hH);
        var rightRect = new Rect(rect.Right - 1.5 - hW, hy, hW, hH);
        ctx.FillRectangle(p.ClipHandleBrush, leftRect, 2.0f);
        ctx.FillRectangle(p.ClipHandleBrush, rightRect, 2.0f);

        if (isSelected)
        {
            double gxL = leftRect.X + leftRect.Width * 0.5;
            double gxR = rightRect.X + rightRect.Width * 0.5;
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxL, hy + 5.0), new Point(gxL, hy + hH - 5.0));
            ctx.DrawLine(p.ClipHandleGripPen, new Point(gxR, hy + 5.0), new Point(gxR, hy + hH - 5.0));
        }
    }

    private void DrawRepeatedThumbTiles(DrawingContext ctx, Bitmap? bmp, Rect clipRect, double tileW, Palette p)
    {
        int tileCount = Math.Max(1, (int)Math.Ceiling(clipRect.Width / tileW));
        double actualW = clipRect.Width / tileCount;
        for (int t = 0; t < tileCount; t++)
        {
            var dest = new Rect(clipRect.X + t * actualW, clipRect.Y, actualW + 0.5, clipRect.Height);
            if (bmp != null)
            {
                Rect srcRect = ComputeAspectFillSourceRect(bmp, dest.Width, dest.Height);
                ctx.DrawImage(bmp, srcRect, dest);
            }
            else
            {
                ctx.FillRectangle((t & 1) == 0 ? p.PlaceholderEven : p.PlaceholderOdd, dest);
            }
        }
    }

    private void DrawStaticClipBadge(DrawingContext ctx, Rect clipRect, string text, bool isDark, Palette p)
    {
        if (clipRect.Width < 36.0) return;
        FormattedText ft = GetOrCreateBadgeText(text, isDark, p.StaticClipBadgeFg);
        double pillW = Math.Min(clipRect.Width - 10.0, ft.Width + 8.0);
        var pill = new Rect(clipRect.X + 5.0, clipRect.Y + 4.0, pillW, 14.0);
        ctx.FillRectangle(p.StaticClipBadgeBg, pill, 3.0f);
        ctx.DrawText(ft, new Point(pill.X + 4.0, pill.Y + (pill.Height - ft.Height) * 0.5));
    }

    private (double? Current, double? Original) GetCoverPinPositions(EditViewModel vm, TimelineProjection proj)
    {
        double? currentX = vm.GetEffectiveCoverMapping() is { } current
            ? EffectiveUsToCanvasX(current.TimelineUs) : null;
        if (vm.IsOriginalCoverAvailable && vm.OriginalCoverFrameIndex >= 0 &&
            proj.MapSourceFrameToTimeline(vm.OriginalCoverFrameIndex, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs) is { } original)
        {
            double originalX = EffectiveUsToCanvasX(original.TimelineUs);
            if (!currentX.HasValue || Math.Abs(originalX - currentX.Value) >= 4.0)
                return (currentX, originalX);
        }
        return (currentX, null);
    }

    private void DrawCoverMarker(DrawingContext ctx, EditViewModel vm, Palette p)
    {
        var (covX, originalX) = GetCoverPinPositions(vm, vm.CurrentTimelineProjection);
        if (originalX is double ox)
        {
            const double rOrig = 5.5;
            var origFill = new SolidColorBrush(Color.FromArgb(46, 100, 116, 139));
            var origStroke = new Pen(new SolidColorBrush(Color.FromRgb(100, 116, 139)), 1.4);
            ctx.DrawEllipse(origFill, origStroke, new Point(ox, CoverPinCenterY), rOrig, rOrig);
            using (ctx.PushTransform(Matrix.CreateScale(3.0, 3.0) * Matrix.CreateTranslation(ox, CoverPinCenterY)))
            {
                ctx.DrawGeometry(new SolidColorBrush(Color.FromRgb(100, 116, 139)), null, UnitFivePointStarGeometry);
            }
        }

        if (!covX.HasValue) return;
        double cx = covX.Value;
        const double r = 6.5;
        ctx.DrawEllipse(p.CurrentPinFill, p.PinStrokePen, new Point(cx, CoverPinCenterY), r, r);
        using (ctx.PushTransform(Matrix.CreateScale(4.0, 4.0) * Matrix.CreateTranslation(cx, CoverPinCenterY)))
        {
            ctx.DrawGeometry(vm.CoverFollowsFrame ? p.StarFill : null,
                vm.CoverFollowsFrame ? null : new Pen(p.StarFill, .35), UnitFivePointStarGeometry);
        }
    }

    private void DrawHoverGhostCursor(DrawingContext ctx, Palette p)
    {
        if (_hoverCanvasX is not double hx || _dragKind != CanvasDragKind.None)
            return;
        double x = Math.Floor(hx) + 0.5;
        ctx.DrawLine(p.HoverGhostPen, new Point(x, RulerHeight), new Point(x, WaveformBottom));
    }

    private void DrawMagneticSnapGuide(DrawingContext ctx, Palette p)
    {
        if (_activeSnapGuideX is not double gx)
            return;
        double x = Math.Floor(gx) + 0.5;
        ctx.DrawLine(p.SnapGuidePen, new Point(x, 0.0), new Point(x, WaveformBottom + 2.0));
    }

    /// <summary>
    /// Premiere Pro 风格离散帧左边界对齐播放头 + 帧宽指示横杠（Frame Span Bar）：
    /// 竖线精准停在当前帧左边界，顶部向右伸出当前 1 帧宽度横杠罩住整帧，放大/方格模式下清晰指明选中哪一帧。
    /// </summary>
    private void DrawPlayhead(DrawingContext ctx, EditViewModel vm, Palette p)
    {
        bool isPlaying = vm.IsTimelinePlaying && _livePlaybackPosition.HasValue;
        long posUs = isPlaying
            ? Math.Max(0L, _livePlaybackPosition!.Value.Ticks / 10L)
            : vm.PlayheadEffectiveUs;
        double x = Math.Floor(EffectiveUsToCanvasX(posUs)) + 0.5;

        long frameEndUs = isPlaying
            ? posUs + (long)Math.Round(1_000_000.0 / vm.EffectiveTimelineFps)
            : (vm.PlayheadEffectiveFrameEndUs > posUs
                ? vm.PlayheadEffectiveFrameEndUs
                : posUs + (long)Math.Round(1_000_000.0 / vm.EffectiveTimelineFps));
        double rightX = Math.Max(x + 6.0, Math.Floor(EffectiveUsToCanvasX(frameEndUs)) + 0.5);
        double spanW = Math.Max(6.0, rightX - x);

        // 1. 标尺与胶片顶部的当前整帧高亮罩层
        ctx.FillRectangle(p.PlayheadSpanTint, new Rect(x, 1.5, spanW, RulerHeight - 2.0));
        if (!isPlaying && spanW >= 10.0)
            ctx.FillRectangle(p.PlayheadSpanTint, new Rect(x, FilmstripTop, spanW, FilmstripHeight));

        // 2. PR 风格帧宽指示横杠 [x .. rightX] + 右端小竖勾
        ctx.FillRectangle(p.PlayheadSpanBarBrush, new Rect(x, RulerHeight - 3.0, spanW, 2.5), 0.75f);
        if (spanW >= 8.5)
            ctx.FillRectangle(p.PlayheadSpanBarBrush, new Rect(rightX - 1.5, RulerHeight - 5.5, 1.5, 5.0), 0.5f);

        // 3. 左对齐播放头竖线与顶部五角帽
        ctx.DrawLine(p.PlayheadHaloPen, new Point(x, 11.0), new Point(x, WaveformBottom + 2.0));
        ctx.DrawLine(p.PlayheadLinePen, new Point(x, 11.0), new Point(x, WaveformBottom + 2.0));
        using (ctx.PushTransform(Matrix.CreateTranslation(x, 0.0)))
        {
            ctx.DrawGeometry(p.PlayheadFill, p.PlayheadCapStrokePen, UnitPlayheadCapGeometry);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  指针交互：单击选整段 / 拖边无损收放 / 拖主体换序 / 磁吸标尺
    // ══════════════════════════════════════════════════════════════

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        Point pos = e.GetPosition(this);
        var props = e.GetCurrentPoint(this).Properties;
        var proj = vm.CurrentTimelineProjection;

        if (props.IsMiddleButtonPressed)
        {
            _dragKind = CanvasDragKind.MiddlePan;
            _dragStartViewportX = GetViewportX(e);
            _dragStartScrollOffsetX = _viewportLeft;
            CapturePointerSafe(e.Pointer);
            Cursor = SizeAllCursor;
            e.Handled = true;
            return;
        }

        if (_displayMode == TimelineDisplayMode.FrameProportional)
        {
            HandleFrameGridPointerPressed(e, vm, proj, pos, props);
            return;
        }

        if (props.IsRightButtonPressed)
        {
            long clickUs = CanvasXToEffectiveUs(pos.X);
            if (pos.Y >= WaveformTop && pos.Y <= WaveformBottom)
            {
                var hitA = HitTestAudioClip(proj, pos.X);
                if (hitA.HasValue)
                {
                    if (!vm.IsAudioClipSelected(hitA.Value.Clip.ClipId))
                        vm.SelectAudioClip(hitA.Value.Clip.ClipId);
                    AudioClipContextMenuRequested?.Invoke(hitA.Value, clickUs, pos);
                }
            }
            else if (pos.Y >= FilmstripTop && pos.Y <= FilmstripBottom)
            {
                var hitV = HitTestVideoClip(proj, pos.X);
                if (hitV.HasValue)
                {
                    if (!vm.IsVideoClipSelected(hitV.Value.Clip.ClipId))
                        vm.SelectVideoClip(hitV.Value.Clip.ClipId);
                    UserSeekStarted?.Invoke();
                    vm.SeekEffectiveTimelineUs(clickUs);
                    VideoClipContextMenuRequested?.Invoke(hitV.Value, clickUs, pos);
                }
            }
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        Focus();
        KeyModifiers mods = EditTimelineControl.ResolveRealtimeModifiers(e.KeyModifiers);
        bool bypassSnap = mods.HasFlag(KeyModifiers.Shift);
        bool ctrlMod = mods.HasFlag(KeyModifiers.Control);
        bool shiftMod = mods.HasFlag(KeyModifiers.Shift);

        // 星标和播放头可以重叠。按下先精确定位，继续拖动沿用标尺的播放头捕获。
        var pin = HitTestCoverPin(vm, proj, pos);
        double playheadX = EffectiveUsToCanvasX(vm.PlayheadEffectiveUs);
        if (pin != CoverPin.None || pos.Y < FilmstripTop ||
            (Math.Abs(pos.X - playheadX) <= 6.0 && !HitTestAnyClipEdge(proj, pos)))
        {
            UserSeekStarted?.Invoke();
            vm.MarkPlayheadMovedByUser();
            _dragKind = CanvasDragKind.ScrubPlayhead;
            if (pin == CoverPin.Current)
                vm.GoToKeyPhoto();
            else if (pin == CoverPin.Original)
                vm.GoToOriginalPhoto();
            else
            {
                long snappedUs = ApplyMagneticSnap(CanvasXToEffectiveUs(pos.X), proj, vm, out double? snapX, bypassSnap);
                _activeSnapGuideX = snapX;
                vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
            }
            CapturePointerSafe(e.Pointer);
            e.Handled = true;
            return;
        }

        // 2. 视频片段区（单击仅选中片段，绝不移动播放头；Ctrl 多选 / Shift 连选；边缘拖裁原地留空，松手再波纹替补）
        if (pos.Y >= FilmstripTop && pos.Y <= FilmstripBottom)
        {
            if (HitTestVideoClipEdge(proj, pos.X, out ProjectedVideoClip edgeClipV, out bool isStartV))
            {
                UserSeekStarted?.Invoke();
                if (!vm.IsVideoClipSelected(edgeClipV.Clip.ClipId))
                    vm.SelectVideoClip(edgeClipV.Clip.ClipId);
                _dragKind = isStartV ? CanvasDragKind.TrimVideoStart : CanvasDragKind.TrimVideoEnd;
                _dragClipId = edgeClipV.Clip.ClipId;
                _dragStartCanvasX = pos.X;
                _dragStartPixelsPerUs = GetPixelsPerUs();
                _dragAnchorUs = CanvasXToEffectiveUs(pos.X);
                _dragTrimInitialPlayheadUs = vm.PlayheadEffectiveUs;
                _dragTrimInitialEdgeTimelineUs = isStartV ? edgeClipV.TimelineStartUs : edgeClipV.TimelineEndUs;
                _lastPointerViewportX = GetViewportX(e);
                _hasLastPointerViewportX = true;
                vm.BeginClipEdgeTrim();
                CapturePointerSafe(e.Pointer);
                Cursor = GetDirectionalTrimCursor(isStartV);
                e.Handled = true;
                return;
            }

            var hitV = HitTestVideoClip(proj, pos.X);
            if (hitV.HasValue)
            {
                vm.SelectVideoClip(hitV.Value.Clip.ClipId, additive: ctrlMod, range: shiftMod);

                // 单击胶片条立即定位播放头并预览该帧（实况照片直觉）；多片段且非多选时，拖拽 >= 8px 激活换序
                if (!ctrlMod && !shiftMod)
                {
                    UserSeekStarted?.Invoke();
                    vm.MarkPlayheadMovedByUser();
                    long snappedUs = ApplyMagneticSnap(CanvasXToEffectiveUs(pos.X), proj, vm, out double? snapX, bypassSnap);
                    _activeSnapGuideX = snapX;
                    vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);

                    if (proj.VideoClips[0].Clip.LogicalClipId != proj.VideoClips[^1].Clip.LogicalClipId)
                    {
                        _dragKind = CanvasDragKind.ReorderVideoClip;
                        _dragClipId = hitV.Value.Clip.ClipId;
                        _dragOrigClipIndex = hitV.Value.Index;
                        _dragStartCanvasX = pos.X;
                        _dragCurrentCanvasX = pos.X;
                        _dragGrabOffsetX = pos.X - EffectiveUsToCanvasX(hitV.Value.TimelineStartUs);
                        _lastPointerViewportX = GetViewportX(e);
                        _hasLastPointerViewportX = true;
                        _reorderDraggingActive = false;
                        _reorderTargetIndex = hitV.Value.Index;
                        CapturePointerSafe(e.Pointer);
                    }
                    else
                    {
                        // 单片段时按住拖动直接流畅 scrub 预览（零死区挑封面手感）
                        _dragKind = CanvasDragKind.ScrubPlayhead;
                        CapturePointerSafe(e.Pointer);
                    }
                }
                e.Handled = true;
                return;
            }
        }

        // Linked sound follows the clip. Independent sound can be reordered.
        bool inUnifiedAudioBridge = pos.Y > FilmstripBottom && pos.Y < WaveformTop &&
                                    HitTestAudioClip(proj, pos.X) is { } bridgeA &&
                                    IsAudioAlignedWithLinkedVideo(proj, bridgeA);
        if ((pos.Y >= WaveformTop && pos.Y <= WaveformBottom) || inUnifiedAudioBridge)
        {
            if (HitTestAudioClipEdge(proj, pos.X, out var edge, out bool start) &&
                !edge.Clip.LinkedVideoClipId.HasValue && !ctrlMod && !shiftMod)
            {
                UserSeekStarted?.Invoke();
                vm.SelectAudioClip(edge.Clip.ClipId);
                _dragKind = start ? CanvasDragKind.TrimAudioStart : CanvasDragKind.TrimAudioEnd;
                _dragClipId = edge.Clip.ClipId;
                _dragStartCanvasX = pos.X;
                _dragStartPixelsPerUs = GetPixelsPerUs();
                _dragAnchorUs = CanvasXToEffectiveUs(pos.X);
                _dragTrimInitialPlayheadUs = vm.PlayheadEffectiveUs;
                _dragTrimInitialEdgeTimelineUs = start ? edge.TimelineStartUs : edge.TimelineEndUs;
                _lastPointerViewportX = GetViewportX(e);
                _hasLastPointerViewportX = true;
                vm.BeginClipEdgeTrim();
                CapturePointerSafe(e.Pointer);
                e.Handled = true;
                return;
            }
            var hitA = HitTestAudioClip(proj, pos.X);
            if (hitA.HasValue)
            {
                vm.SelectAudioClip(hitA.Value.Clip.ClipId, additive: ctrlMod, range: shiftMod);
                if (!ctrlMod && !shiftMod)
                {
                    UserSeekStarted?.Invoke();
                    vm.MarkPlayheadMovedByUser();
                    long snappedUs = ApplyMagneticSnap(CanvasXToEffectiveUs(pos.X), proj, vm, out double? snapX, bypassSnap);
                    _activeSnapGuideX = snapX;
                    _dragKind = CanvasDragKind.ScrubPlayhead;
                    if (!hitA.Value.Clip.LinkedVideoClipId.HasValue && !hitA.Value.Clip.IsSilenceSpacer)
                    {
                        _dragKind = CanvasDragKind.ReorderAudioClip;
                        _dragClipId = hitA.Value.Clip.ClipId;
                        _dragOrigClipIndex = _reorderTargetIndex = hitA.Value.Index;
                        _dragStartCanvasX = _dragCurrentCanvasX = pos.X;
                        _dragGrabOffsetX = pos.X - EffectiveUsToCanvasX(hitA.Value.TimelineStartUs);
                        _reorderDraggingActive = false;
                    }
                    vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
                    CapturePointerSafe(e.Pointer);
                }
                e.Handled = true;
                return;
            }
        }

        // 点击空白处取消选中
        vm.ClearClipSelection();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        Point pos = e.GetPosition(this);
        _hoverCanvasX = pos.X;
        _hoverCanvasY = pos.Y;
        var proj = vm.CurrentTimelineProjection;

        if (_dragKind == CanvasDragKind.MiddlePan)
        {
            double deltaVp = GetViewportX(e) - _dragStartViewportX;
            ScrollOffsetRequested?.Invoke(_dragStartScrollOffsetX - deltaVp);
            e.Handled = true;
            return;
        }

        bool bypassSnap = EditTimelineControl.ResolveRealtimeModifiers(e.KeyModifiers).HasFlag(KeyModifiers.Shift);

        if (_dragKind == CanvasDragKind.ScrubPlayhead)
        {
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            UpdateAutoScrollTimerState();
            ApplyDragStepAtCanvasX(pos.X, vm, proj, bypassSnap);
            e.Handled = true;
            return;
        }

        if (_dragKind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd or CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
        {
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            UpdateAutoScrollTimerState();
            ApplyDragStepAtCanvasX(pos.X, vm, proj, bypassSnap);
            e.Handled = true;
            return;
        }

        if (_dragKind is CanvasDragKind.ReorderVideoClip or CanvasDragKind.ReorderAudioClip or CanvasDragKind.ReorderFrame)
        {
            _lastPointerViewportX = GetViewportX(e);
            _hasLastPointerViewportX = true;
            UpdateAutoScrollTimerState();
            ApplyDragStepAtCanvasX(pos.X, vm, proj, bypassSnap);
            e.Handled = true;
            return;
        }

        // 空闲悬停：更新光标、悬停高亮、读数与放大镜
        if (_displayMode == TimelineDisplayMode.FrameProportional)
            UpdateFrameGridHoverState(vm, proj, pos);
        else
            UpdateHoverState(vm, proj, pos);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragKind == CanvasDragKind.None) return;

        StopAutoScrollTimer();
        _hasLastPointerViewportX = false;
        var kind = _dragKind;
        _dragKind = CanvasDragKind.None;
        _activeSnapGuideX = null;
        ReleaseCaptureSafe();
        Cursor = Cursor.Default;

        if (kind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd or CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
        {
            _viewModel?.CommitClipEdgeTrim();
        }
        else if (kind == CanvasDragKind.ReorderFrame && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            _viewModel?.MoveFrameSlice(_dragOrigClipIndex, _reorderTargetIndex);
        }
        else if (kind == CanvasDragKind.ReorderFrame && !_reorderDraggingActive && _viewModel?.HasMultiFrameSliceSelection == true)
            _viewModel.SelectFrameSlice(_dragOrigClipIndex, false, false);
        else if (kind == CanvasDragKind.ReorderAudioClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            _viewModel?.CommitReorderAudioClip(_dragClipId,
                _reorderTargetIndex > _dragOrigClipIndex ? _reorderTargetIndex - 1 : _reorderTargetIndex,
                CanvasXToEffectiveUs(_dragCurrentCanvasX - _dragGrabOffsetX));
        }
        else if (kind == CanvasDragKind.ReorderVideoClip && _reorderDraggingActive && _reorderTargetIndex >= 0)
        {
            int targetIdx = _reorderTargetIndex > _dragOrigClipIndex
                ? _reorderTargetIndex - 1
                : _reorderTargetIndex;
            _viewModel?.CommitReorderVideoClip(_dragClipId, targetIdx);
        }

        _reorderDraggingActive = false;
        _reorderTargetIndex = -1;
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragKind != CanvasDragKind.None)
            CancelActiveDrag();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_dragKind != CanvasDragKind.None) return;
        _hoverCanvasX = null;
        _hoverCanvasY = null;
        _hoveredVideoClipId = null;
        _hoveredAudioClipId = null;
        _hoveredEdgeClipId = null;
        _hoveredFrameSliceIndex = -1;
        Cursor = Cursor.Default;
        HoverReadoutChanged?.Invoke(null);
        HoverLoupeChanged?.Invoke(null);
        InvalidateVisual();
    }

    private void HandleFrameGridPointerPressed(PointerPressedEventArgs e, EditViewModel vm, TimelineProjection proj, Point pos, PointerPointProperties props)
    {
        var slices = GetFrameGridSlices(vm);
        if (slices.Count == 0)
            return;

        if (props.IsRightButtonPressed)
        {
            if (HitTestFrameGridCard(pos, slices.Count, out int hitIdx))
            {
                if (!vm.SelectedFrameSliceIndices.Contains(hitIdx))
                    vm.SelectFrameSlice(hitIdx, additive: false, range: false);
                FrameGridContextMenuRequested?.Invoke(hitIdx, pos);
            }
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed)
            return;

        if (!vm.IsExportInProgress && GetAppendFrameButtonRect(slices.Count).Contains(pos))
        {
            vm.AppendImageFramesCommand.Execute(null);
            e.Handled = true;
            return;
        }

        Focus();
        if (!HitTestFrameGridCard(pos, slices.Count, out int sliceIdx))
        {
            vm.ClearFrameSliceSelection();
            e.Handled = true;
            return;
        }

        KeyModifiers mods = EditTimelineControl.ResolveRealtimeModifiers(e.KeyModifiers);
        bool ctrlMod = mods.HasFlag(KeyModifiers.Control);
        bool shiftMod = mods.HasFlag(KeyModifiers.Shift);

        UserSeekStarted?.Invoke();
        if (ctrlMod || shiftMod || !vm.HasMultiFrameSliceSelection || !vm.SelectedFrameSliceIndices.Contains(sliceIdx))
            vm.SelectFrameSlice(sliceIdx, additive: ctrlMod, range: shiftMod);
        if (!ctrlMod && !shiftMod && e.ClickCount == 2 && pos.Y >= FrameGridBottom - 16 && !vm.IsExportInProgress)
        {
            FrameDurationRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (!ctrlMod && !shiftMod && pos.Y <= FrameGridBottom && !vm.IsExportInProgress)
        {
            _dragKind = CanvasDragKind.ReorderFrame;
            _dragOrigClipIndex = sliceIdx;
            _dragStartCanvasX = pos.X;
            _reorderDraggingActive = false;
            _reorderTargetIndex = -1;
            CapturePointerSafe(e.Pointer);
        }
        e.Handled = true;
    }

    private void UpdateFrameGridHoverState(EditViewModel vm, TimelineProjection proj, Point pos)
    {
        var slices = GetFrameGridSlices(vm);
        if (GetAppendFrameButtonRect(slices.Count).Contains(pos))
        {
            _hoveredFrameSliceIndex = -1;
            Cursor = HandCursor;
            HoverLoupeChanged?.Invoke(null);
            HoverReadoutChanged?.Invoke(LocalizationService.Instance.IsChineseUi ? "追加图片帧" : "Append image frames");
            return;
        }

        if (!HitTestFrameGridCard(pos, slices.Count, out int sliceIdx))
        {
            _hoveredFrameSliceIndex = -1;
            Cursor = Cursor.Default;
            HoverReadoutChanged?.Invoke(null);
            HoverLoupeChanged?.Invoke(null);
            return;
        }

        _hoveredFrameSliceIndex = sliceIdx;
        Cursor = HandCursor;
        var sl = slices[sliceIdx];
        bool isZh = LocalizationService.Instance.IsChineseUi;
        string timeStr = EditViewModel.FormatTabularSeconds(sl.TimelineStartUs / 1_000_000.0);
        HoverReadoutChanged?.Invoke(isZh
            ? $"帧 #{sliceIdx + 1} · {timeStr}（可拖入图片替换）"
            : $"Frame #{sliceIdx + 1} · {timeStr} (Drop image to replace)");

        var clip = proj.VideoClips[sl.ClipIndex].Clip;
        string? overridePath = clip.FrameImagePath;
        if (overridePath == null && sl.SourceFrameIndex >= 0)
            vm.CurrentDraft.ExternallyEditedFrames.TryGetValue(sl.SourceFrameIndex, out overridePath);
        overridePath ??= clip.DisplayImagePath;
        if (sl.SourceFrameIndex < 0 && overridePath == null)
        {
            HoverLoupeChanged?.Invoke(null);
            return;
        }

        int previewSrcIdx = sl.SourceFrameIndex >= 0 ? sl.SourceFrameIndex : Math.Max(0, vm.PlayheadFrameIndex);
        string? badge = (vm.GetEffectiveCoverMapping()?.TimelineUs == sl.TimelineStartUs)
            ? (isZh ? "封面" : "KEY")
            : (!string.IsNullOrEmpty(overridePath) ? (isZh ? "已换" : "ED") : null);

        string caption = $"#{sliceIdx + 1} · {timeStr}";
        HoverLoupeChanged?.Invoke(new TimelineHoverLoupeInfo(
            previewSrcIdx, pos.X - _viewportLeft, caption, badge, false, overridePath));
    }

    private static readonly HashSet<string> SupportedDropImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".heic", ".heif"
    };

    private string[] GetDroppedImagePaths(DragEventArgs e)
    {
        if (ReferenceEquals(_imageDropTransfer, e.DataTransfer))
            return _imageDropPaths;

        _imageDropTransfer = e.DataTransfer;
        _imageDropPaths = e.DataTransfer.TryGetFiles()?
            .Select(item => item.TryGetLocalPath())
            .OfType<string>()

            .ToArray() ?? [];
        return _imageDropPaths;
    }

    private bool HandleMediaInsertion(DragEventArgs e, bool commit)
    {
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.IsExportInProgress) return false;
        string[] paths = GetDroppedImagePaths(e);
        bool video = paths.Length == 1 && EditViewModel.IsSupportedVideoExtension(Path.GetExtension(paths[0]));
        if (!video && (_displayMode == TimelineDisplayMode.FrameProportional || paths.Length == 0 ||
            paths.Any(path => !SupportedDropImageExtensions.Contains(Path.GetExtension(path))))) return false;
        long time = Math.Clamp(CanvasXToEffectiveUs(e.GetPosition(this).X), 0L, vm.EffectiveTimelineDurationUs);
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        if (commit)
        {
            ClearImageDropPreview();
            if (video) _ = vm.InsertVideoAtAsync(paths[0], time);
            else vm.InsertImagesAtTime(paths, time);
        }
        else HoverReadoutChanged?.Invoke(LocalizationService.Instance.IsChineseUi
            ? $"在 {time / 1e6:F2} 秒插入{(video ? "视频" : "图片")}" : $"Insert {(video ? "video" : "images")} at {time / 1e6:F2}s");
        return true;
    }

    private void OnCanvasDragOver(object? sender, DragEventArgs e)
    {
        if (HandleMediaInsertion(e, false)) return;
        if (GetDroppedImagePaths(e).Any(path => !SupportedDropImageExtensions.Contains(Path.GetExtension(path)))) return;
        var vm = _viewModel;
        if (_displayMode != TimelineDisplayMode.FrameProportional || vm == null ||
            !vm.HasEffectiveMotionVideo || vm.IsExportInProgress)
            return;

        string[] paths = GetDroppedImagePaths(e);
        var slices = GetFrameGridSlices(vm);
        if (paths.Length == 0 || slices.Count == 0)
            return;

        Point pos = e.GetPosition(this);
        int replacement = paths.Length == 1 ? GetImageDropFrame(pos, slices.Count) : -1;
        int boundary = replacement < 0 ? GetFrameInsertionBoundary(pos.X, slices.Count) : -1;
        if (_dragDropHoverSliceIndex != replacement || _imageDropBoundary != boundary)
        {
            _dragDropHoverSliceIndex = replacement;
            _imageDropBoundary = boundary;
            InvalidateVisual();
        }

        bool isZh = LocalizationService.Instance.IsChineseUi;
        HoverReadoutChanged?.Invoke(replacement >= 0
            ? (isZh ? $"替换第 {replacement + 1} 帧" : $"Replace frame {replacement + 1}")
            : paths.Length == 1
                ? (isZh ? "插入 1 帧" : "Insert 1 frame")
                : (isZh ? $"插入 {paths.Length} 帧 · 按文件名" : $"Insert {paths.Length} frames · Filename order"));
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnCanvasDragLeave(object? sender, DragEventArgs e) => ClearImageDropPreview();

    private void ClearImageDropPreview()
    {
        _imageDropTransfer = null;
        _imageDropPaths = [];
        _dragDropHoverSliceIndex = -1;
        _imageDropBoundary = -1;
        HoverReadoutChanged?.Invoke(null);
        InvalidateVisual();
    }

    private void OnCanvasDrop(object? sender, DragEventArgs e)
    {
        if (HandleMediaInsertion(e, true)) return;
        if (GetDroppedImagePaths(e).Any(path => !SupportedDropImageExtensions.Contains(Path.GetExtension(path)))) return;
        string[] paths = GetDroppedImagePaths(e);
        ClearImageDropPreview();
        var vm = _viewModel;
        if (_displayMode != TimelineDisplayMode.FrameProportional || vm == null ||
            !vm.HasEffectiveMotionVideo || vm.IsExportInProgress || paths.Length == 0)
            return;

        var slices = GetFrameGridSlices(vm);
        if (slices.Count == 0) return;
        Point point = e.GetPosition(this);
        int target = paths.Length == 1 ? GetImageDropFrame(point, slices.Count) : -1;
        if (target >= 0)
            _ = vm.ReplaceFrameSliceWithImageAsync(target, paths[0]);
        else
            vm.InsertImagesAtFrameBoundary(paths, GetFrameInsertionBoundary(point.X, slices.Count));
        e.Handled = true;
    }

    private enum CoverPin { None, Current, Original }

    private CoverPin HitTestCoverPin(EditViewModel vm, TimelineProjection proj, Point pos)
    {
        const double radius = 8.0;
        double dy = pos.Y - CoverPinCenterY;
        if (Math.Abs(dy) > radius) return CoverPin.None;

        var (currentX, originalX) = GetCoverPinPositions(vm, proj);
        double currentDx = Math.Abs(pos.X - (currentX ?? double.PositiveInfinity));
        double originalDx = Math.Abs(pos.X - (originalX ?? double.PositiveInfinity));
        double dx = Math.Min(currentDx, originalDx);
        if (dx * dx + dy * dy > radius * radius) return CoverPin.None;
        return originalDx < currentDx ? CoverPin.Original : CoverPin.Current;
    }

    private void UpdateHoverState(EditViewModel vm, TimelineProjection proj, Point pos)
    {
        _hoveredVideoClipId = null;
        _hoveredAudioClipId = null;
        _hoveredEdgeClipId = null;
        bool isZh = LocalizationService.Instance.IsChineseUi;
        long hoverUs = CanvasXToEffectiveUs(pos.X);

        var pin = HitTestCoverPin(vm, proj, pos);
        if (pin != CoverPin.None)
        {
            Cursor = HandCursor;
            string label = pin == CoverPin.Original
                ? (isZh ? "原始封面" : "Original cover")
                : vm.CoverFollowsFrame
                    ? (isZh ? "当前封面" : "Current cover")
                    : (isZh ? "封面照片对应位置" : "Photo position");
            HoverReadoutChanged?.Invoke(label + (isZh ? " · 点击定位，拖动播放头" : " · Click to jump or drag to scrub"));
            HoverLoupeChanged?.Invoke(null);
            return;
        }

        if (pos.Y >= FilmstripTop && pos.Y <= FilmstripBottom)
        {
            if (HitTestVideoClipEdge(proj, pos.X, out ProjectedVideoClip edgeV, out bool isStartV))
            {
                _hoveredVideoClipId = edgeV.Clip.ClipId;
                _hoveredEdgeClipId = edgeV.Clip.ClipId;
                _hoveredEdgeIsStart = isStartV;
                _hoveredEdgeIsAudio = false;
                Cursor = GetDirectionalTrimCursor(isStartV);
                string edgeTag = isStartV ? (isZh ? "裁左端 [" : "Trim In [") : (isZh ? "裁右端 ]" : "Trim Out ]");
                HoverReadoutChanged?.Invoke($"{edgeTag} · {(isZh ? "片段" : "Clip")} {edgeV.Index + 1}");
                HoverLoupeChanged?.Invoke(null);
                return;
            }

            var hitV = HitTestVideoClip(proj, pos.X);
            if (hitV.HasValue)
            {
                _hoveredVideoClipId = hitV.Value.Clip.ClipId;
                Cursor = HandCursor;

                string timeStr = EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0);
                string caption = proj.VideoClips.Count > 1
                    ? $"{(isZh ? "片段" : "Clip")} {hitV.Value.Index + 1} · {timeStr}"
                    : timeStr;
                HoverReadoutChanged?.Invoke(caption);

                var mapped = proj.MapTimelineToSource(hoverUs, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs);
                if (mapped.HasValue && mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < vm.TimelineFrames.Count)
                {
                    string? badge = vm.GetEffectiveCoverMapping() is { } cover && proj.PictureAt(hoverUs, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs, vm.EffectiveTimelineFps)?.TimelineUs == cover.TimelineUs
                        ? (isZh ? "封面" : "KEY")
                        : null;
                    string? overridePath = vm.CurrentDraft.ExternallyEditedFrames.TryGetValue(mapped.Value.SourceFrameIndex, out string? ep)
                        ? ep
                        : null;
                    HoverLoupeChanged?.Invoke(new TimelineHoverLoupeInfo(
                        mapped.Value.SourceFrameIndex, pos.X - _viewportLeft, caption, badge, false, overridePath));
                }
                else
                {
                    HoverLoupeChanged?.Invoke(null);
                }
                return;
            }
        }
        else if ((pos.Y >= WaveformTop && pos.Y <= WaveformBottom) ||
                 (pos.Y > FilmstripBottom && pos.Y < WaveformTop &&
                  HitTestAudioClip(proj, pos.X) is { } hoverBridgeA &&
                  IsAudioAlignedWithLinkedVideo(proj, hoverBridgeA)))
        {
            if (HitTestAudioClipEdge(proj, pos.X, out ProjectedAudioClip edgeA, out bool isStartA) &&
                !edgeA.Clip.LinkedVideoClipId.HasValue)
            {
                _hoveredAudioClipId = edgeA.Clip.ClipId;
                _hoveredEdgeClipId = edgeA.Clip.ClipId;
                _hoveredEdgeIsStart = isStartA;
                _hoveredEdgeIsAudio = true;
                Cursor = GetDirectionalTrimCursor(isStartA);
                string edgeTag = isStartA ? (isZh ? "裁音频左端 [" : "Trim Audio In [") : (isZh ? "裁音频右端 ]" : "Trim Audio Out ]");
                HoverReadoutChanged?.Invoke($"{edgeTag} · {EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0)}");
                HoverLoupeChanged?.Invoke(null);
                return;
            }

            var hitA = HitTestAudioClip(proj, pos.X);
            if (hitA.HasValue)
            {
                _hoveredAudioClipId = hitA.Value.Clip.ClipId;
                Cursor = HandCursor;
                double vidEndX = GetVisualVideoTrackEndX(proj, vm);
                if (pos.X > vidEndX + 1.0)
                {
                    HoverReadoutChanged?.Invoke(isZh
                        ? $"音频超出画面（不播放）· {EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0)}"
                        : $"Past video end (unplayed) · {EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0)}");
                }
                else
                {
                    HoverReadoutChanged?.Invoke($"{(isZh ? "音频" : "Audio")} · {EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0)}");
                }
                HoverLoupeChanged?.Invoke(null);
                return;
            }
        }

        Cursor = pos.Y < FilmstripTop ? HandCursor : Cursor.Default;
        HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(hoverUs / 1_000_000.0));
        HoverLoupeChanged?.Invoke(null);
    }

    private void ApplyDragStepAtCanvasX(double canvasX, EditViewModel vm, TimelineProjection proj, bool bypassSnap)
    {
        if (_dragKind == CanvasDragKind.ScrubPlayhead)
        {
            long snappedUs = ApplyMagneticSnap(CanvasXToEffectiveUs(canvasX), proj, vm, out double? snapX, bypassSnap);
            _activeSnapGuideX = snapX;
            vm.SeekEffectiveTimelineUs(snappedUs, emitPreview: true);
            HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(snappedUs / 1_000_000.0));
            HoverLoupeChanged?.Invoke(null);
            InvalidateVisual();
            return;
        }

        if (_dragKind is CanvasDragKind.TrimVideoStart or CanvasDragKind.TrimVideoEnd)
        {
            double ppu = _dragStartPixelsPerUs > 0.0 ? _dragStartPixelsPerUs : GetPixelsPerUs();
            long rawDeltaUs = ppu > 0.0 ? (long)Math.Round((canvasX - _dragStartCanvasX) / ppu) : 0L;
            long deltaUs = ApplyEdgeTrimMagneticSnap(
                rawDeltaUs, _dragTrimInitialEdgeTimelineUs, ppu, proj, vm,
                isAudioTrack: false, bypassSnap, out double? snapX);
            _activeSnapGuideX = snapX;
            vm.PreviewVideoClipEdgeTrim(_dragClipId, isStartEdge: _dragKind == CanvasDragKind.TrimVideoStart, deltaUs);
            long displayUs = vm.LiveEdgeTrimVisual?.PreviewEdgeTimelineUs ?? vm.PlayheadEffectiveUs;
            HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(Math.Max(0L, displayUs) / 1_000_000.0));
            HoverLoupeChanged?.Invoke(null);
            InvalidateVisual();
            return;
        }

        if (_dragKind is CanvasDragKind.TrimAudioStart or CanvasDragKind.TrimAudioEnd)
        {
            double ppu = _dragStartPixelsPerUs > 0.0 ? _dragStartPixelsPerUs : GetPixelsPerUs();
            long rawDeltaUs = ppu > 0.0 ? (long)Math.Round((canvasX - _dragStartCanvasX) / ppu) : 0L;
            long deltaUs = ApplyEdgeTrimMagneticSnap(
                rawDeltaUs, _dragTrimInitialEdgeTimelineUs, ppu, proj, vm,
                isAudioTrack: true, bypassSnap, out double? snapX);
            _activeSnapGuideX = snapX;
            vm.PreviewAudioClipEdgeTrim(_dragClipId, isStartEdge: _dragKind == CanvasDragKind.TrimAudioStart, deltaUs);
            long displayUs = vm.LiveEdgeTrimVisual?.PreviewEdgeTimelineUs ?? vm.PlayheadEffectiveUs;
            HoverReadoutChanged?.Invoke(EditViewModel.FormatTabularSeconds(Math.Max(0L, displayUs) / 1_000_000.0));
            HoverLoupeChanged?.Invoke(null);
            InvalidateVisual();
            return;
        }

        if (_dragKind is CanvasDragKind.ReorderVideoClip or CanvasDragKind.ReorderAudioClip or CanvasDragKind.ReorderFrame)
        {
            _dragCurrentCanvasX = canvasX;
            if (!_reorderDraggingActive && Math.Abs(canvasX - _dragStartCanvasX) >= ReorderDragThresholdPx)
            {
                _reorderDraggingActive = true;
                Cursor = HandCursor;
            }

            if (_reorderDraggingActive)
            {
                _reorderTargetIndex = _dragKind switch
                {
                    CanvasDragKind.ReorderFrame => GetFrameInsertionBoundary(canvasX, GetFrameGridSlices(vm).Count),
                    CanvasDragKind.ReorderAudioClip => ComputeAudioReorderInsertIndex(proj, canvasX),
                    _ => ComputeReorderInsertIndex(proj, canvasX)
                };
                HoverLoupeChanged?.Invoke(null);
                InvalidateVisual();
            }
        }
    }

    private void UpdateAutoScrollTimerState()
    {
        if (_dragKind == CanvasDragKind.None || _dragKind == CanvasDragKind.MiddlePan || !_hasLastPointerViewportX)
        {
            StopAutoScrollTimer();
            return;
        }

        double maxScroll = Math.Max(0.0, GetCanvasWidth() - _viewportWidth);
        if (maxScroll <= 1.0)
        {
            StopAutoScrollTimer();
            return;
        }

        var (tier, dir) = ComputeThreeTierAutoScroll(_lastPointerViewportX, _viewportWidth);
        if (tier == TimelineAutoScrollTier.None || dir == 0)
        {
            StopAutoScrollTimer();
            return;
        }

        if (_autoScrollTimer == null)
        {
            _lastAutoScrollTimestamp = Stopwatch.GetTimestamp();
            _autoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _autoScrollTimer.Tick += OnAutoScrollTick;
            _autoScrollTimer.Start();
        }
    }

    private void StopAutoScrollTimer()
    {
        if (_autoScrollTimer != null)
        {
            _autoScrollTimer.Stop();
            _autoScrollTimer = null;
        }
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        var vm = _viewModel;
        if (vm == null || _dragKind == CanvasDragKind.None || _dragKind == CanvasDragKind.MiddlePan || !_hasLastPointerViewportX)
        {
            StopAutoScrollTimer();
            return;
        }

        var (tier, dir) = ComputeThreeTierAutoScroll(_lastPointerViewportX, _viewportWidth);
        if (tier == TimelineAutoScrollTier.None || dir == 0)
        {
            StopAutoScrollTimer();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dtSec = Math.Clamp((now - _lastAutoScrollTimestamp) / (double)Stopwatch.Frequency, 0.005, 0.05);
        _lastAutoScrollTimestamp = now;

        double speedPxPerSec = tier switch
        {
            TimelineAutoScrollTier.Slow => 180.0,
            TimelineAutoScrollTier.Medium => 420.0,
            TimelineAutoScrollTier.Fast => 820.0,
            _ => 0.0
        };

        double maxScroll = Math.Max(0.0, GetCanvasWidth() - _viewportWidth);
        double nextScroll = Math.Clamp(_viewportLeft + dir * speedPxPerSec * dtSec, 0.0, maxScroll);
        if (Math.Abs(nextScroll - _viewportLeft) > 0.1)
        {
            ScrollOffsetRequested?.Invoke(nextScroll);
            double clampedVpX = Math.Clamp(_lastPointerViewportX, 0.0, _viewportWidth);
            bool bypassSnap = EditTimelineControl.ResolveRealtimeModifiers(KeyModifiers.None).HasFlag(KeyModifiers.Shift);
            ApplyDragStepAtCanvasX(nextScroll + clampedVpX, vm, vm.CurrentTimelineProjection, bypassSnap);
        }
    }

    private static (TimelineAutoScrollTier Tier, int Direction) ComputeThreeTierAutoScroll(double vpX, double vpW)
    {
        const double innerZone = 26.0;
        if (vpX < innerZone)
        {
            double beyond = innerZone - vpX;
            if (beyond > 72.0) return (TimelineAutoScrollTier.Fast, -1);
            if (beyond > 26.0) return (TimelineAutoScrollTier.Medium, -1);
            return (TimelineAutoScrollTier.Slow, -1);
        }
        if (vpX > vpW - innerZone)
        {
            double beyond = vpX - (vpW - innerZone);
            if (beyond > 72.0) return (TimelineAutoScrollTier.Fast, 1);
            if (beyond > 26.0) return (TimelineAutoScrollTier.Medium, 1);
            return (TimelineAutoScrollTier.Slow, 1);
        }
        return (TimelineAutoScrollTier.None, 0);
    }

    private bool HitTestVideoClipEdge(TimelineProjection proj, double canvasX, out ProjectedVideoClip clip, out bool isStartEdge)
    {
        clip = default;
        isStartEdge = false;
        double bestDist = EdgeHitThresholdPx + 0.01;
        bool found = false;

        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double l = EffectiveUsToCanvasX(pc.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pc.TimelineEndUs);
            var (first, last) = GetVideoGroupBounds(proj, i);
            if (EffectiveUsToCanvasX(proj.VideoClips[last].TimelineEndUs) -
                EffectiveUsToCanvasX(proj.VideoClips[first].TimelineStartUs) < 14.0) continue;

            // 切缝左侧严格归左段右边缘 ]，切缝右侧严格归右段左边缘 [
            if (i == first && canvasX >= l - EdgeHitThresholdPx && canvasX <= l + EdgeHitThresholdPx)
            {
                bool onLeftSideOfSeam = i > 0 && canvasX < l;
                if (!onLeftSideOfSeam)
                {
                    double d = Math.Abs(canvasX - l);
                    if (d < bestDist) { bestDist = d; clip = pc; isStartEdge = true; found = true; }
                }
            }
            if (i == last && canvasX >= r - EdgeHitThresholdPx && canvasX <= r + EdgeHitThresholdPx)
            {
                bool onRightSideOfSeam = i < proj.VideoClips.Count - 1 && canvasX >= r;
                if (!onRightSideOfSeam)
                {
                    double d = Math.Abs(canvasX - r);
                    if (d < bestDist) { bestDist = d; clip = pc; isStartEdge = false; found = true; }
                }
            }
        }
        return found;
    }

    private bool HitTestAudioClipEdge(TimelineProjection proj, double canvasX, out ProjectedAudioClip clip, out bool isStartEdge)
    {
        clip = default;
        isStartEdge = false;
        double bestDist = EdgeHitThresholdPx + 0.01;
        bool found = false;

        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double l = EffectiveUsToCanvasX(pa.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pa.TimelineEndUs);
            bool nearLeft = Math.Abs(canvasX - l) <= EdgeHitThresholdPx;
            bool nearRight = Math.Abs(canvasX - r) <= EdgeHitThresholdPx;
            if (pa.Clip.IsSilenceSpacer || (!nearLeft && !nearRight)) continue;
            bool showLeft = true;
            bool showRight = true;
            long widthUs = pa.DurationUs;
            if (pa.Clip.LinkedVideoClipId is Guid owner && proj.FindVideoClip(owner) is { } video)
            {
                var (first, last) = GetVideoGroupBounds(proj, video.Index);
                showLeft = pa.TimelineStartUs == proj.VideoClips[first].TimelineStartUs;
                showRight = pa.TimelineEndUs == proj.VideoClips[last].TimelineEndUs;
                widthUs = proj.VideoClips[last].TimelineEndUs - proj.VideoClips[first].TimelineStartUs;
            }
            if (widthUs * GetPixelsPerUs() < 14.0) continue;

            if (showLeft && nearLeft)
            {
                bool onLeftSideOfSeam = i > 0 && canvasX < l;
                if (!onLeftSideOfSeam)
                {
                    double d = Math.Abs(canvasX - l);
                    if (d < bestDist) { bestDist = d; clip = pa; isStartEdge = true; found = true; }
                }
            }
            if (showRight && nearRight)
            {
                bool onRightSideOfSeam = i < proj.AudioClips.Count - 1 && canvasX >= r;
                if (!onRightSideOfSeam)
                {
                    double d = Math.Abs(canvasX - r);
                    if (d < bestDist) { bestDist = d; clip = pa; isStartEdge = false; found = true; }
                }
            }
        }
        return found;
    }

    private static Cursor GetDirectionalTrimCursor(bool isStartEdge)
    {
        try
        {
            if (isStartEdge)
                return _trimStartBracketCursor ??= CreateBracketTrimCursor(isStartEdge: true);
            return _trimEndBracketCursor ??= CreateBracketTrimCursor(isStartEdge: false);
        }
        catch
        {
            return new Cursor(StandardCursorType.SizeWestEast);
        }
    }

    /// <summary>
    /// 生成 PR 风格方向裁剪光标：左边缘 [→，右边缘 ←]（红/白高对比，零外部图片依赖）。
    /// </summary>
    private static Cursor CreateBracketTrimCursor(bool isStartEdge)
    {
        const int size = 24;
        var wb = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = wb.Lock())
        {
            byte[] buf = new byte[size * size * 4];
            void Plot(int x, int y, byte r, byte g, byte b, byte a = 255)
            {
                if (x < 0 || x >= size || y < 0 || y >= size) return;
                int off = (y * size + x) * 4;
                buf[off] = b; buf[off + 1] = g; buf[off + 2] = r; buf[off + 3] = a;
            }
            void FillRect(int x0, int y0, int w, int h, byte r, byte g, byte b)
            {
                for (int y = y0; y < y0 + h; y++)
                    for (int x = x0; x < x0 + w; x++)
                        Plot(x, y, r, g, b);
            }

            // 白色描边 + PR 红色主体 [ 或 ]
            if (isStartEdge)
            {
                // 外描边
                FillRect(6, 3, 4, 18, 255, 255, 255);
                FillRect(6, 3, 9, 4, 255, 255, 255);
                FillRect(6, 17, 9, 4, 255, 255, 255);
                // 红色主体 [
                FillRect(7, 4, 2, 16, 239, 68, 68);
                FillRect(7, 4, 7, 2, 239, 68, 68);
                FillRect(7, 18, 7, 2, 239, 68, 68);
                // 向右小箭头 →
                FillRect(12, 11, 7, 2, 255, 255, 255);
                FillRect(16, 9, 2, 6, 255, 255, 255);
                FillRect(18, 10, 2, 4, 255, 255, 255);
                FillRect(13, 11, 6, 2, 239, 68, 68);
            }
            else
            {
                // 外描边
                FillRect(14, 3, 4, 18, 255, 255, 255);
                FillRect(9, 3, 9, 4, 255, 255, 255);
                FillRect(9, 17, 9, 4, 255, 255, 255);
                // 红色主体 ]
                FillRect(15, 4, 2, 16, 239, 68, 68);
                FillRect(10, 4, 7, 2, 239, 68, 68);
                FillRect(10, 18, 7, 2, 239, 68, 68);
                // 向左小箭头 ←
                FillRect(5, 11, 7, 2, 255, 255, 255);
                FillRect(6, 9, 2, 6, 255, 255, 255);
                FillRect(4, 10, 2, 4, 255, 255, 255);
                FillRect(5, 11, 6, 2, 239, 68, 68);
            }

            Marshal.Copy(buf, 0, fb.Address, buf.Length);
        }
        return new Cursor(wb, new PixelPoint(12, 12));
    }

    private ProjectedVideoClip? HitTestVideoClip(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            double l = EffectiveUsToCanvasX(pc.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pc.TimelineEndUs);
            if (canvasX >= l - 2.0 && canvasX <= r + 2.0)
                return pc;
        }
        return null;
    }

    private ProjectedAudioClip? HitTestAudioClip(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double l = EffectiveUsToCanvasX(pa.TimelineStartUs);
            double r = EffectiveUsToCanvasX(pa.TimelineEndUs);
            if (canvasX >= l - 2.0 && canvasX <= r + 2.0)
                return pa;
        }
        return null;
    }

    private int ComputeReorderInsertIndex(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.VideoClips.Count;)
        {
            int last = GetVideoGroupBounds(proj, i).Last;
            double midX = (EffectiveUsToCanvasX(proj.VideoClips[i].TimelineStartUs) +
                EffectiveUsToCanvasX(proj.VideoClips[last].TimelineEndUs)) * 0.5;
            if (canvasX < midX)
                return i;
            i = last + 1;
        }
        return proj.VideoClips.Count;
    }

    private int ComputeAudioReorderInsertIndex(TimelineProjection proj, double canvasX)
    {
        for (int i = 0; i < proj.AudioClips.Count; i++)
        {
            var pa = proj.AudioClips[i];
            double midX = (EffectiveUsToCanvasX(pa.TimelineStartUs) + EffectiveUsToCanvasX(pa.TimelineEndUs)) * 0.5;
            if (canvasX < midX)
                return i;
        }
        return proj.AudioClips.Count;
    }

    private bool HitTestAnyClipEdge(TimelineProjection proj, Point pos)
    {
        if (pos.Y >= FilmstripTop && pos.Y <= FilmstripBottom)
            return HitTestVideoClipEdge(proj, pos.X, out _, out _);
        if (pos.Y >= WaveformTop && pos.Y <= WaveformBottom)
            return HitTestAudioClipEdge(proj, pos.X, out _, out _);
        return false;
    }

    private long ApplyMagneticSnap(long rawUs, TimelineProjection proj, EditViewModel vm, out double? snapGuideX, bool bypassSnap = false)
    {
        snapGuideX = null;
        if (bypassSnap)
            return rawUs;

        double rawX = EffectiveUsToCanvasX(rawUs);
        double bestDist = SnapThresholdPx + 0.01;
        long bestUs = rawUs;
        double? bestX = null;

        var snaps = proj.CollectSnapPointsUs();
        for (int i = 0; i < snaps.Count; i++)
        {
            double sx = EffectiveUsToCanvasX(snaps[i]);
            double d = Math.Abs(rawX - sx);
            if (d < bestDist)
            {
                bestDist = d;
                bestUs = snaps[i];
                bestX = sx;
            }
        }

        var cov = vm.GetEffectiveCoverMapping();
        if (cov.HasValue)
        {
            double cx = EffectiveUsToCanvasX(cov.Value.TimelineUs);
            double d = Math.Abs(rawX - cx);
            if (d < bestDist)
            {
                bestDist = d;
                bestUs = cov.Value.TimelineUs;
                bestX = cx;
            }
        }

        if (vm.IsOriginalCoverAvailable && vm.OriginalCoverFrameIndex >= 0)
        {
            var origCov = proj.MapSourceFrameToTimeline(vm.OriginalCoverFrameIndex, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs);
            if (origCov.HasValue)
            {
                double ox = EffectiveUsToCanvasX(origCov.Value.TimelineUs);
                double d = Math.Abs(rawX - ox);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestUs = origCov.Value.TimelineUs;
                    bestX = ox;
                }
            }
        }

        snapGuideX = bestX;
        return bestUs;
    }

    private long ApplyEdgeTrimMagneticSnap(
        long rawDeltaUs,
        long initialEdgeTimelineUs,
        double ppu,
        TimelineProjection proj,
        EditViewModel vm,
        bool isAudioTrack,
        bool bypassSnap,
        out double? snapGuideX)
    {
        snapGuideX = null;
        if (bypassSnap || ppu <= 0.0)
            return rawDeltaUs;

        long candidateTimelineUs = initialEdgeTimelineUs + rawDeltaUs;
        double candidateX = TrackHorizontalPadding + candidateTimelineUs * ppu;
        double bestDist = SnapThresholdPx + 0.01;
        long bestAnchorUs = candidateTimelineUs;
        double? bestX = null;

        void TryAnchor(long anchorUs)
        {
            double ax = TrackHorizontalPadding + anchorUs * ppu;
            double d = Math.Abs(candidateX - ax);
            if (d < bestDist)
            {
                bestDist = d;
                bestAnchorUs = anchorUs;
                bestX = ax;
            }
        }

        TryAnchor(_dragTrimInitialPlayheadUs);

        var cov = vm.GetEffectiveCoverMapping();
        if (cov.HasValue)
            TryAnchor(cov.Value.TimelineUs);

        if (vm.IsOriginalCoverAvailable && vm.OriginalCoverFrameIndex >= 0)
        {
            var origCov = proj.MapSourceFrameToTimeline(vm.OriginalCoverFrameIndex, vm.GetCachedTimelineFrameStartUs(), vm.TotalDurationUs);
            if (origCov.HasValue)
                TryAnchor(origCov.Value.TimelineUs);
        }

        if (!isAudioTrack)
        {
            for (int i = 0; i < proj.AudioClips.Count; i++)
            {
                var pa = proj.AudioClips[i];
                if (pa.Clip.LinkedVideoClipId == _dragClipId)
                    continue;
                TryAnchor(pa.TimelineStartUs);
                TryAnchor(pa.TimelineEndUs);
            }
        }
        else
        {
            for (int i = 0; i < proj.VideoClips.Count; i++)
            {
                var pv = proj.VideoClips[i];
                TryAnchor(pv.TimelineStartUs);
                TryAnchor(pv.TimelineEndUs);
            }
        }

        if (bestX.HasValue)
        {
            snapGuideX = bestX;
            return bestAnchorUs - initialEdgeTimelineUs;
        }
        return rawDeltaUs;
    }

    private double GetViewportX(PointerEventArgs e)
    {
        if (_viewportReference != null)
            return e.GetPosition(_viewportReference).X;
        return e.GetPosition(this).X - _viewportLeft;
    }

    private void CapturePointerSafe(IPointer pointer)
    {
        try
        {
            _capturedPointer = pointer;
            pointer.Capture(this);
        }
        catch { }
    }

    private void ReleaseCaptureSafe()
    {
        if (_capturedPointer != null)
        {
            try { _capturedPointer.Capture(null); } catch { }
            _capturedPointer = null;
        }
    }

    private Bitmap? TryGetExternalImageBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string cacheKey = path.ToLowerInvariant();
        if (_externalImageThumbCache.TryGetValue(cacheKey, out var cached))
        {
            _externalImageLastUsedEpoch[cacheKey] = _renderPassEpoch;
            return cached;
        }

        // Zero synchronous disk I/O or decoding inside Render(); schedule bounded async decode off-thread.
        _externalImageThumbCache[cacheKey] = null;
        _externalImageLastUsedEpoch[cacheKey] = _renderPassEpoch;
        int expectedGen = _externalCacheGeneration;
        string capturedPath = path;
        string capturedKey = cacheKey;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                var decoded = await MediaImageDecoder.DecodeAsync(capturedPath, 180, default).ConfigureAwait(false);
                if (decoded != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (expectedGen != _externalCacheGeneration || VisualRoot == null)
                        {
                            decoded.Bitmap.Dispose();
                            return;
                        }
                        if (_externalImageThumbCache.TryGetValue(capturedKey, out var existing))
                            existing?.Dispose();
                        _externalImageThumbCache[capturedKey] = decoded.Bitmap;
                        _externalImageThumbLru.Remove(capturedKey);
                        _externalImageThumbLru.AddFirst(capturedKey);

                        // Evict only entries NOT drawn in the latest render pass so >48 visible frames never thrash.
                        if (_externalImageThumbLru.Count > MaxExternalImageThumbs)
                        {
                            var node = _externalImageThumbLru.Last;
                            while (node != null && _externalImageThumbLru.Count > MaxExternalImageThumbs)
                            {
                                var prev = node.Previous;
                                string oldKey = node.Value;
                                bool usedInLatestPass = _externalImageLastUsedEpoch.TryGetValue(oldKey, out int ep) && ep == _renderPassEpoch;
                                if (!usedInLatestPass && !string.Equals(oldKey, capturedKey, StringComparison.Ordinal))
                                {
                                    _externalImageThumbLru.Remove(node);
                                    _externalImageLastUsedEpoch.Remove(oldKey);
                                    if (_externalImageThumbCache.Remove(oldKey, out var oldBmp))
                                        oldBmp?.Dispose();
                                }
                                node = prev;
                            }
                        }
                        InvalidateVisual();
                    });
                }
            }
            catch { }
        });
        return null;
    }

    private Bitmap? TryGetOrRequestExternalVideoThumb(string? assetPath, long srcUs, long sourceDurationUs)
    {
        if (string.IsNullOrWhiteSpace(assetPath))
            return null;

        const int bucketCount = 4;
        long total = Math.Max(1L, sourceDurationUs);
        int bucket = Math.Clamp((int)((double)Math.Clamp(srcUs, 0L, total) / total * bucketCount), 0, bucketCount - 1);
        string normPath = assetPath.ToLowerInvariant();
        var key = (normPath, bucket);

        if (_externalVideoThumbCache.TryGetValue(key, out var cached))
            return cached;

        if (_externalVideoThumbPending.Add(key))
        {
            int expectedGen = _externalCacheGeneration;
            long sampleUs = (long)Math.Round((bucket + 0.5) / bucketCount * total);
            string capturedPath = assetPath;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                ExtractedBgraFrame? frame = null;
                try
                {
                    if (File.Exists(capturedPath))
                    {
                        frame = NativeVideoFrameExtractor.TryExtractFrameBgra32(
                            capturedPath, sampleUs, -1, maxDimension: 240, exactSeek: false);
                    }
                }
                catch { }

                Dispatcher.UIThread.Post(() =>
                {
                    _externalVideoThumbPending.Remove(key);
                    if (expectedGen != _externalCacheGeneration || VisualRoot == null)
                    {
                        frame?.Bitmap.Dispose();
                        return;
                    }
                    if (_externalVideoThumbCache.TryGetValue(key, out var old))
                        old?.Dispose();
                    _externalVideoThumbCache[key] = frame?.Bitmap;
                    InvalidateVisual();
                });
            });
        }

        // 若当前分桶尚未就绪，先回退同视频已缓存的任意一帧避免纯灰闪烁
        for (int b = 0; b < bucketCount; b++)
        {
            if (_externalVideoThumbCache.TryGetValue((normPath, b), out var fallback) && fallback != null)
                return fallback;
        }
        return null;
    }

    private void ClearExternalImageCache()
    {
        _externalCacheGeneration++;
        foreach (var kv in _externalImageThumbCache)
            kv.Value?.Dispose();
        _externalImageThumbCache.Clear();
        _externalImageLastUsedEpoch.Clear();
        _externalImageThumbLru.Clear();

        foreach (var kv in _externalVideoThumbCache)
            kv.Value?.Dispose();
        _externalVideoThumbCache.Clear();
        _externalVideoThumbPending.Clear();
    }

    private static double SampleSpectrumPeak(IReadOnlyList<float> peaks, double u0, double u1)
    {
        int n = peaks.Count;
        if (n <= 0) return 0.0;
        if (n == 1) return Math.Clamp(peaks[0], 0.0f, 1.0f);

        double f0 = Math.Clamp(u0, 0.0, 1.0) * (n - 1);
        double f1 = Math.Clamp(u1, 0.0, 1.0) * (n - 1);
        int i0 = (int)Math.Floor(f0);
        int i1 = (int)Math.Floor(f1);
        if (i1 > i0)
        {
            float maxVal = 0f;
            int end = Math.Min(n - 1, i1);
            for (int i = Math.Max(0, i0); i <= end; i++)
                if (peaks[i] > maxVal) maxVal = peaks[i];
            return Math.Clamp(maxVal, 0.0f, 1.0f);
        }

        double fm = (f0 + f1) * 0.5;
        int lo = Math.Clamp((int)Math.Floor(fm), 0, n - 1);
        int hi = Math.Min(n - 1, lo + 1);
        double t = fm - lo;
        return Math.Clamp(peaks[lo] * (1.0 - t) + peaks[hi] * t, 0.0, 1.0);
    }

    private static Rect ComputeAspectFillSourceRect(Bitmap bmp, double destW, double destH)
    {
        double sw = bmp.PixelSize.Width;
        double sh = bmp.PixelSize.Height;
        if (sw <= 0 || sh <= 0 || destW <= 0 || destH <= 0)
            return new Rect(0, 0, sw, sh);

        double srcAspect = sw / sh;
        double dstAspect = destW / destH;
        if (srcAspect > dstAspect)
        {
            double cropW = sh * dstAspect;
            return new Rect((sw - cropW) * 0.5, 0, cropW, sh);
        }
        double cropH = sw / dstAspect;
        return new Rect(0, (sh - cropH) * 0.5, sw, cropH);
    }

    private static Color BrushColorKey(IBrush brush) =>
        brush is ISolidColorBrush sb ? sb.Color : default;

    private FormattedText GetOrCreateRulerText(string text, bool isDark, IBrush brush)
    {
        var key = (text, isDark, BrushColorKey(brush));
        if (!_rulerTextCache.TryGetValue(key, out var ft))
        {
            ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiTypeface, LpbTypography.Micro, brush);
            if (_rulerTextCache.Count > 256) _rulerTextCache.Clear();
            _rulerTextCache[key] = ft;
        }
        return ft;
    }

    private FormattedText GetOrCreateBadgeText(string text, bool isDark, IBrush brush)
    {
        var key = (text, isDark, BrushColorKey(brush));
        if (!_badgeTextCache.TryGetValue(key, out var ft))
        {
            ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, UiSemiBoldTypeface, LpbTypography.Micro, brush);
            if (_badgeTextCache.Count > 256) _badgeTextCache.Clear();
            _badgeTextCache[key] = ft;
        }
        return ft;
    }

    private static StreamGeometry CreateUnitPlayheadCapGeometry()
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        c.BeginFigure(new Point(-5.5, 1.0), true);
        c.LineTo(new Point(5.5, 1.0));
        c.LineTo(new Point(5.5, 7.0));
        c.LineTo(new Point(0.0, 12.5));
        c.LineTo(new Point(-5.5, 7.0));
        c.EndFigure(true);
        return g;
    }

    private static StreamGeometry CreateUnitFivePointStarGeometry()
    {
        var g = new StreamGeometry();
        using var c = g.Open();
        const double innerR = 0.44;
        for (int i = 0; i < 10; i++)
        {
            double angle = -Math.PI * 0.5 + i * Math.PI / 5.0;
            double r = (i & 1) == 0 ? 1.0 : innerR;
            var pt = new Point(Math.Cos(angle) * r, Math.Sin(angle) * r);
            if (i == 0) c.BeginFigure(pt, true);
            else c.LineTo(pt);
        }
        c.EndFigure(true);
        return g;
    }

    private static Palette CreatePalette(bool isDark)
    {
        Color sysAccent = LpbSystemAccent.ResolveAccentColor(isDarkOverride: isDark);
        var accent = new SolidColorBrush(sysAccent);
        var replacedBadgeBg = new SolidColorBrush(Color.FromArgb(215, sysAccent.R, sysAccent.G, sysAccent.B));
        var dropInsertPen = new Pen(accent, 2.5);
        var frameDropTint = new SolidColorBrush(Color.FromArgb(64, sysAccent.R, sysAccent.G, sysAccent.B));
        var frameSelectedTint = new SolidColorBrush(Color.FromArgb(30, sysAccent.R, sysAccent.G, sysAccent.B));

        if (isDark)
        {
            return new Palette(
                TrackBg: new SolidColorBrush(Color.FromRgb(22, 24, 29)),
                RulerBg: new SolidColorBrush(Color.FromRgb(28, 31, 38)),
                RulerBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)), 1.0),
                RulerMajorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)), 1.0),
                RulerMinorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)), 1.0),
                RulerTextBrush: new SolidColorBrush(Color.FromArgb(190, 226, 232, 240)),
                PlaceholderEven: new SolidColorBrush(Color.FromRgb(38, 42, 50)),
                PlaceholderOdd: new SolidColorBrush(Color.FromRgb(33, 37, 44)),
                ClipIdleBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), 1.0),
                ClipHoverBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)), 1.25),
                ClipSelectedBorderPen: new Pen(accent, 2.0),
                LinkedAudioBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(150, sysAccent.R, sysAccent.G, sysAccent.B)), 1.25),
                ClipHandleBrush: new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                ClipHandleGripPen: new Pen(new SolidColorBrush(Color.FromRgb(30, 41, 59)), 1.0),
                StaticClipBadgeBg: new SolidColorBrush(Color.FromArgb(195, 15, 23, 42)),
                StaticClipBadgeFg: Brushes.White,
                ReorderGhostFill: new SolidColorBrush(Color.FromArgb(90, sysAccent.R, sysAccent.G, sysAccent.B)),
                ReorderInsertPen: dropInsertPen,
                CurrentPinFill: new SolidColorBrush(Color.FromRgb(245, 158, 11)),
                PinStrokePen: new Pen(new SolidColorBrush(Color.FromRgb(24, 24, 27)), 1.2),
                StarFill: Brushes.White,
                AudioTrackBg: new SolidColorBrush(Color.FromRgb(27, 35, 44)),
                AudioMutedBg: new SolidColorBrush(Color.FromRgb(34, 36, 42)),
                AudioGridLinePen: new Pen(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), 1.0),
                AudioEmptyTextBrush: new SolidColorBrush(Color.FromArgb(140, 203, 213, 225)),
                WaveformActive: new SolidColorBrush(Color.FromRgb(45, 212, 191)),
                WaveformPeakCap: new SolidColorBrush(Color.FromRgb(153, 246, 228)),
                WaveformClipAccent: new SolidColorBrush(Color.FromRgb(251, 146, 60)),
                WaveformDimmed: new SolidColorBrush(Color.FromArgb(75, 148, 163, 184)),
                WaveformBaselinePen: new Pen(new SolidColorBrush(Color.FromArgb(55, 148, 163, 184)), 1.0),
                HoverGhostPen: new Pen(new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)), 1.0),
                SnapGuidePen: new Pen(new SolidColorBrush(Color.FromArgb(220, 250, 204, 21)), 1.25),
                PlayheadSpanTint: new SolidColorBrush(Color.FromArgb(46, sysAccent.R, sysAccent.G, sysAccent.B)),
                PlayheadSpanBarBrush: accent,
                PlayheadFill: new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                PlayheadLinePen: new Pen(new SolidColorBrush(Color.FromRgb(248, 250, 252)), 1.5),
                PlayheadHaloPen: new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 3.5),
                PlayheadCapStrokePen: new Pen(new SolidColorBrush(Color.FromRgb(15, 23, 42)), 1.0),
                ReplacedBadgeBg: replacedBadgeBg,
                DropInsertPen: dropInsertPen,
                FrameDropTintBrush: frameDropTint,
                FrameSelectedTintBrush: frameSelectedTint);
        }

        return new Palette(
            TrackBg: new SolidColorBrush(Color.FromRgb(243, 245, 248)),
            RulerBg: new SolidColorBrush(Color.FromRgb(249, 250, 252)),
            RulerBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(28, 15, 23, 42)), 1.0),
            RulerMajorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(110, 15, 23, 42)), 1.0),
            RulerMinorTickPen: new Pen(new SolidColorBrush(Color.FromArgb(48, 15, 23, 42)), 1.0),
            RulerTextBrush: new SolidColorBrush(Color.FromRgb(71, 85, 105)),
            PlaceholderEven: new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            PlaceholderOdd: new SolidColorBrush(Color.FromRgb(217, 224, 233)),
            ClipIdleBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(48, 15, 23, 42)), 1.0),
            ClipHoverBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(130, 15, 23, 42)), 1.25),
            ClipSelectedBorderPen: new Pen(accent, 2.0),
            LinkedAudioBorderPen: new Pen(new SolidColorBrush(Color.FromArgb(145, sysAccent.R, sysAccent.G, sysAccent.B)), 1.25),
            ClipHandleBrush: Brushes.White,
            ClipHandleGripPen: new Pen(new SolidColorBrush(Color.FromRgb(51, 65, 85)), 1.0),
            StaticClipBadgeBg: new SolidColorBrush(Color.FromArgb(195, 15, 23, 42)),
            StaticClipBadgeFg: Brushes.White,
            ReorderGhostFill: new SolidColorBrush(Color.FromArgb(75, sysAccent.R, sysAccent.G, sysAccent.B)),
            ReorderInsertPen: dropInsertPen,
            CurrentPinFill: new SolidColorBrush(Color.FromRgb(217, 119, 6)),
            PinStrokePen: new Pen(Brushes.White, 1.2),
            StarFill: Brushes.White,
            AudioTrackBg: new SolidColorBrush(Color.FromRgb(233, 242, 247)),
            AudioMutedBg: new SolidColorBrush(Color.FromRgb(234, 237, 241)),
            AudioGridLinePen: new Pen(new SolidColorBrush(Color.FromArgb(24, 15, 23, 42)), 1.0),
            AudioEmptyTextBrush: new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            WaveformActive: new SolidColorBrush(Color.FromRgb(13, 148, 136)),
            WaveformPeakCap: new SolidColorBrush(Color.FromRgb(45, 212, 191)),
            WaveformClipAccent: new SolidColorBrush(Color.FromRgb(234, 88, 12)),
            WaveformDimmed: new SolidColorBrush(Color.FromArgb(80, 100, 116, 139)),
            WaveformBaselinePen: new Pen(new SolidColorBrush(Color.FromArgb(55, 100, 116, 139)), 1.0),
            HoverGhostPen: new Pen(new SolidColorBrush(Color.FromArgb(70, 15, 23, 42)), 1.0),
            SnapGuidePen: new Pen(new SolidColorBrush(Color.FromRgb(217, 119, 6)), 1.25),
            PlayheadSpanTint: new SolidColorBrush(Color.FromArgb(42, sysAccent.R, sysAccent.G, sysAccent.B)),
            PlayheadSpanBarBrush: accent,
            PlayheadFill: new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            PlayheadLinePen: new Pen(new SolidColorBrush(Color.FromRgb(15, 23, 42)), 1.5),
            PlayheadHaloPen: new Pen(new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), 3.5),
            PlayheadCapStrokePen: new Pen(Brushes.White, 1.0),
            ReplacedBadgeBg: replacedBadgeBg,
            DropInsertPen: dropInsertPen,
            FrameDropTintBrush: frameDropTint,
            FrameSelectedTintBrush: frameSelectedTint);
    }
}
