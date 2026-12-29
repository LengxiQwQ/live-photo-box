using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Common;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.ViewModels.Editor;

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
    private bool _vmSubscribed;
    private string? _lastDocPath;
    private bool _isSyncingZoomSlider;
    private bool _isSyncingDisplayModeRadios;
    private bool _isSyncingVolumeSlider;
    private bool _isDraggingVolumeSlider;
    private Guid? _volumeDragClipId;
    private IPointer? _volumePointer;
    private double _volumeThumbGrabOffset;
    private bool _volumeSnappedToOriginal;
    private double _frameScroll;
    private double _timeScroll;
    private DispatcherTimer? _prefetchDebounceTimer;
    private bool _languageHooked;

    public event Action? UserSeekStarted;
    public event Action<TimelineHoverLoupeInfo?>? HoverLoupeChanged;

    public EditTimelineCanvas CanvasControl => TimelineCanvas;

    public double ViewportWidth => TimelineScrollViewer.Viewport.Width;

    public Bitmap? TryGetCachedExternalImageThumb(string? path) =>
        TimelineCanvas.TryGetExternalImageThumb(path);

    public void AttachViewModel(EditViewModel? vm) => BindViewModel(vm);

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

        // FIX 14: Clear focus off ZoomSlider and TimelineVolumeSlider on pointer release / capture loss
        // so Left/Right/Home/End immediately step frames instead of moving the slider.
        ZoomSlider.AddHandler(InputElement.PointerReleasedEvent, OnZoomSliderPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        ZoomSlider.AddHandler(InputElement.PointerCaptureLostEvent, OnZoomSliderCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);

        TimelineVolumeSlider.AddHandler(InputElement.PointerPressedEvent, OnVolumePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        TimelineVolumeSlider.AddHandler(InputElement.PointerMovedEvent, OnVolumePointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        TimelineVolumeSlider.AddHandler(InputElement.PointerReleasedEvent, OnVolumePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        TimelineVolumeSlider.AddHandler(InputElement.PointerCaptureLostEvent, OnVolumeCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        TimelineVolumeSlider.ValueChanged += OnVolumeChanged;

        AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnTimelineCardTunnelWheelChanged,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        AttachedToVisualTree += OnControlAttached;
        DetachedFromVisualTree += OnControlDetached;

        TimelineScrollViewer.ScrollChanged += (_, e) =>
        {
            UpdateCanvasViewport(prefetchTiles: true);
            if (e.ViewportDelta.X != 0) UpdateZoomVisuals();
        };

        TimelineToolbar.SizeChanged += OnToolbarGroupSizeChanged;
        EditTools.SizeChanged += OnToolbarGroupSizeChanged;
        ViewTools.SizeChanged += OnToolbarGroupSizeChanged;
        SelectionInfoHost.SizeChanged += (_, e) => UpdateSelectionInfoVisibility(e.NewSize.Width);
        TrackHostGrid.SizeChanged += (_, e) =>
        {
            ApplyCompactToolbarLayout(e.NewSize.Width);
            SyncCanvasWidth();
            UpdateZoomVisuals();
            UpdateCanvasViewport(prefetchTiles: true);
        };

        DataContextChanged += (_, _) => BindViewModel(DataContext as EditViewModel);
        UpdateLocalizedLabels();
    }

    private void OnControlAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (!_languageHooked)
        {
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            _languageHooked = true;
        }
        if (_vm != null && !_vmSubscribed)
        {
            SubscribeViewModel(_vm);
            RefreshVisuals();
        }
        UpdateLocalizedLabels();
    }

    private void OnControlDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        HoverLoupeChanged?.Invoke(null);
        _prefetchDebounceTimer?.Stop();
        UnsubscribeViewModel(_vm);
        if (_languageHooked)
        {
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            _languageHooked = false;
        }
    }

    private void OnLanguageChanged(object? sender, string language) => UpdateLocalizedLabels();

    /// <summary>
    /// 分段对数缩放映射：滑块 [0.0 .. 0.5] 平滑映射 [0.15x .. 1.0x] 全局总览，
    /// [0.5 .. 1.0] 平滑映射 [1.0x .. 16.0x] 逐帧精修。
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
            return 0.5 * (Math.Log(z / MinZoom) / Math.Log(1.0 / MinZoom));
        return 0.5 + 0.5 * (Math.Log(z) / Math.Log(MaxZoom));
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
        if (_vm == null || !_vm.HasEffectiveMotionVideo || _vm.Timeline.TimelineFrames.Count == 0)
            return;

        double dy = e.Delta.Y;
        double dx = e.Delta.X;
        if (Math.Abs(dy) < 0.001 && Math.Abs(dx) < 0.001)
            return;

        KeyModifiers mods = ResolveRealtimeModifiers(e.KeyModifiers);
        double viewportW = GetEffectiveViewportWidth();

        if (mods.HasFlag(KeyModifiers.Control))
        {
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

    // FIX 15: Narrow-width toolbar wrap reserves readable space for SelectionInfoHost and moves
    // SelectionInfoHost alongside ViewTools on Row 1 when wrapped so it never collapses <50px.
    private void OnToolbarGroupSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateToolbarRowLayout();

    private void UpdateToolbarRowLayout()
    {
        double width = TimelineToolbar.Bounds.Width;
        if (width <= 0) return;

        double available = Math.Max(0.0, width - 2.0 * TimelineToolbar.ColumnSpacing);
        EditTools.MaxWidth = available;

        bool hasSelectionInfo = !string.IsNullOrEmpty(_vm?.Timeline.TimelineToolbarSelectionText);
        double minSelectionReserve = hasSelectionInfo ? 96.0 : 0.0;
        double singleRowNeeded = EditTools.DesiredSize.Width + ViewTools.DesiredSize.Width + minSelectionReserve;
        bool currentlyWrapped = Grid.GetRow(ViewTools) == 1;
        bool shouldWrap = currentlyWrapped
            ? singleRowNeeded > available - 12.0
            : singleRowNeeded > available;

        if (shouldWrap != currentlyWrapped)
        {
            Grid.SetRow(EditTools, 0);
            Grid.SetColumn(EditTools, 0);
            Grid.SetColumnSpan(EditTools, shouldWrap ? 3 : 1);

            Grid.SetRow(SelectionInfoHost, shouldWrap ? 1 : 0);
            Grid.SetColumn(SelectionInfoHost, shouldWrap ? 0 : 1);
            Grid.SetColumnSpan(SelectionInfoHost, shouldWrap ? 2 : 1);
            SelectionInfoHost.Margin = shouldWrap ? new Thickness(0, 0, 6, 6) : default;

            Grid.SetRow(ViewTools, shouldWrap ? 1 : 0);
            Grid.SetColumn(ViewTools, 2);
            Grid.SetColumnSpan(ViewTools, 1);
            ViewTools.Margin = shouldWrap ? new Thickness(0, 0, 0, 6) : default;
        }

        UpdateSelectionInfoVisibility(SelectionInfoHost.Bounds.Width);
    }

    private void UpdateSelectionInfoVisibility(double available)
    {
        TimelineSelectionText.IsVisible = available >= 130.0;
        CompactSelectionText.IsVisible = available is >= 40.0 and < 130.0;
    }

    private void ApplyCompactToolbarLayout(double width)
    {
        bool labels = _vm?.ShowTimelineButtonLabels == true;
        TimelineToolbar.Classes.Set("icon-only", !labels);
        bool isFrames = TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional;
        bool zh = LocalizationService.Instance.IsChineseUi;
        bool compactZoom = width < (labels ? (zh ? 1160 : 1280) : 800);
        TimelineZoomHost.IsVisible = !isFrames && !compactZoom;
        CompactZoomHost.IsVisible = !isFrames && compactZoom;
        bool compactVolume = width < (zh ? 900 : 1050);
        VolumeScopeText.IsVisible = labels && !compactVolume;
        CompactVolumeScopeText.IsVisible = labels && compactVolume;
        ZoomSlider.Width = width >= 1100 ? 72 : 52;
    }

    private void UpdateLocalizedLabels()
    {
        ApplyCompactToolbarLayout(TrackHostGrid.Bounds.Width);
        UpdateToolbarIcons();
        UpdateDisplayModeVisual();
        UpdateZoomVisuals();
        UpdateToolbarRowLayout();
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

    private void ApplyDisplayModeSwitch(TimelineDisplayMode targetMode)
    {
        if (TimelineCanvas.DisplayMode == targetMode)
        {
            UpdateDisplayModeVisual();
            return;
        }

        if (TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional)
            _frameScroll = TimelineScrollViewer.Offset.X;
        else
            _timeScroll = TimelineScrollViewer.Offset.X;

        // FIX 13: Keep TimelineScrollViewer.AllowAutoHide stable across mode switches (no jumping bottom chrome).
        TimelineCanvas.SetDisplayMode(targetMode);
        if (_vm != null)
            _vm.Timeline.IsFrameGridMode = (targetMode == TimelineDisplayMode.FrameProportional);
        ApplyCompactToolbarLayout(TrackHostGrid.Bounds.Width);
        UpdateDisplayModeVisual();
        SyncCanvasWidth();
        UpdateZoomVisuals();
        UpdateToolbarRowLayout();
        SetScrollOffsetDirect(targetMode == TimelineDisplayMode.FrameProportional ? _frameScroll : _timeScroll);
        ScrollPlayheadIntoView();
        TimelineCanvas.InvalidateVisual();
    }

    private void ScrollPlayheadIntoView()
    {
        if (_vm == null)
            return;
        double x = TimelineCanvas.EffectiveUsToCanvasX(_vm.Timeline.PlayheadEffectiveUs);
        double vpW = GetEffectiveViewportWidth();
        if (x >= TimelineScrollViewer.Offset.X + 8.0 && x <= TimelineScrollViewer.Offset.X + vpW - 8.0)
            return;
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

    private void SubscribeViewModel(EditViewModel vm)
    {
        if (_vmSubscribed)
            return;
        vm.TimelineVisualStateChanged += OnVmVisualChanged;
        vm.RequestScrollToFrame += ScrollFrameIntoView;
        vm.RequestScrollToPlayhead += ScrollPlayheadIntoView;
        vm.PropertyChanged += OnVmPropertyChanged;
        vm.Timeline.PropertyChanged += OnTimelinePropertyChanged;
        vm.Cover.PropertyChanged += OnCoverPropertyChanged;
        _vmSubscribed = true;
    }

    private void UnsubscribeViewModel(EditViewModel? vm)
    {
        if (!_vmSubscribed || vm == null)
            return;
        vm.TimelineVisualStateChanged -= OnVmVisualChanged;
        vm.RequestScrollToFrame -= ScrollFrameIntoView;
        vm.RequestScrollToPlayhead -= ScrollPlayheadIntoView;
        vm.PropertyChanged -= OnVmPropertyChanged;
        vm.Timeline.PropertyChanged -= OnTimelinePropertyChanged;
        vm.Cover.PropertyChanged -= OnCoverPropertyChanged;
        _vmSubscribed = false;
    }

    private void BindViewModel(EditViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm))
            return;

        UnsubscribeViewModel(_vm);
        _vm = vm;
        ApplyCompactToolbarLayout(TrackHostGrid.Bounds.Width);
        TimelineCanvas.AttachViewModel(vm);

        if (_vm != null)
        {
            ApplyDisplayModeSwitch(_vm.Timeline.IsFrameGridMode ? TimelineDisplayMode.FrameProportional : TimelineDisplayMode.FitToWidth);
            SubscribeViewModel(_vm);
        }

        RefreshVisuals();
    }

    public void SyncPlaybackVisual(TimeSpan position)
    {
        TimelineCanvas.SyncPlaybackPosition(position);

        if (_vm?.Timeline is { IsTimelinePlaying: true, EffectiveTimelineDurationUs: > 0 } && !TimelineCanvas.IsPointerDragging)
        {
            double viewportW = GetEffectiveViewportWidth();
            double canvasW = TimelineCanvas.GetCanvasWidth();
            if (canvasW > viewportW + 1.0)
            {
                long posUs = Math.Max(0L, position.Ticks / 10L);
                double playheadX = TimelineCanvas.EffectiveUsToCanvasX(posUs);
                double curOffset = TimelineScrollViewer.Offset.X;
                double nextOffset = TimelineMath.ComputePlaybackPageScrollOffset(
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

    // FIX 12: Geometric keyboard zoom matching toolbar +/- buttons (no linear +333% jump at 15%).
    public void AdjustZoom(double stepOrDelta)
    {
        if (_vm == null || !_vm.Timeline.HasTimelineFrames ||
            TimelineCanvas.DisplayMode == TimelineDisplayMode.FrameProportional ||
            Math.Abs(stepOrDelta) < 1e-6)
        {
            return;
        }

        int sign = Math.Sign(stepOrDelta);
        double targetZoom = TimelineCanvas.ZoomFactor * Math.Pow(ZoomGeometricStepRatio, sign);
        AnchorZoomAtPlayhead(targetZoom);
    }

    public void PanHorizontallyByStep(int direction)
    {
        if (_vm == null || !_vm.Timeline.HasTimelineFrames || direction == 0) return;
        double viewportW = GetEffectiveViewportWidth();
        if (TimelineCanvas.Bounds.Width <= viewportW + 1.0) return;
        OnHorizontalScrollDeltaRequested(direction * Math.Max(64.0, viewportW * 0.15));
    }

    public void ScrollFrameIntoView(TimelineFrame frame)
    {
        if (_vm == null || _vm.Timeline.TimelineFrames.Count == 0)
            return;

        double viewportW = GetEffectiveViewportWidth();
        double canvasW = TimelineCanvas.GetCanvasWidth();
        if (canvasW <= viewportW + 1.0)
        {
            TimelineCanvas.InvalidateVisual();
            return;
        }

        double x = TimelineCanvas.EffectiveUsToCanvasX(_vm.Timeline.PlayheadEffectiveUs);
        double curOffset = TimelineScrollViewer.Offset.X;
        double nextOffset = TimelineMath.ComputeMinimalRevealScrollOffset(
            curOffset, viewportW, x - 12.0, x + 12.0, canvasW, edgePaddingPx: 28.0);
        if (Math.Abs(nextOffset - curOffset) > 0.5)
            TimelineScrollViewer.Offset = new Vector(nextOffset, 0);
        UpdateCanvasViewport(prefetchTiles: true);
    }

    public void RefreshVisuals()
    {
        UpdateToolbarIcons();
        UpdateDisplayModeVisual();
        UpdateEmptyState();
        SyncCanvasWidth();
        UpdateZoomVisuals();
        UpdateToolbarRowLayout();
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
        if (name == nameof(EditViewModel.ShowTimelineButtonLabels))
        {
            ApplyCompactToolbarLayout(TrackHostGrid.Bounds.Width);
            UpdateToolbarRowLayout();
        }
        else if (name == nameof(EditViewModel.CurrentDocument))
        {
            string? nextPath = _vm.CurrentDocument?.PrimaryPath;
            if (!string.Equals(_lastDocPath, nextPath, StringComparison.OrdinalIgnoreCase))
            {
                _lastDocPath = nextPath;
                // FIX 13: Always clear both mode scroll offsets on new document,
                // and dismiss hover loupe BEFORE clearing thumbnail caches to prevent bitmap UAF.
                _frameScroll = 0.0;
                _timeScroll = 0.0;
                HoverLoupeChanged?.Invoke(null);
                TimelineCanvas.ResetForNewDocument();
                TimelineCanvas.SyncPlaybackPosition(null);
                TimelineScrollViewer.Offset = new Vector(0, 0);
            }
            RefreshVisuals();
        }
        else if (name == nameof(EditViewModel.HasEffectiveMotionVideo))
        {
            RefreshVisuals();
        }
    }

    private void OnTimelinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm == null) return;
        string? name = e.PropertyName;

        if (name == nameof(EditTimelineViewModel.IsFrameGridMode))
        {
            ApplyDisplayModeSwitch(_vm.Timeline.IsFrameGridMode ? TimelineDisplayMode.FrameProportional : TimelineDisplayMode.FitToWidth);
            SyncAudioControls();
        }
        else if (name is nameof(EditTimelineViewModel.IsEffectiveTimelineAudioMuted) or
                 nameof(EditTimelineViewModel.TimelineVolumePercent) or
                 nameof(EditTimelineViewModel.TimelineVolumeClipId) or
                 nameof(EditTimelineViewModel.DraftVolumePercent) or
                 nameof(EditTimelineViewModel.DraftRemoveAudio) or
                 nameof(EditTimelineViewModel.HasEditableTimelineAudio) or
                 nameof(EditTimelineViewModel.CanAdjustTimelineVolume))
        {
            SyncAudioControls();
            if (name is nameof(EditTimelineViewModel.IsEffectiveTimelineAudioMuted) or nameof(EditTimelineViewModel.DraftRemoveAudio))
                TimelineCanvas.InvalidateVisual();
        }
        else if (name == nameof(EditTimelineViewModel.TimelineToolbarSelectionText))
        {
            UpdateToolbarRowLayout();
        }
        else if (name is nameof(EditTimelineViewModel.IsTimelinePlaying) or
                 nameof(EditTimelineViewModel.SelectedVideoClipId) or
                 nameof(EditTimelineViewModel.SelectedAudioClipId) or
                 nameof(EditTimelineViewModel.EffectiveTimelineDurationUs) or
                 nameof(EditTimelineViewModel.IsTargetAudioClipMuted) or
                 nameof(EditTimelineViewModel.CanUnlinkSound) or
                 nameof(EditTimelineViewModel.CanLinkSound) or
                 nameof(EditTimelineViewModel.CanToggleAudioLink))
        {
            if (!_vm.Timeline.IsTimelinePlaying)
                TimelineCanvas.SyncPlaybackPosition(null);
            else
                HoverLoupeChanged?.Invoke(null);
            UpdateToolbarIcons();
            if (name == nameof(EditTimelineViewModel.EffectiveTimelineDurationUs))
                UpdateZoomVisuals();
            TimelineCanvas.InvalidateVisual();
        }
        else if (name is nameof(EditTimelineViewModel.HasTimelineFrames) or nameof(EditTimelineViewModel.IsTimelineLoading))
        {
            RefreshVisuals();
        }
    }

    private void OnCoverPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm == null) return;
        if (e.PropertyName is nameof(EditCoverViewModel.IsPlayheadOnEffectiveCover) or nameof(EditCoverViewModel.IsCurrentCoverFrame))
        {
            UpdateToolbarIcons();
            TimelineCanvas.InvalidateVisual();
        }
    }

    private void UpdateToolbarIcons()
    {
        if (_vm == null)
        {
            SetCoverLabel.Text = ResourceService.GetString("EditPage_CoverActionSet");
            UpdateVolumeButtonVisual();
            return;
        }
        SyncAudioControls();
        SetCoverIcon.IconVariant = _vm.Cover.IsCurrentCoverFrame
            ? IconVariant.Filled
            : IconVariant.Regular;
        SetCoverLabel.Text = ResourceService.GetString(
            _vm.Cover.IsCurrentCoverFrame ? "EditPage_CoverActionAlreadySet" : "EditPage_CoverActionSet");
        LinkAudioIcon.Symbol = _vm.Timeline.CanUnlinkSound ? Symbol.Link : Symbol.LinkDismiss;
    }

    private void SyncAudioControls()
    {
        if (_vm == null || _isDraggingVolumeSlider) return;
        _isSyncingVolumeSlider = true;
        try
        {
            TimelineVolumeSlider.Value = _vm.Timeline.TimelineVolumePercent;
            UpdateVolumeButtonVisual();
        }
        finally
        {
            _isSyncingVolumeSlider = false;
        }
    }

    private void UpdateVolumeButtonVisual(int? draggingPercent = null)
    {
        if (_vm == null)
        {
            TimelineVolumeText.Text = "—";
            VolumePercentText.Text = "—";
            VolumeIcon.Symbol = Symbol.SpeakerMute;
            TimelineVolumeButton.Classes.Set("audio-muted", false);
            return;
        }

        var timeline = _vm.Timeline;
        int pct = draggingPercent ?? timeline.TimelineVolumePercent;
        Guid? activeClipId = _isDraggingVolumeSlider ? _volumeDragClipId : timeline.TimelineVolumeClipId;

        bool isMuted;
        if (activeClipId.HasValue)
        {
            if (draggingPercent.HasValue)
            {
                isMuted = pct == 0;
            }
            else
            {
                bool clipMuted = timeline.CurrentTimelineProjection.FindAudioClip(activeClipId.Value)?.Clip.IsMuted == true;
                isMuted = clipMuted || pct == 0;
            }
        }
        else
        {
            if (draggingPercent.HasValue)
            {
                bool allClipsMuted = timeline.EffectiveAudioClips.All(c => c.IsSilenceSpacer || c.IsMuted || c.VolumePercent == 0);
                isMuted = pct == 0 || allClipsMuted;
            }
            else
            {
                isMuted = timeline.IsEffectiveTimelineAudioMuted;
            }
        }

        TimelineVolumeText.Text = $"{pct}%";
        if (!timeline.CanAdjustTimelineVolume)
        {
            VolumePercentText.Text = "—";
            VolumeIcon.Symbol = (!timeline.HasEditableTimelineAudio || isMuted) ? Symbol.SpeakerMute : Symbol.Speaker2;
            TimelineVolumeButton.Classes.Set("audio-muted", false);
            return;
        }

        VolumePercentText.Text = isMuted ? "0%" : $"{pct}%";
        VolumeIcon.Symbol = isMuted ? Symbol.SpeakerMute : Symbol.Speaker2;
        TimelineVolumeButton.Classes.Set("audio-muted", isMuted);
    }

    private void OnMuteVolumeClicked(object? sender, RoutedEventArgs e) => TimelineVolumeSlider.Value = 0;
    private void OnResetVolumeClicked(object? sender, RoutedEventArgs e) => TimelineVolumeSlider.Value = 100;

    private void OnVolumePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm?.Timeline.CanAdjustTimelineVolume != true || _volumePointer != null ||
            !e.GetCurrentPoint(TimelineVolumeSlider).Properties.IsLeftButtonPressed ||
            TimelineVolumeSlider.FindDescendantOfType<Track>() is not { Thumb: { } thumb } track)
        {
            return;
        }

        double trackX = e.GetPosition(track).X;
        double thumbWidth = thumb.Bounds.Width;
        double travel = track.Bounds.Width - thumbWidth;
        if (travel <= 0) return;
        double thumbCenter = (thumbWidth / 2) + (TimelineVolumeSlider.Value / TimelineVolumeSlider.Maximum) * travel;
        _volumeThumbGrabOffset = Math.Abs(trackX - thumbCenter) <= thumbWidth / 2 ? trackX - thumbCenter : 0;
        _volumeDragClipId = _vm.Timeline.TimelineVolumeClipId;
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
        if (_volumePointer != e.Pointer)
        {
            ReleaseSliderFocus(TimelineVolumeSlider, moveToCanvas: false);
            return;
        }
        SetVolumeFromPointer(e);
        EndVolumeDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnVolumeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_volumePointer == e.Pointer)
            EndVolumeDrag();
        else
            ReleaseSliderFocus(TimelineVolumeSlider, moveToCanvas: false);
    }

    private void SetVolumeFromPointer(PointerEventArgs e)
    {
        if (TimelineVolumeSlider.FindDescendantOfType<Track>() is not { Thumb: { } thumb } track) return;
        double travel = track.Bounds.Width - thumb.Bounds.Width;
        if (travel <= 0) return;
        double x = e.GetPosition(track).X - _volumeThumbGrabOffset;
        double distance = Math.Abs(x - track.Bounds.Width / 2);
        _volumeSnappedToOriginal = distance <= (_volumeSnappedToOriginal ? 7.0 : 4.0);
        double fraction = Math.Clamp((x - thumb.Bounds.Width / 2) / travel, 0.0, 1.0);
        TimelineVolumeSlider.Value = _volumeSnappedToOriginal ? 100 : Math.Round(fraction * 200);
    }

    private void EndVolumeDrag()
    {
        if (!_isDraggingVolumeSlider) return;
        _isDraggingVolumeSlider = false;
        _volumePointer = null;
        _vm?.Timeline.CommitTimelineVolume((int)Math.Round(TimelineVolumeSlider.Value), _volumeDragClipId);
        SyncAudioControls();
        ReleaseSliderFocus(TimelineVolumeSlider, moveToCanvas: false);
    }

    private void OnVolumeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSyncingVolumeSlider || _vm?.Timeline.CanAdjustTimelineVolume != true) return;
        int percent = (int)Math.Round(e.NewValue);
        if (!_isDraggingVolumeSlider)
        {
            _vm.Timeline.CommitTimelineVolume(percent, _vm.Timeline.TimelineVolumeClipId);
            UpdateVolumeButtonVisual();
        }
        else
        {
            UpdateVolumeButtonVisual(percent);
            if (!_volumeDragClipId.HasValue)
                _vm.Timeline.PreviewExportVolumePercent(percent);
        }
    }

    private void OnZoomSliderPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        ReleaseSliderFocus(ZoomSlider, moveToCanvas: true);

    private void OnZoomSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        ReleaseSliderFocus(ZoomSlider, moveToCanvas: true);

    private void ReleaseSliderFocus(Slider slider, bool moveToCanvas)
    {
        var focusManager = TopLevel.GetTopLevel(slider)?.FocusManager;
        if (focusManager == null)
            return;

        IInputElement? focused = focusManager.GetFocusedElement();
        if (focused == null || (!ReferenceEquals(focused, slider) && !(focused is Visual v && slider.IsVisualAncestorOf(v))))
            return;

        if (moveToCanvas && TimelineCanvas.IsEffectivelyVisible && TimelineCanvas.Focusable)
            TimelineCanvas.Focus(NavigationMethod.Unspecified);
        else
            focusManager.Focus(null, NavigationMethod.Unspecified, KeyModifiers.None);
    }

    private void UpdateZoomVisuals()
    {
        double zoom = TimelineCanvas.ZoomFactor;
        int zoomPct = (int)Math.Round(zoom * 100.0);
        string zoomText = $"{zoomPct}%";
        ZoomPercentText.Text = zoomText;
        CompactZoomResetText.Text = zoomText;

        ToolTip.SetTip(ZoomSlider, ResourceService.Format("EditTimeline_ZoomSliderTipFmt", zoomText));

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

        bool hasFrames = _vm?.Timeline.HasTimelineFrames == true;
        bool canOut = hasFrames && zoom > MinZoom + 0.001;
        bool canIn = hasFrames && zoom < MaxZoom - 0.001;
        ZoomFitButton.IsVisible = hasFrames && _vm?.Timeline.IsFrameGridMode == false && !TimelineCanvas.IsFittedToViewport();

        ZoomOutButton.IsEnabled = canOut;
        ZoomInButton.IsEnabled = canIn;
        ZoomSlider.IsEnabled = hasFrames;
        CompactZoomOutButton.IsEnabled = canOut;
        CompactZoomInButton.IsEnabled = canIn;
    }

    private void UpdateEmptyState()
    {
        bool isLoading = _vm?.Timeline.IsTimelineLoading == true;
        bool showEmpty = _vm == null || !_vm.HasEffectiveMotionVideo || (!_vm.Timeline.HasTimelineFrames && !isLoading);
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
        {
            _prefetchDebounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(55) };
            _prefetchDebounceTimer.Tick -= OnPrefetchDebounceTick;
            _prefetchDebounceTimer.Tick += OnPrefetchDebounceTick;
            _prefetchDebounceTimer.Stop();
            _prefetchDebounceTimer.Start();
        }
    }

    private void OnPrefetchDebounceTick(object? sender, EventArgs e)
    {
        _prefetchDebounceTimer?.Stop();
        TimelineCanvas.RequestVisibleTilePrefetch();
    }

    private void SetZoomFactorAnchored(double requestedZoom, double anchorViewportX)
    {
        if (_vm == null || !_vm.Timeline.HasTimelineFrames) return;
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
        if (_vm == null || !_vm.Timeline.HasTimelineFrames) return;
        double viewportW = GetEffectiveViewportWidth();
        double playheadX = TimelineCanvas.EffectiveUsToCanvasX(_vm.Timeline.PlayheadEffectiveUs);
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
        if (_isSyncingZoomSlider || _vm == null || !_vm.Timeline.HasTimelineFrames)
            return;
        double targetZoom = SliderToZoom(e.NewValue);
        if (Math.Abs(targetZoom - TimelineCanvas.ZoomFactor) > 0.002)
            AnchorZoomAtPlayhead(targetZoom);
    }

    private void OnZoomSliderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm == null || !_vm.Timeline.HasTimelineFrames)
            return;
        FitTimelineToViewport();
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

    private void OnZoomFitClicked(object? sender, RoutedEventArgs e) => FitTimelineToViewport();

    private void OnZoomOutClicked(object? sender, RoutedEventArgs e) =>
        AnchorZoomAtPlayhead(TimelineCanvas.ZoomFactor / ZoomGeometricStepRatio);

    private void OnZoomInClicked(object? sender, RoutedEventArgs e) =>
        AnchorZoomAtPlayhead(TimelineCanvas.ZoomFactor * ZoomGeometricStepRatio);
}
