using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Common;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Controls.Editor;

public partial class EditTimelineControl : UserControl
{
    private const double ZoomGeometricStepRatio = 1.28;
    private const double MinZoom = EditTimelineCanvas.MinZoomFactor;
    private const double MaxZoom = EditTimelineCanvas.MaxZoomFactor;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    private EditViewModel? _vm;
    private string? _lastDocPath;
    private bool _isSyncingZoomSlider;
    private bool _isSyncingDisplayModeRadios;
    private bool _isSyncingVolumeSlider;
    private bool _isDraggingVolumeSlider;
    private Guid? _volumeDragClipId;
    private IPointer? _volumePointer;
    private double _volumeThumbGrabOffset;
    private bool _volumeSnappedToOriginal;

    public event Action? UserSeekStarted;
    public event Action<TimelineHoverLoupeInfo?>? HoverLoupeChanged;

    public EditTimelineCanvas CanvasControl => TimelineCanvas;

    public EditTimelineControl()
    {
        InitializeComponent();

        TimelineCanvas.Focusable = true;
        TimelineCanvas.ViewportReference = TimelineScrollViewer;
        TimelineCanvas.UserSeekStarted += () => UserSeekStarted?.Invoke();
        TimelineCanvas.HoverReadoutChanged += OnHoverReadoutChanged;
        TimelineCanvas.HoverLoupeChanged += info => HoverLoupeChanged?.Invoke(info);
        TimelineCanvas.ScrollOffsetRequested += OnScrollOffsetRequested;
        TimelineCanvas.VideoClipContextMenuRequested += OnVideoClipContextMenuRequested;
        TimelineCanvas.AudioClipContextMenuRequested += OnAudioClipContextMenuRequested;
        TimelineCanvas.FrameGridContextMenuRequested += OnFrameGridContextMenuRequested;
        TimelineCanvas.FrameDurationRequested += ShowHoldFlyout;
        TimelineVolumeSlider.AddHandler(InputElement.PointerPressedEvent, OnVolumePointerPressed, RoutingStrategies.Tunnel, true);
        TimelineVolumeSlider.AddHandler(InputElement.PointerMovedEvent, OnVolumePointerMoved, RoutingStrategies.Tunnel, true);
        TimelineVolumeSlider.AddHandler(InputElement.PointerReleasedEvent, OnVolumePointerReleased, RoutingStrategies.Tunnel, true);
        TimelineVolumeSlider.AddHandler(InputElement.PointerCaptureLostEvent, OnVolumeCaptureLost, RoutingStrategies.Bubble, true);
        TimelineVolumeSlider.ValueChanged += OnVolumeChanged;

        AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnTimelineCardTunnelWheelChanged,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        DetachedFromVisualTree += (_, _) => HoverLoupeChanged?.Invoke(null);

        TimelineScrollViewer.ScrollChanged += (_, _) => UpdateCanvasViewport(prefetchTiles: true);
        TimelineToolbar.SizeChanged += OnToolbarGroupSizeChanged;
        EditTools.SizeChanged += OnToolbarGroupSizeChanged;
        ViewTools.SizeChanged += OnToolbarGroupSizeChanged;
        SelectionInfoHost.SizeChanged += (_, e) =>
        {
            double available = e.NewSize.Width;
            TimelineSelectionText.IsVisible = available >= 145;
            CompactSelectionText.IsVisible = available is >= 50 and < 145;
        };
        TrackHostGrid.SizeChanged += (_, e) =>
        {
            ApplyCompactToolbarLayout(e.NewSize.Width);
            SyncCanvasWidth();
            UpdateZoomVisuals();
            UpdateCanvasViewport(prefetchTiles: true);
        };

        DataContextChanged += (_, _) => BindViewModel(DataContext as EditViewModel);
        LocalizationService.Instance.LanguageChanged += (_, _) => UpdateLocalizedLabels();
        UpdateLocalizedLabels();
    }

    /// <summary>
    /// 分段对数缩放映射：滑块 [0.0 .. 0.5] 平滑映射 [0.15x .. 1.0x] 全局总览，
    /// [0.5 .. 1.0] 平滑映射 [1.0x .. 16.0x] 逐帧精修，彻底解决线性滑块一拉就飞的问题。
    /// </summary>
    internal static double SliderToZoom(double sliderValue)
    {
        double t = Math.Clamp(sliderValue, 0.0, 1.0);
        if (t <= 0.5)
        {
            double u = t / 0.5;
            return MinZoom * Math.Pow(1.0 / MinZoom, u);
        }
        else
        {
            double u = (t - 0.5) / 0.5;
            return Math.Pow(MaxZoom, u);
        }
    }

    internal static double ZoomToSlider(double zoomFactor)
    {
        double z = Math.Clamp(zoomFactor, MinZoom, MaxZoom);
        if (z <= 1.0)
        {
            return 0.5 * (Math.Log(z / MinZoom) / Math.Log(1.0 / MinZoom));
        }
        else
        {
            return 0.5 + 0.5 * (Math.Log(z) / Math.Log(MaxZoom));
        }
    }

    internal static KeyModifiers ResolveRealtimeModifiers(KeyModifiers eventMods)
    {
        KeyModifiers mods = eventMods;
        if (OperatingSystem.IsWindows())
        {
            if ((GetKeyState(VK_CONTROL) & 0x8000) != 0) mods |= KeyModifiers.Control;
            if ((GetKeyState(VK_MENU) & 0x8000) != 0) mods |= KeyModifiers.Alt;
            if ((GetKeyState(VK_SHIFT) & 0x8000) != 0) mods |= KeyModifiers.Shift;
        }
        return mods;
    }

    private void OnTimelineCardTunnelWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_vm == null || !_vm.HasEffectiveMotionVideo || _vm.TimelineFrames.Count == 0)
            return;

        double dy = e.Delta.Y;
        double dx = e.Delta.X;
        if (Math.Abs(dy) < 0.001 && Math.Abs(dx) < 0.001)
            return;

        KeyModifiers mods = ResolveRealtimeModifiers(e.KeyModifiers);
        double viewportW = GetEffectiveViewportWidth();

        if (mods.HasFlag(KeyModifiers.Control))
        {
            // 逐帧精修模式禁用缩放（固定正方形画格），Ctrl+滚轮亦不缩放
            if (TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional)
            {
                e.Handled = true;
                return;
            }

            double pointerVpX = TimelineScrollViewer.IsVisible
                ? Math.Clamp(e.GetPosition(TimelineScrollViewer).X, 0.0, viewportW)
                : viewportW * 0.5;
            double wheelTicks = Math.Abs(dy) > 0.001 ? dy : dx;
            double targetZoom = TimelineCanvas.ZoomFactor * Math.Pow(1.24, wheelTicks);
            SetZoomFactorAnchored(targetZoom, pointerVpX);
            e.Handled = true;
            return;
        }

        if (TimelineCanvas.Bounds.Width > viewportW + 1.0)
        {
            bool isFrames = TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional;
            bool fastMod = mods.HasFlag(KeyModifiers.Alt) || mods.HasFlag(KeyModifiers.Shift);
            double speed = isFrames
                ? (fastMod ? 360.0 : 240.0)
                : (fastMod ? 180.0 : 120.0);
            double hSpeed = isFrames ? 140.0 : 90.0;
            double scrollDelta = Math.Abs(dx) > 0.01 ? -dx * hSpeed : -dy * speed;
            OnHorizontalScrollDeltaRequested(scrollDelta);
        }

        e.Handled = true;
    }

    // Keep the mode switch accessible when the localized actions no longer fit in one row.
    private void OnToolbarGroupSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        double width = TimelineToolbar.Bounds.Width;
        if (width <= 0) return;
        bool wrap = EditTools.DesiredSize.Width + ViewTools.DesiredSize.Width
            + 2 * TimelineToolbar.ColumnSpacing > width;
        if (wrap == (Grid.GetRow(ViewTools) == 1)) return;

        Grid.SetRow(ViewTools, wrap ? 1 : 0);
        Grid.SetColumn(ViewTools, wrap ? 0 : 2);
        Grid.SetColumnSpan(ViewTools, wrap ? 3 : 1);
        ViewTools.Margin = wrap ? new Thickness(0, 0, 0, 6) : default;
    }

    private void ApplyCompactToolbarLayout(double width)
    {
        if (width <= 0) return;

        bool isFrames = TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional;
        bool zh = LocalizationService.Instance.IsChineseUi;
        bool compactZoom = width < (zh ? 1040 : 1140);
        TimelineZoomHost.IsVisible = !isFrames && !compactZoom;
        CompactZoomHost.IsVisible = !isFrames && compactZoom;
        // 优先保留动作文字和音量范围，先收起重复说明文字的图标。
        TrimStartIcon.IsVisible = TrimEndIcon.IsVisible = width >= (zh ? 850 : 930);
        bool compactHold = width < (zh ? 845 : 965);
        FrameClockIcon.IsVisible = !compactHold;
        FrameDurationButton.Width = compactHold ? 114 : 136;
        VolumeScopeText.IsVisible = width >= (zh ? 780 : 950);
        CompactVolumeScopeText.IsVisible = !VolumeScopeText.IsVisible;
        TimelineVolumeButton.Width = VolumeScopeText.IsVisible ? (zh ? 136 : 176) : (zh ? 110 : 126);
        ZoomSlider.Width = width >= 1100 ? 72 : 52;
    }

    private void UpdateLocalizedLabels()
    {
        ApplyCompactToolbarLayout(TrackHostGrid.Bounds.Width);
        UpdateDisplayModeVisual();
        UpdateZoomVisuals();
    }

    private void UpdateDisplayModeVisual()
    {
        bool isFrames = TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional;
        _isSyncingDisplayModeRadios = true;
        try
        {
            ModeTimeRadio.IsChecked = !isFrames;
            ModeFramesRadio.IsChecked = isFrames;
        }
        finally
        {
            _isSyncingDisplayModeRadios = false;
        }
    }

    private double _frameScroll, _timeScroll;

    private void ApplyDisplayModeSwitch(TimelineDisplayMode targetMode)
    {
        if (TimelineCanvas.DisplayMode == targetMode)
        {
            UpdateDisplayModeVisual();
            return;
        }

        if (TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional)
            _frameScroll = TimelineScrollViewer.Offset.X;
        else _timeScroll = TimelineScrollViewer.Offset.X;
        TimelineCanvas.SetDisplayMode(targetMode);
        TimelineScrollViewer.AllowAutoHide = (targetMode != TimelineDisplayMode.FrameProportional);
        if (_vm != null)
            _vm.IsFrameGridMode = (targetMode == TimelineDisplayMode.FrameProportional);
        ApplyCompactToolbarLayout(TrackHostGrid.Bounds.Width);
        UpdateDisplayModeVisual();
        SyncCanvasWidth();
        UpdateZoomVisuals();
        SetScrollOffsetDirect(targetMode == TimelineDisplayMode.FrameProportional ? _frameScroll : _timeScroll);
        ScrollPlayheadIntoView();
        TimelineCanvas.InvalidateVisual();
    }

    private void ScrollPlayheadIntoView()
    {
        if (_vm == null)
            return;
        double x = TimelineCanvas.EffectiveUsToCanvasX(_vm.PlayheadEffectiveUs);
        double vpW = GetEffectiveViewportWidth();
        if (x >= TimelineScrollViewer.Offset.X + 8 && x <= TimelineScrollViewer.Offset.X + vpW - 8) return;
        double maxScroll = Math.Max(0.0, TimelineCanvas.GetCanvasWidth() - vpW);
        SetScrollOffsetDirect(Math.Clamp(x - vpW * 0.5, 0.0, maxScroll));
    }

    private void OnModeTimeClicked(object? sender, RoutedEventArgs e)
    {
        if (_isSyncingDisplayModeRadios) return;
        ApplyDisplayModeSwitch(TimelineDisplayMode.FitToWidth);
    }

    private void OnModeFramesClicked(object? sender, RoutedEventArgs e)
    {
        if (_isSyncingDisplayModeRadios) return;
        ApplyDisplayModeSwitch(TimelineDisplayMode.FrameProportional);
    }

    private void BindViewModel(EditViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm))
            return;

        if (_vm != null)
        {
            _vm.TimelineVisualStateChanged -= OnVmVisualChanged;
            _vm.RequestScrollToFrame -= ScrollFrameIntoView;
            _vm.RequestScrollToPlayhead -= ScrollPlayheadIntoView;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }

        _vm = vm;
        TimelineCanvas.AttachViewModel(vm);

        if (_vm != null)
        {
            ApplyDisplayModeSwitch(_vm.IsFrameGridMode ? TimelineDisplayMode.FrameProportional : TimelineDisplayMode.FitToWidth);
            _vm.TimelineVisualStateChanged += OnVmVisualChanged;
            _vm.RequestScrollToFrame += ScrollFrameIntoView;
            _vm.RequestScrollToPlayhead += ScrollPlayheadIntoView;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }

        RefreshVisuals();
    }

    public void SyncPlaybackVisual(TimeSpan position)
    {
        TimelineCanvas.SyncPlaybackPosition(position);

        if (_vm is { IsTimelinePlaying: true, EffectiveTimelineDurationUs: > 0 } && !TimelineCanvas.IsPointerDragging)
        {
            double viewportW = GetEffectiveViewportWidth();
            double canvasW = TimelineCanvas.GetCanvasWidth();
            if (canvasW > viewportW + 1.0)
            {
                long posUs = Math.Max(0L, position.Ticks / 10L);
                double playheadX = TimelineCanvas.EffectiveUsToCanvasX(posUs);
                double curOffset = TimelineScrollViewer.Offset.X;
                double nextOffset = TimelineInteractionStateMachine.ComputePlaybackPageScrollOffset(
                    curOffset, viewportW, canvasW, playheadX);
                if (Math.Abs(nextOffset - curOffset) > 0.5)
                    SetScrollOffsetDirect(nextOffset);
            }
        }
    }

    public void ClearPlaybackVisual()
    {
        TimelineCanvas.SyncPlaybackPosition(null);
    }

    public void AdjustZoom(double delta)
    {
        if (_vm == null || !_vm.HasTimelineFrames || TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional)
            return;
        double viewportW = GetEffectiveViewportWidth();
        double playheadX = TimelineCanvas.EffectiveUsToCanvasX(_vm.PlayheadEffectiveUs);
        double anchorX = Math.Clamp(playheadX - TimelineScrollViewer.Offset.X, 0.0, viewportW);
        SetZoomFactorAnchored(TimelineCanvas.ZoomFactor + delta, anchorX);
    }

    public void PanHorizontallyByStep(int direction)
    {
        if (_vm == null || !_vm.HasTimelineFrames || direction == 0) return;
        double viewportW = GetEffectiveViewportWidth();
        if (TimelineCanvas.Bounds.Width <= viewportW + 1.0) return;
        OnHorizontalScrollDeltaRequested(direction * Math.Max(64.0, viewportW * 0.15));
    }

    public void ScrollFrameIntoView(TimelineFrame frame)
    {
        if (_vm == null || _vm.TimelineFrames.Count == 0)
            return;

        double viewportW = GetEffectiveViewportWidth();
        double canvasW = TimelineCanvas.GetCanvasWidth();
        if (canvasW <= viewportW + 1.0)
        {
            TimelineCanvas.InvalidateVisual();
            return;
        }

        double x = TimelineCanvas.EffectiveUsToCanvasX(_vm.PlayheadEffectiveUs);
        double curOffset = TimelineScrollViewer.Offset.X;
        double nextOffset = TimelineInteractionStateMachine.ComputeMinimalRevealScrollOffset(
            curOffset, viewportW, x - 12.0, x + 12.0, canvasW, edgePaddingPx: 28.0);
        if (Math.Abs(nextOffset - curOffset) > 0.5)
            TimelineScrollViewer.Offset = new Vector(nextOffset, 0);
        UpdateCanvasViewport(prefetchTiles: true);
    }

    public void RefreshVisuals()
    {
        UpdateToolbarIcons();
        UpdateDisplayModeVisual();
        UpdateZoomVisuals();
        UpdateEmptyState();
        SyncCanvasWidth();
        UpdateCanvasViewport(prefetchTiles: true);
        TimelineCanvas.InvalidateVisual();
    }

    private void OnVmVisualChanged()
    {
        UpdateEmptyState();
        UpdateToolbarIcons();
        SyncCanvasWidth();
        UpdateZoomVisuals();
        TimelineCanvas.InvalidateVisual();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm == null) return;
        string? name = e.PropertyName;
        if (name == nameof(EditViewModel.IsFrameGridMode))
            ApplyDisplayModeSwitch(_vm.IsFrameGridMode ? TimelineDisplayMode.FrameProportional : TimelineDisplayMode.FitToWidth);
        if (name is nameof(EditViewModel.TimelineVolumePercent) or nameof(EditViewModel.DraftVolumePercent) or nameof(EditViewModel.DraftRemoveAudio))
            SyncAudioControls();
        if (name == nameof(EditViewModel.CurrentDocument))
        {
            string? nextPath = _vm.CurrentDocument?.PrimaryPath;
            if (!string.Equals(_lastDocPath, nextPath, StringComparison.OrdinalIgnoreCase))
            {
                _lastDocPath = nextPath;
                TimelineCanvas.ResetForNewDocument();
                TimelineCanvas.SyncPlaybackPosition(null);
                TimelineScrollViewer.Offset = new Vector(0, 0);
                HoverLoupeChanged?.Invoke(null);
            }
            RefreshVisuals();
        }
        else if (name is nameof(EditViewModel.IsTimelinePlaying) or
                 nameof(EditViewModel.SelectedVideoClipId) or nameof(EditViewModel.SelectedAudioClipId) or
                 nameof(EditViewModel.EffectiveTimelineDurationUs) or nameof(EditViewModel.IsTargetAudioClipMuted) or
                 nameof(EditViewModel.IsPlayheadOnEffectiveCover))
        {
            if (!_vm.IsTimelinePlaying)
                TimelineCanvas.SyncPlaybackPosition(null);
            else
                HoverLoupeChanged?.Invoke(null);
            UpdateToolbarIcons();
            if (name == nameof(EditViewModel.EffectiveTimelineDurationUs))
                UpdateZoomVisuals();
            TimelineCanvas.InvalidateVisual();
        }
        else if (name is nameof(EditViewModel.HasTimelineFrames) or nameof(EditViewModel.IsTimelineLoading) or
                 nameof(EditViewModel.HasEffectiveMotionVideo))
        {
            RefreshVisuals();
        }
    }

    private void UpdateToolbarIcons()
    {
        if (_vm == null) return;
        SyncAudioControls();
        SetCoverIcon.IconVariant = _vm.IsCurrentCoverFrame
            ? IconVariant.Filled
            : IconVariant.Regular;
    }

    private void SyncAudioControls()
    {
        if (_vm == null) return;
        if (_isDraggingVolumeSlider) return;
        _isSyncingVolumeSlider = true;
        int percent = _vm.TimelineVolumePercent;
        TimelineVolumeSlider.Value = percent;
        UpdateVolumeReadout(percent);
        _isSyncingVolumeSlider = false;
    }

    private void UpdateVolumeReadout(int percent)
    {
        TimelineVolumeText.Text = $"{percent}%";
        VolumePercentText.Text = _vm?.CanAdjustTimelineVolume == true ? TimelineVolumeText.Text : "—";
        VolumeIcon.Symbol = percent == 0 ? Symbol.SpeakerMute : Symbol.Speaker2;
    }

    private void OnMuteVolumeClicked(object? sender, RoutedEventArgs e) => TimelineVolumeSlider.Value = 0;
    private void OnResetVolumeClicked(object? sender, RoutedEventArgs e) => TimelineVolumeSlider.Value = 100;

    private void OnVolumePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm?.CanAdjustTimelineVolume != true || _volumePointer != null ||
            !e.GetCurrentPoint(TimelineVolumeSlider).Properties.IsLeftButtonPressed ||
            TimelineVolumeSlider.FindDescendantOfType<Track>() is not { Thumb: { } thumb } track)
            return;

        double trackX = e.GetPosition(track).X;
        double thumbWidth = thumb.Bounds.Width;
        double travel = track.Bounds.Width - thumbWidth;
        if (travel <= 0) return;
        double thumbCenter = (thumbWidth / 2) + (TimelineVolumeSlider.Value / TimelineVolumeSlider.Maximum) * travel;
        _volumeThumbGrabOffset = Math.Abs(trackX - thumbCenter) <= thumbWidth / 2 ? trackX - thumbCenter : 0;
        _volumeDragClipId = _vm.TimelineVolumeClipId;
        _volumeSnappedToOriginal = TimelineVolumeSlider.Value == 100;
        _volumePointer = e.Pointer;
        _isDraggingVolumeSlider = true;
        TimelineVolumeSlider.Focus();
        e.Pointer.Capture(TimelineVolumeSlider);
        SetVolumeFromPointer(e);
        e.Handled = true;
    }

    private void OnVolumePointerMoved(object? sender, PointerEventArgs e)
    {
        if (_volumePointer != e.Pointer) return;
        SetVolumeFromPointer(e);
        e.Handled = true;
    }

    private void OnVolumePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_volumePointer != e.Pointer) return;
        SetVolumeFromPointer(e);
        EndVolumeDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnVolumeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_volumePointer == e.Pointer) EndVolumeDrag();
    }

    private void SetVolumeFromPointer(PointerEventArgs e)
    {
        if (TimelineVolumeSlider.FindDescendantOfType<Track>() is not { Thumb: { } thumb } track) return;
        double travel = track.Bounds.Width - thumb.Bounds.Width;
        if (travel <= 0) return;
        double x = e.GetPosition(track).X - _volumeThumbGrabOffset;
        double distance = Math.Abs(x - track.Bounds.Width / 2);
        // A wider release radius keeps the thumb from flickering at the edge of the detent.
        _volumeSnappedToOriginal = distance <= (_volumeSnappedToOriginal ? 7.0 : 4.0);
        double fraction = Math.Clamp((x - thumb.Bounds.Width / 2) / travel, 0.0, 1.0);
        TimelineVolumeSlider.Value = _volumeSnappedToOriginal ? 100 : Math.Round(fraction * 200);
    }

    private void EndVolumeDrag()
    {
        if (!_isDraggingVolumeSlider) return;
        _isDraggingVolumeSlider = false;
        _volumePointer = null;
        _vm?.CommitTimelineVolume((int)Math.Round(TimelineVolumeSlider.Value), _volumeDragClipId);
        SyncAudioControls();
    }

    private void OnVolumeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSyncingVolumeSlider || _vm?.CanAdjustTimelineVolume != true) return;
        int percent = (int)Math.Round(e.NewValue);
        UpdateVolumeReadout(percent);
        if (!_isDraggingVolumeSlider)
            _vm.CommitTimelineVolume(percent, _vm.TimelineVolumeClipId);
        else if (!_volumeDragClipId.HasValue)
            _vm.PreviewExportVolumePercent(percent);
    }

    private void UpdateZoomVisuals()
    {
        double zoom = TimelineCanvas.ZoomFactor;
        int zoomPct = (int)Math.Round(zoom * 100.0);
        string zoomText = $"{zoomPct}%";
        ZoomPercentText.Text = zoomText;
        CompactZoomResetText.Text = zoomText;

        bool isZh = LocalizationService.Instance.IsChineseUi;
        ToolTip.SetTip(
            ZoomSlider,
            isZh
                ? $"时间轴缩放：{zoomText}（Ctrl+滚轮缩放 · 双击恢复默认比例）"
                : $"Timeline scale: {zoomText} (Ctrl+Wheel · Double-click to reset)");

        double targetSliderVal = ZoomToSlider(zoom);
        _isSyncingZoomSlider = true;
        try
        {
            if (Math.Abs(ZoomSlider.Value - targetSliderVal) > 0.002)
                ZoomSlider.Value = targetSliderVal;
        }
        finally
        {
            _isSyncingZoomSlider = false;
        }

        bool hasFrames = _vm?.HasTimelineFrames == true;
        bool isFitted = hasFrames && TimelineCanvas.IsFittedToViewport();
        bool isDefault100 = Math.Abs(zoom - 1.0) <= 0.015;
        bool canOut = hasFrames && zoom > MinZoom + 0.001;
        bool canIn = hasFrames && zoom < MaxZoom - 0.001;

        string action = ResourceService.GetString(isFitted && !isDefault100 ? "EditTimeline_ResetZoom" : "EditTimeline_FitWidth");
        ZoomFitToggleButton.Content = CompactZoomFitToggleButton.Content = action;

        string toggleTip;
        if (isFitted && !isDefault100)
        {
            toggleTip = isZh
                ? $"当前已适合宽度 ({zoomText}) · 点击切换至 100%"
                : $"Fitted to width ({zoomText}) · Click for 100%";
        }
        else if (isFitted)
        {
            toggleTip = isZh
                ? "当前为 100%（已适合宽度）"
                : "Currently at 100% (fitted to width)";
        }
        else
        {
            toggleTip = isZh
                ? $"当前缩放 {zoomText} · 点击切换至适合宽度 (\\)"
                : $"Current scale {zoomText} · Click to fit width (\\)";
        }
        ToolTip.SetTip(ZoomFitToggleButton, toggleTip);
        ToolTip.SetTip(CompactZoomFitToggleButton, toggleTip);

        ZoomOutButton.IsEnabled = canOut;
        ZoomInButton.IsEnabled = canIn;
        ZoomSlider.IsEnabled = hasFrames;
        ZoomFitToggleButton.IsEnabled = hasFrames && !(isFitted && isDefault100);
        CompactZoomOutButton.IsEnabled = canOut;
        CompactZoomInButton.IsEnabled = canIn;
        CompactZoomFitToggleButton.IsEnabled = ZoomFitToggleButton.IsEnabled;
    }

    private void UpdateEmptyState()
    {
        bool isLoading = _vm?.IsTimelineLoading == true;
        bool showEmpty = _vm == null || !_vm.HasEffectiveMotionVideo || (!_vm.HasTimelineFrames && !isLoading);
        EmptyStateContainer.IsVisible = showEmpty;
        TimelineScrollViewer.IsVisible = !showEmpty && !isLoading;
        if (showEmpty || isLoading)
        {
            HoverReadoutPill.IsVisible = false;
            HoverLoupeChanged?.Invoke(null);
        }
    }

    private double GetEffectiveViewportWidth()
    {
        if (TimelineScrollViewer.Viewport.Width > 10.0) return TimelineScrollViewer.Viewport.Width;
        if (TrackHostGrid.Bounds.Width > 10.0) return TrackHostGrid.Bounds.Width;
        return 480.0;
    }

    private void SyncCanvasWidth()
    {
        TimelineCanvas.UpdateViewport(TimelineScrollViewer.Offset.X, GetEffectiveViewportWidth());
        double w = TimelineCanvas.GetCanvasWidth();
        if (double.IsNaN(TimelineCanvas.Width) || Math.Abs(TimelineCanvas.Width - w) > 0.5)
            TimelineCanvas.Width = w;
    }

    private void UpdateCanvasViewport(bool prefetchTiles = false)
    {
        TimelineCanvas.UpdateViewport(TimelineScrollViewer.Offset.X, GetEffectiveViewportWidth());
        if (prefetchTiles)
            TimelineCanvas.RequestVisibleTilePrefetch();
    }

    private void SetZoomFactorAnchored(double requestedZoom, double anchorViewportX)
    {
        if (_vm == null || !_vm.HasTimelineFrames) return;
        double oldZoom = TimelineCanvas.ZoomFactor;
        double nextZoom = Math.Clamp(requestedZoom, MinZoom, MaxZoom);
        if (Math.Abs(nextZoom - oldZoom) < 0.001) return;

        double viewportW = GetEffectiveViewportWidth();
        double oldOffset = TimelineScrollViewer.Offset.X;
        double anchorCanvasX = oldOffset + anchorViewportX;
        long anchorUs = TimelineCanvas.CanvasXToEffectiveUs(anchorCanvasX);

        TimelineCanvas.SetZoomFactor(nextZoom);
        double newW = TimelineCanvas.GetCanvasWidth();
        TimelineCanvas.Width = newW;

        double newAnchorCanvasX = TimelineCanvas.EffectiveUsToCanvasX(anchorUs);
        double maxScroll = Math.Max(0.0, newW - viewportW);
        double nextOffset = Math.Clamp(newAnchorCanvasX - anchorViewportX, 0.0, maxScroll);
        TimelineScrollViewer.Offset = new Vector(nextOffset, 0);

        UpdateZoomVisuals();
        UpdateCanvasViewport(prefetchTiles: true);
    }

    private void AnchorZoomAtPlayhead(double targetZoom)
    {
        if (_vm == null || !_vm.HasTimelineFrames) return;
        double viewportW = GetEffectiveViewportWidth();
        double playheadX = TimelineCanvas.EffectiveUsToCanvasX(_vm.PlayheadEffectiveUs);
        double anchorX = Math.Clamp(playheadX - TimelineScrollViewer.Offset.X, 0.0, viewportW);
        SetZoomFactorAnchored(targetZoom, anchorX);
    }

    private void OnHorizontalScrollDeltaRequested(double deltaX)
    {
        double maxScroll = Math.Max(0.0, TimelineCanvas.Bounds.Width - GetEffectiveViewportWidth());
        double next = Math.Clamp(TimelineScrollViewer.Offset.X + deltaX, 0.0, maxScroll);
        SetScrollOffsetDirect(next);
    }

    private void OnScrollOffsetRequested(double targetOffsetX)
    {
        double maxScroll = Math.Max(0.0, TimelineCanvas.Bounds.Width - GetEffectiveViewportWidth());
        double next = Math.Clamp(targetOffsetX, 0.0, maxScroll);
        SetScrollOffsetDirect(next);
    }

    private void SetScrollOffsetDirect(double nextOffset)
    {
        if (Math.Abs(TimelineScrollViewer.Offset.X - nextOffset) > 0.05)
            TimelineScrollViewer.Offset = new Vector(nextOffset, 0);
        UpdateCanvasViewport(prefetchTiles: true);
    }

    private void OnHoverReadoutChanged(string? text)
    {
        HoverReadoutText.Text = text ?? string.Empty;
        HoverReadoutPill.IsVisible = !string.IsNullOrWhiteSpace(text);
    }


    private void OnZoomSliderValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSyncingZoomSlider || _vm == null || !_vm.HasTimelineFrames)
            return;
        double targetZoom = SliderToZoom(e.NewValue);
        if (Math.Abs(targetZoom - TimelineCanvas.ZoomFactor) > 0.002)
            AnchorZoomAtPlayhead(targetZoom);
    }

    private void OnZoomSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm == null || !_vm.HasTimelineFrames)
            return;
        OnZoomResetClicked(sender, e);
        e.Handled = true;
    }

    public void FitTimelineToViewport()
    {
        if (TimelineCanvas.FitToViewport())
        {
            SyncCanvasWidth();
            TimelineScrollViewer.Offset = new Vector(0, 0);
            UpdateZoomVisuals();
            UpdateCanvasViewport(prefetchTiles: true);
        }
    }

    private void OnZoomFitToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || !_vm.HasTimelineFrames)
            return;

        bool isFitted = TimelineCanvas.IsFittedToViewport();
        bool isDefault100 = Math.Abs(TimelineCanvas.ZoomFactor - 1.0) <= 0.015;
        if (isFitted && !isDefault100)
        {
            AnchorZoomAtPlayhead(1.0);
        }
        else
        {
            FitTimelineToViewport();
        }
    }

    private void OnZoomOutClicked(object? sender, RoutedEventArgs e)
    {
        AnchorZoomAtPlayhead(TimelineCanvas.ZoomFactor / ZoomGeometricStepRatio);
    }

    private void OnZoomInClicked(object? sender, RoutedEventArgs e)
    {
        AnchorZoomAtPlayhead(TimelineCanvas.ZoomFactor * ZoomGeometricStepRatio);
    }

    private void OnZoomResetClicked(object? sender, RoutedEventArgs e)
    {
        TimelineCanvas.ResetZoomToDefault100();
        SyncCanvasWidth();
        UpdateZoomVisuals();
        UpdateCanvasViewport(prefetchTiles: true);
    }

    private void OnVideoClipContextMenuRequested(ProjectedVideoClip clip, long clickEffectiveUs, Point canvasPos)
    {
        if (_vm == null) return;
        bool isZh = LocalizationService.Instance.IsChineseUi;
        var menu = new MenuFlyout();

        menu.Items.Add(new MenuItem
        {
            Header = _vm.SetCoverButtonLabel,
            Command = _vm.ChooseCoverFrameCommand,
            IsEnabled = _vm.CanMarkSelectedFrameAsCover
        });
        if (_vm.HasEffectiveCoverPhoto)
            menu.Items.Add(new MenuItem
            {
                Header = _vm.SetCoverPositionLabel,
                Command = _vm.SetCoverPositionCommand,
                IsEnabled = _vm.CanSetCoverPosition
            });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "在播放头处分割片段 (Ctrl+B / S)" : "Split Clip at Playhead (Ctrl+B / S)",
            Command = _vm.SplitAtPlayheadCommand,
            IsEnabled = _vm.CanSplitAtPlayhead
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "将片段起点裁至播放头 ([ / I)" : "Trim Clip Start to Playhead ([ / I)",
            Command = _vm.TrimClipStartToPlayheadCommand,
            IsEnabled = _vm.CanTrimClipStartToPlayhead
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "将片段终点裁至播放头 (] / O)" : "Trim Clip End to Playhead (] / O)",
            Command = _vm.TrimClipEndToPlayheadCommand,
            IsEnabled = _vm.CanTrimClipEndToPlayhead
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "波纹删除此片段 (Delete)" : "Ripple Delete Clip (Delete)",
            Command = _vm.DeleteSelectedClipCommand,
            IsEnabled = _vm.CanDeleteSelectedClip
        });
        if (_vm.CanToggleMuteSelectedAudioClip)
        {
            menu.Items.Add(new MenuItem
            {
                Header = _vm.IsTargetAudioClipMuted
                    ? (isZh ? "取消静音此片段音频 (Shift+M)" : "Unmute Clip Audio (Shift+M)")
                    : (isZh ? "静音此片段音频 (Shift+M)" : "Mute Clip Audio (Shift+M)"),
                Command = _vm.ToggleMuteSelectedAudioClipCommand
            });
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "在播放头插入定格片段 (0.5s)" : "Insert Freeze Clip at Playhead (0.5s)",
            Command = _vm.InsertFreezeFrameClipAtPlayheadCommand,
            IsEnabled = _vm.HasTimelineFrames
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "在播放头插入外部图片片段…" : "Insert External Image Clip…",
            Command = _vm.InsertExternalImageClipAtPlayheadCommand,
            IsEnabled = _vm.HasTimelineFrames
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "在播放头拼接外部视频片段…" : "Splice External Video Clip…",
            Command = _vm.InsertExternalVideoClipAtPlayheadCommand,
            IsEnabled = _vm.HasTimelineFrames
        });

        if (_vm.HasModifiedTimelineClips)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = _vm.ResetTimelineLabel,
                Command = _vm.ResetAllTimelineClipsCommand
            });
        }

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }

    private void OnAudioClipContextMenuRequested(ProjectedAudioClip clip, long clickEffectiveUs, Point canvasPos)
    {
        if (_vm == null) return;
        bool isZh = LocalizationService.Instance.IsChineseUi;
        var menu = new MenuFlyout();

        if (!clip.Clip.IsSilenceSpacer)
        {
            var adjustVolume = new MenuItem
            {
                Header = isZh ? "调整音量…" : "Adjust Volume…",
                IsEnabled = _vm.HasEditableTimelineAudio && !_vm.DraftRemoveAudio
            };
            adjustVolume.Click += (_, _) =>
            {
                _vm?.SelectAudioClip(clip.Clip.ClipId);
                menu.Hide();
                Dispatcher.UIThread.Post(() =>
                {
                    if (_vm?.TimelineVolumeClipId == clip.Clip.ClipId &&
                        _vm.CanAdjustTimelineVolume && TimelineVolumeButton.Flyout is { } flyout)
                        flyout.ShowAt(TimelineVolumeButton);
                });
            };
            menu.Items.Add(adjustVolume);
            menu.Items.Add(new MenuItem
            {
                Header = clip.Clip.IsMuted
                    ? (isZh ? "取消静音此音频段 (Shift+M)" : "Unmute Audio Clip (Shift+M)")
                    : (isZh ? "静音此音频段 (Shift+M)" : "Mute Audio Clip (Shift+M)"),
                Command = _vm.ToggleMuteSelectedAudioClipCommand
            });
        }

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }

    private void OnFrameGridContextMenuRequested(int sliceIndex, Point canvasPos)
    {
        if (_vm == null) return;
        bool isZh = LocalizationService.Instance.IsChineseUi;
        var menu = new MenuFlyout();

        menu.Items.Add(new MenuItem
        {
            Header = _vm.SetCoverButtonLabel,
            Command = _vm.ChooseCoverFrameCommand,
            IsEnabled = _vm.CanMarkSelectedFrameAsCover
        });
        if (_vm.HasEffectiveCoverPhoto)
            menu.Items.Add(new MenuItem
            {
                Header = _vm.SetCoverPositionLabel,
                Command = _vm.SetCoverPositionCommand,
                IsEnabled = _vm.CanSetCoverPosition
            });
        var timing = new MenuItem { Header = _vm.FrameTimeLabel + "…" };
        timing.Click += (_, _) => Dispatcher.UIThread.Post(ShowHoldFlyout);
        menu.Items.Add(timing);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "选择本地图片替换此帧画面…" : "Replace Frame with Image…",
            Command = _vm.ReplaceSelectedFrameWithImageCommand,
            IsEnabled = _vm.CanReplaceSelectedFrame
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "还原当前帧的画面替换" : "Revert Frame Replacement",
            Command = _vm.RevertExternalFrameEditCommand,
            IsEnabled = _vm.CanRevertCurrentFrameReplacement
        });
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "在此帧后插入外部图片…" : "Insert Image After Frame…",
            Command = _vm.InsertExternalImageAfterSelectedFrameCommand,
            IsEnabled = _vm.HasTimelineFrames
        });
        menu.Items.Add(new MenuItem
        {
            Header = _vm.HasMultiFrameSliceSelection
                ? (isZh ? $"波纹删除所选 {_vm.SelectedFrameSliceIndices.Count} 帧 (Delete)" : $"Delete {_vm.SelectedFrameSliceIndices.Count} Selected Frames (Delete)")
                : (isZh ? "波纹删除此帧 (Delete)" : "Delete Frame (Delete)"),
            Command = _vm.DeleteSelectedFrameSlicesCommand,
            IsEnabled = _vm.CanDeleteSelectedFrameSlices
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "复制此帧" : "Duplicate frame",
            Command = _vm.DuplicateSelectedFrameCommand,
            IsEnabled = !_vm.HasMultiFrameSliceSelection
        });
        if (_vm.CanSwapSelectedFrames)
        {
            menu.Items.Add(new MenuItem
            {
                Header = isZh ? "交换所选两帧的位置" : "Swap the two selected frames",
                Command = _vm.SwapSelectedFramesCommand
            });
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString(_vm.HasMultiFrameSliceSelection
                ? "EditPage_ExportSelectedFrames" : "EditPage_ExportFrame.Text"),
            Command = _vm.HasMultiFrameSliceSelection ? _vm.ExportAllFramesCommand : _vm.ExportCurrentFrameCommand,
            IsEnabled = _vm.HasMultiFrameSliceSelection ? _vm.CanExportMultiFrame : _vm.CanExportCurrentFrame
        });

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }
}
