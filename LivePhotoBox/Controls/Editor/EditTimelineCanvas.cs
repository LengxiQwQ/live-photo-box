using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using LivePhotoBox.Controls.Editor.Timeline;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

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
    string? OverrideImagePath = null)
{
    public TimelineHoverLoupeInfo(
        int frameIndex,
        string caption,
        double viewportX,
        string? badgeText = null,
        bool isDeletedBadge = false,
        string? overrideImagePath = null)
        : this(frameIndex, viewportX, caption, badgeText, isDeletedBadge, overrideImagePath)
    {
    }
}

/// <summary>
/// 剪映式片段波纹时间轴画布控件（薄控制壳）：
/// 编排 <see cref="TimelineLayout"/>、<see cref="TimelinePalette"/>、<see cref="TimelineThumbnailStore"/>、
/// <see cref="TimelineRenderer"/>、<see cref="TimelinePointerController"/> 与 <see cref="TimelineDropHandler"/>。
/// </summary>
public sealed class EditTimelineCanvas : Control
{
    public const double CanvasHeightDip = TimelineLayout.CanvasHeightDip;
    public const double BasePixelsPerSecond = TimelineLayout.BasePixelsPerSecond;
    public const double MinZoomFactor = TimelineLayout.MinZoomFactor;
    public const double MaxZoomFactor = TimelineLayout.MaxZoomFactor;

    private readonly TimelineThumbnailStore _thumbnailStore;
    private readonly TimelineRenderer _renderer;
    private readonly TimelinePointerController _pointerController;
    private readonly TimelineDropHandler _dropHandler;

    private EditViewModel? _viewModel;
    private double _viewportLeft;
    private double _viewportWidth = 480.0;
    private double _zoomFactor = 1.0;
    private bool _needsInitialFit = true;
    private TimelineDisplayMode _displayMode = TimelineDisplayMode.FitToWidth;
    private TimeSpan? _livePlaybackPosition;
    private Visual? _viewportReference;

    public double ZoomFactor => _zoomFactor;
    public TimelineDisplayMode DisplayMode => _displayMode;
    public bool IsPointerDragging => _pointerController.IsPointerDragging;

    internal EditViewModel? ViewModel => _viewModel;
    internal double ViewportLeft => _viewportLeft;
    internal double ViewportWidth => _viewportWidth;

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

    public EditTimelineCanvas()
    {
        Height = CanvasHeightDip;
        ClipToBounds = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias);
        TextOptions.SetBaselinePixelAlignment(this, BaselinePixelAlignment.Aligned);
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.MediumQuality);

        _thumbnailStore = new TimelineThumbnailStore(() => VisualRoot != null, InvalidateVisual);
        _renderer = new TimelineRenderer(_thumbnailStore);
        _pointerController = new TimelinePointerController(this);
        _dropHandler = new TimelineDropHandler(this);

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

    public void SetDisplayMode(TimelineDisplayMode mode)
    {
        if (_displayMode == mode)
            return;
        _displayMode = mode;
        _dropHandler.ClearPreview();
        InvalidateVisual();
    }

    public void ResetForNewDocument()
    {
        _zoomFactor = 1.0;
        _needsInitialFit = true;
        _pointerController.CancelActiveDrag();
        _dropHandler.ClearPreview();
        _thumbnailStore.Clear();
        InvalidateVisual();
    }

    public bool FitToViewport()
    {
        long effUs = TimelineLayout.GetEffectiveTotalUs(_viewModel);
        if (!TimelineLayout.TryComputeFitZoomFactor(effUs, _viewportWidth, _displayMode, out double fitZoom))
            return false;

        _zoomFactor = fitZoom;
        _needsInitialFit = false;
        InvalidateVisual();
        return true;
    }

    public bool IsFittedToViewport()
    {
        long effUs = TimelineLayout.GetEffectiveTotalUs(_viewModel);
        if (!TimelineLayout.TryComputeFitZoomFactor(effUs, _viewportWidth, _displayMode, out double fitZoom))
            return false;
        return Math.Abs(_zoomFactor - fitZoom) < 0.001;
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
        if (_needsInitialFit &&
            TimelineLayout.GetEffectiveTotalUs(_viewModel) > 0L &&
            _viewportWidth > TimelineLayout.TrackHorizontalPadding * 2.0 + 10.0)
        {
            if (FitToViewport())
                return;
        }
        InvalidateVisual();
    }

    public void SyncPlaybackPosition(TimeSpan? position)
    {
        _livePlaybackPosition = position;
        InvalidateVisual();
    }

    public double GetCanvasWidth() =>
        TimelineLayout.GetCanvasWidth(_viewModel, _displayMode, _zoomFactor, _viewportWidth);

    public double EffectiveUsToCanvasX(long effectiveUs) =>
        TimelineLayout.EffectiveUsToCanvasX(effectiveUs, _viewModel, _displayMode, _zoomFactor);

    public long CanvasXToEffectiveUs(double canvasX) =>
        TimelineLayout.CanvasXToEffectiveUs(canvasX, _viewModel, _displayMode, _zoomFactor, _viewportWidth);

    public Bitmap? TryGetExternalImageThumb(string? path) =>
        _thumbnailStore.TryGetExternalImageThumb(path);

    public void CancelActiveDrag() =>
        _pointerController.CancelActiveDrag();

    public void RequestVisibleTilePrefetch()
    {
        var vm = _viewModel;
        if (vm == null || !vm.HasEffectiveMotionVideo || vm.TimelineFrames.Count == 0)
            return;

        var proj = vm.CurrentTimelineProjection;
        long[] pts = vm.GetCachedTimelineFrameStartUs();
        double tileAspect = Math.Clamp(vm.EffectiveVideoAspectRatio, 0.55, 2.2);
        double tileW = Math.Max(28.0, TimelineLayout.FilmstripHeight * tileAspect);
        var indices = new HashSet<int>();

        if (_displayMode == TimelineDisplayMode.FrameProportional)
        {
            var slices = TimelineLayout.GetFrameGridSlices(vm);
            if (slices.Count > 0)
            {
                int first = Math.Max(0, (int)Math.Floor((_viewportLeft - TimelineLayout.TrackHorizontalPadding) / TimelineLayout.FrameGridPitch) - 4);
                int last = Math.Min(slices.Count - 1, (int)Math.Ceiling((_viewportLeft + _viewportWidth - TimelineLayout.TrackHorizontalPadding) / TimelineLayout.FrameGridPitch) + 4);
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
                    int fIdx = TimelineMath.FindNearestFrameIndex(pts, srcUs);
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

    internal double GetRenderScaling() =>
        TopLevel.GetTopLevel(this)?.RenderScaling is > 0.0 and double scale ? scale : 1.0;

    internal void RaiseUserSeekStarted() => UserSeekStarted?.Invoke();
    internal void RaiseHoverReadoutChanged(string? text) => HoverReadoutChanged?.Invoke(text);
    internal void RaiseHoverLoupeChanged(TimelineHoverLoupeInfo? info) => HoverLoupeChanged?.Invoke(info);
    internal void RaiseVideoClipContextMenuRequested(ProjectedVideoClip clip, long clickEffectiveUs, Point canvasPos) =>
        VideoClipContextMenuRequested?.Invoke(clip, clickEffectiveUs, canvasPos);
    internal void RaiseAudioClipContextMenuRequested(ProjectedAudioClip clip, long clickEffectiveUs, Point canvasPos) =>
        AudioClipContextMenuRequested?.Invoke(clip, clickEffectiveUs, canvasPos);
    internal void RaiseFrameGridContextMenuRequested(int sliceIndex, Point canvasPos) =>
        FrameGridContextMenuRequested?.Invoke(sliceIndex, canvasPos);
    internal void RaiseFrameDurationRequested() => FrameDurationRequested?.Invoke();
    internal void RaiseScrollOffsetRequested(double offsetX) => ScrollOffsetRequested?.Invoke(offsetX);

    private void OnSystemAccentChanged(object? sender, EventArgs e)
    {
        _thumbnailStore.ClearTextCaches();
        InvalidateVisual();
    }

    private void OnLanguageChanged(object? sender, string language)
    {
        _thumbnailStore.ClearTextCaches();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LpbSystemAccent.AccentChanged -= OnSystemAccentChanged;
        LpbSystemAccent.AccentChanged += OnSystemAccentChanged;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LpbSystemAccent.AccentChanged -= OnSystemAccentChanged;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        _pointerController.CancelActiveDrag();
        _pointerController.StopAutoScrollTimer();
        _dropHandler.ClearPreview();
        _thumbnailStore.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsNaN(Width) ? GetCanvasWidth() : Width;
        double h = double.IsNaN(Height) ? CanvasHeightDip : Height;
        return new Size(Math.Max(0.0, w), Math.Max(0.0, h));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        return new Size(Math.Max(0.0, finalSize.Width), Math.Max(0.0, finalSize.Height));
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var state = new TimelineRenderState(
            CanvasWidth: Bounds.Width,
            ViewportLeft: _viewportLeft,
            ViewportWidth: _viewportWidth,
            ZoomFactor: _zoomFactor,
            DisplayMode: _displayMode,
            IsDark: ActualThemeVariant == ThemeVariant.Dark,
            LivePlaybackPosition: _livePlaybackPosition,
            DragKind: _pointerController.DragKind,
            DragClipId: _pointerController.DragClipId,
            DragOrigClipIndex: _pointerController.DragOrigClipIndex,
            DragCurrentCanvasX: _pointerController.DragCurrentCanvasX,
            DragGrabOffsetX: _pointerController.DragGrabOffsetX,
            ReorderDraggingActive: _pointerController.ReorderDraggingActive,
            ReorderTargetIndex: _pointerController.ReorderTargetIndex,
            DraggedFrameSliceIndices: _pointerController.DraggedFrameSliceIndices,
            HoverCanvasX: _pointerController.HoverCanvasX,
            HoveredVideoClipId: _pointerController.HoveredVideoClipId,
            HoveredAudioClipId: _pointerController.HoveredAudioClipId,
            HoveredEdgeClipId: _pointerController.HoveredEdgeClipId,
            HoveredEdgeIsStart: _pointerController.HoveredEdgeIsStart,
            HoveredEdgeIsAudio: _pointerController.HoveredEdgeIsAudio,
            ActiveSnapGuideX: _pointerController.ActiveSnapGuideX,
            HoveredFrameSliceIndex: _pointerController.HoveredFrameSliceIndex,
            ImageDropBoundary: _dropHandler.ImageDropBoundary,
            DragDropHoverSliceIndex: _dropHandler.DragDropHoverSliceIndex,
            ContinuousDropCanvasX: _dropHandler.ContinuousDropCanvasX);

        _renderer.Render(context, _viewModel, in state);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _pointerController.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointerController.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _pointerController.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _pointerController.OnPointerCaptureLost(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointerController.OnPointerExited(e);
    }

    private void OnCanvasDragOver(object? sender, DragEventArgs e) => _dropHandler.OnDragOver(e);
    private void OnCanvasDragLeave(object? sender, DragEventArgs e) => _dropHandler.OnDragLeave(e);
    private void OnCanvasDrop(object? sender, DragEventArgs e) => _dropHandler.OnDrop(e);
}
