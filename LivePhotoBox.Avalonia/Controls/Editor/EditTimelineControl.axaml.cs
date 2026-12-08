using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using FluentIcons.Common;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Avalonia.ViewModels;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Controls.Editor;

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

        AddHandler(
            InputElement.PointerWheelChangedEvent,
            OnTimelineCardTunnelWheelChanged,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);

        DetachedFromVisualTree += (_, _) => HoverLoupeChanged?.Invoke(null);

        TimelineScrollViewer.ScrollChanged += (_, _) => UpdateCanvasViewport(prefetchTiles: true);
        TrackHostGrid.SizeChanged += (_, e) =>
        {
            ApplyCompactToolbarLayout(e.NewSize.Width);
            SyncCanvasWidth();
            UpdateZoomVisuals();
            UpdateCanvasViewport(prefetchTiles: true);
        };

        DataContextChanged += (_, _) => BindViewModel(DataContext as EditViewModel);
        AvaloniaLocalizationService.Instance.LanguageChanged += (_, _) => UpdateLocalizedLabels();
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
            double speed = mods.HasFlag(KeyModifiers.Alt) ? 84.0 : 64.0;
            double scrollDelta = Math.Abs(dx) > 0.01 ? -dx * 56.0 : -dy * speed;
            OnHorizontalScrollDeltaRequested(scrollDelta);
        }

        e.Handled = true;
    }

    private void ApplyCompactToolbarLayout(double width)
    {
        if (width <= 0) return;

        bool showFullZoom = width >= 740;
        TimelineZoomHost.IsVisible = showFullZoom;
        CompactZoomHost.IsVisible = !showFullZoom;
        TimelineTelemetryHost.IsVisible = width >= 460;

        InsertClipLabel.IsVisible = width >= 1100;
        ModeTimeLabel.IsVisible = width >= 1050;
        ModeFramesLabel.IsVisible = width >= 1050;
        TimelineSelectionPillPrefix.IsVisible = width >= 920;
        TimelineSelectionPillDot.IsVisible = width >= 920;
        NormalDurationLabel.IsVisible = width >= 860;
        AdvisoryDurationLabel.IsVisible = width >= 860;

        SplitClipLabel.IsVisible = width >= 860;
        SetAsCoverLabel.IsVisible = width >= 860;
        ZoomSlider.Width = width >= 920 ? 72 : 62;
    }

    private void UpdateLocalizedLabels()
    {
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

        string key = isFrames ? "EditTimeline_ModeFrames.Text" : "EditTimeline_ModeTime.Text";
        string label = ResourceService.GetString(key);
        string resolved = string.IsNullOrWhiteSpace(label) || label == key
            ? (AvaloniaLocalizationService.Instance.IsChineseUi ? (isFrames ? "逐帧" : "连续") : (isFrames ? "Frames" : "Time"))
            : label;
        CompactDisplayModeLabel.Text = resolved;
    }

    private void ApplyDisplayModeSwitch(TimelineDisplayMode targetMode)
    {
        if (TimelineCanvas.DisplayMode == targetMode)
        {
            UpdateDisplayModeVisual();
            return;
        }

        TimelineCanvas.SetDisplayMode(targetMode);
        UpdateDisplayModeVisual();
        SyncCanvasWidth();
        UpdateZoomVisuals();
        if (_vm != null)
        {
            double x = TimelineCanvas.EffectiveUsToCanvasX(_vm.PlayheadEffectiveUs);
            double vpW = GetEffectiveViewportWidth();
            double maxScroll = Math.Max(0.0, TimelineCanvas.GetCanvasWidth() - vpW);
            SetScrollOffsetDirect(Math.Clamp(x - vpW * 0.5, 0.0, maxScroll));
        }
        TimelineCanvas.InvalidateVisual();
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

    private void OnToggleDisplayModeClicked(object? sender, RoutedEventArgs e)
    {
        TimelineDisplayMode next = TimelineCanvas.DisplayMode == TimelineDisplayMode.FitToWidth
            ? TimelineDisplayMode.FrameProportional
            : TimelineDisplayMode.FitToWidth;
        ApplyDisplayModeSwitch(next);
    }

    private void BindViewModel(EditViewModel? vm)
    {
        if (ReferenceEquals(_vm, vm))
            return;

        if (_vm != null)
        {
            _vm.TimelineVisualStateChanged -= OnVmVisualChanged;
            _vm.RequestScrollToFrame -= ScrollFrameIntoView;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }

        _vm = vm;
        TimelineCanvas.AttachViewModel(vm);

        if (_vm != null)
        {
            _vm.TimelineVisualStateChanged += OnVmVisualChanged;
            _vm.RequestScrollToFrame += ScrollFrameIntoView;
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
        if (_vm == null || !_vm.HasTimelineFrames) return;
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

    public void ScrollFrameIntoView(AvaloniaTimelineFrame frame)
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
        else if (name is nameof(EditViewModel.IsTimelinePlaying) or nameof(EditViewModel.IsAudioLinked) or
                 nameof(EditViewModel.SelectedVideoClipId) or nameof(EditViewModel.SelectedAudioClipId) or
                 nameof(EditViewModel.EffectiveTimelineDurationUs) or nameof(EditViewModel.IsTargetAudioClipMuted) or
                 nameof(EditViewModel.IsSelectedPairLinked) or nameof(EditViewModel.CanLinkSelectedClips) or
                 nameof(EditViewModel.CanUnlinkSelectedClips))
        {
            if (!_vm.IsTimelinePlaying)
                TimelineCanvas.SyncPlaybackPosition(null);
            else
                HoverLoupeChanged?.Invoke(null);
            UpdateToolbarIcons();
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
        AudioLinkIcon.Symbol = (_vm.HasAnySelectedClip && !_vm.IsSelectedPairLinked && !_vm.CanUnlinkSelectedClips)
            ? Symbol.LinkDismiss
            : Symbol.Link;
    }

    private void UpdateZoomVisuals()
    {
        double zoom = TimelineCanvas.ZoomFactor;
        int zoomPct = (int)Math.Round(zoom * 100.0);
        string zoomText = $"{zoomPct}%";
        CompactZoomResetText.Text = zoomText;

        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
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
        bool canOut = hasFrames && zoom > MinZoom + 0.001;
        bool canIn = hasFrames && zoom < MaxZoom - 0.001;
        bool canReset = hasFrames && Math.Abs(zoom - 1.0) > 0.01;

        ZoomOutButton.IsEnabled = canOut;
        ZoomInButton.IsEnabled = canIn;
        FitToViewportButton.IsEnabled = hasFrames;
        ZoomSlider.IsEnabled = hasFrames;
        CompactZoomOutButton.IsEnabled = canOut;
        CompactZoomInButton.IsEnabled = canIn;
        CompactZoomResetButton.IsEnabled = canReset;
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

    private void OnClearClipSelectionClicked(object? sender, RoutedEventArgs e)
    {
        _vm?.ClearAllTimelineSelections();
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

    private void OnFitToViewportClicked(object? sender, RoutedEventArgs e) => FitTimelineToViewport();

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
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        var menu = new MenuFlyout();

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
        if (_vm.CanToggleLinkOrUnlinkSelectedClips)
        {
            menu.Items.Add(new MenuItem
            {
                Header = _vm.CanUnlinkSelectedClips
                    ? (isZh ? "解绑此片段音频 (Ctrl+L)" : "Unlink Audio from Clip (Ctrl+L)")
                    : (isZh ? "绑定选中的视频与音频段 (Ctrl+L)" : "Link Selected Video & Audio (Ctrl+L)"),
                Command = _vm.LinkOrUnlinkSelectedClipsCommand
            });
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditPage_TimelineContextSetCover"),
            Command = _vm.MarkSelectedFrameAsCoverCommand,
            IsEnabled = _vm.CanMarkSelectedFrameAsCover
        });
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

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = ResourceService.GetString("EditPage_TimelineContextEditExternal"),
            Command = _vm.EditFrameInExternalAppCommand,
            IsEnabled = _vm.CanEditSelectedFrameExternal
        });
        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "波纹删除当前单帧" : "Ripple Delete Current Single Frame",
            Command = _vm.RippleDeleteCurrentFrameCommand,
            IsEnabled = _vm.HasTimelineFrames
        });

        if (_vm.HasModifiedTimelineClips)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem
            {
                Header = isZh ? "还原全部分割与裁剪" : "Reset All Splits & Trims",
                Command = _vm.ResetAllTimelineClipsCommand
            });
        }

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }

    private void OnAudioClipContextMenuRequested(ProjectedAudioClip clip, long clickEffectiveUs, Point canvasPos)
    {
        if (_vm == null) return;
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        var menu = new MenuFlyout();

        if (!clip.Clip.IsSilenceSpacer)
        {
            menu.Items.Add(new MenuItem
            {
                Header = clip.Clip.IsMuted
                    ? (isZh ? "取消静音此音频段 (M)" : "Unmute Audio Clip (M)")
                    : (isZh ? "静音此音频段 (M)" : "Mute Audio Clip (M)"),
                Command = _vm.ToggleMuteSelectedAudioClipCommand
            });
        }

        menu.Items.Add(new MenuItem
        {
            Header = isZh ? "在播放头处分割 (Ctrl+B / S)" : "Split at Playhead (Ctrl+B / S)",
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
            Header = isZh ? "波纹删除此音频段 (Delete)" : "Ripple Delete Audio Clip (Delete)",
            Command = _vm.DeleteSelectedClipCommand,
            IsEnabled = _vm.CanDeleteSelectedClip
        });

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = _vm.CanUnlinkSelectedClips
                ? (isZh ? "解绑此音频段 (Ctrl+L)" : "Unlink Audio Clip (Ctrl+L)")
                : (isZh ? "绑定选中的视频与音频段 (Ctrl+L)" : "Link Selected Video & Audio (Ctrl+L)"),
            Command = _vm.LinkOrUnlinkSelectedClipsCommand,
            IsEnabled = _vm.CanToggleLinkOrUnlinkSelectedClips
        });

        menu.ShowAt(TimelineCanvas, showAtPointer: true);
    }
}
