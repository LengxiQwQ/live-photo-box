using FluentIcons.Common;
using Symbol = FluentIcons.Common.Symbol;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Imaging;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 桌面端 Win2D 单坐标系高精度时间轴控件：
/// 顶部标尺（封面引脚）+ 连续胶片缩略图带 + 纤细裁剪括号 + 底部音频波形 + 悬停游标 + 精准播放头。
/// </summary>
public sealed partial class EditTimelineControl : UserControl
{
    private const float CanvasHeightPx = 102f;
    private const float RulerHeight = 22f;
    private const float FilmstripTop = 24f;
    private const float FilmstripHeight = 52f;
    private const float FilmstripBottom = FilmstripTop + FilmstripHeight;
    private const float WaveformTop = 78f;
    private const float WaveformHeight = 20f;
    private const double TrackHorizontalPadding = 14.0;
    private const double ZoomButtonStep = 0.5;
    private const double WheelZoomStep = 0.35;
    private const double TrimHitTolerancePx = 9.0;
    private const double CoverPinHitTolerancePx = 10.0;
    private const float CoverPinCenterY = FilmstripTop - 2f;
    private const double CoverPinHitMinY = 10.0;
    private const double CoverPinHitMaxY = FilmstripTop + 8.0;
    private const uint ThumbnailDecodeTargetHeight = 112;

    private static readonly SemaphoreSlim DecodeSemaphore = new(4, 4);

    private InputSystemCursor? _resizeHorizontalCursor;
    private InputSystemCursor? _handCursor;

    private enum TimelineDragMode
    {
        None = 0,
        Scrub = 1,
        TrimStart = 2,
        TrimEnd = 3
    }

    private enum CoverPinKind
    {
        None = 0,
        Original = 1,
        Current = 2
    }

    private readonly Dictionary<string, CanvasBitmap> _bitmapCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedPaths = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _decodeCts;
    private int _bitmapGeneration;
    private bool _isSubscribed;
    private bool _isLoaded;
    private string? _lastDocumentPrimaryPath;

    private double _zoomFactor = DesktopTimelineMath.MinZoomFactor;
    private TimelineDisplayMode _displayMode = TimelineDisplayMode.FitToWidth;
    private TimeSpan? _livePlaybackPosition;

    private TimelineDragMode _dragMode;
    private long _trimDragStartUs;
    private long _trimDragEndUs;
    private int _trimDragStartBoundary;
    private int _trimDragEndBoundary;
    private double? _hoverCanvasX;
    private TimelineTrimHandleHit _hoveredTrimHandle;
    private CoverPinKind _hoveredCoverPin;

    private Brush? _activeSoftToggleBackground;
    private Brush? _activeAccentForeground;

    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    public event Action? PlayPauseRequested;
    public event Action? PreviewMuteToggleRequested;
    public event Action? UserSeekStarted;

    public EditTimelineControl()
    {
        InitializeComponent();

        Loaded += EditTimelineControl_Loaded;
        Unloaded += EditTimelineControl_Unloaded;

        ApplyLocalizedStaticTooltips();
    }

    // ══════════════════════════════════════════════════════════════
    //  公开 API
    // ══════════════════════════════════════════════════════════════

    /// <summary>播放期间平滑同步连续播放头位置并重绘 Win2D 画布。</summary>
    public void SyncPlaybackVisual(TimeSpan position)
    {
        _livePlaybackPosition = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        TimelineCanvas.Invalidate();
    }

    /// <summary>缩放 > 1.0 时确保指定帧保持在水平可视区域内并重绘。</summary>
    public void ScrollFrameIntoView(TimelineFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int frameCount = ViewModel.TimelineFrames.Count;
        if (frameCount > 0 && TimelineScrollViewer.ScrollableWidth > 0.5)
        {
            int index = ViewModel.TimelineFrames.IndexOf(frame);
            if (index < 0 && frame.FrameIndex >= 0 && frame.FrameIndex < frameCount)
                index = frame.FrameIndex;

            if (index >= 0)
            {
                DesktopTimelineLayout layout = ComputeCurrentLayout();
                double viewportWidth = GetEffectiveViewportWidth();
                double frameCenterX = DesktopTimelineMath.FrameIndexToCenterX(index, frameCount, layout);
                double currentOffset = TimelineScrollViewer.HorizontalOffset;
                double safeMargin = Math.Min(48.0, viewportWidth * 0.2);

                if (frameCenterX < currentOffset + safeMargin ||
                    frameCenterX > currentOffset + viewportWidth - safeMargin)
                {
                    double maxScroll = Math.Max(0.0, layout.CanvasWidth - viewportWidth);
                    double targetOffset = Math.Clamp(frameCenterX - (viewportWidth * 0.5), 0.0, maxScroll);
                    TimelineScrollViewer.ChangeView(targetOffset, null, null, disableAnimation: false);
                }
            }
        }

        TimelineCanvas.Invalidate();
    }

    /// <summary>刷新播放/循环/静音激活视觉并重绘 Win2D 画布。</summary>
    public void RefreshVisuals()
    {
        UpdateTransportToggleVisuals();
        UpdateZoomControlsVisual();
        UpdateDisplayModeToggleVisual();
        UpdateTrackEmptyState();
        SyncCanvasWidth();
        TimelineCanvas.Invalidate();
    }

    /// <summary>按增量缩放时间轴（由 DesktopTimelineMath 夹持），并以当前播放头为锚点。</summary>
    public void AdjustZoom(double delta)
    {
        DesktopTimelineLayout oldLayout = ComputeCurrentLayout();
        double viewportWidth = GetEffectiveViewportWidth();
        double playheadCanvasX = GetPlayheadCanvasX(oldLayout);
        double anchorViewportX = Math.Clamp(playheadCanvasX - TimelineScrollViewer.HorizontalOffset, 0.0, viewportWidth);
        ApplyZoomAnchored(delta, anchorViewportX);
    }

    // ══════════════════════════════════════════════════════════════
    //  生命周期与 ViewModel 订阅（适配 EditPage NavigationCacheMode=Required）
    // ══════════════════════════════════════════════════════════════

    private void EditTimelineControl_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        EnsureSubscribed();
        ResolveThemeToggleBrushes();
        _lastDocumentPrimaryPath = ViewModel.CurrentDocument?.PrimaryPath;
        Bindings.Update();
        RefreshVisuals();
    }

    private void EditTimelineControl_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        EndPointerDrag(commitTrim: false);
        ClearHoverState();
        Unsubscribe();
        // 仅释放位图缓存，不调用 RemoveFromVisualTree()，以保证 NavigationCacheMode=Required 往返页面后可复用画布。
        ClearBitmapCache();
    }

    private void EnsureSubscribed()
    {
        if (_isSubscribed)
            return;

        _isSubscribed = true;
        ViewModel.TimelineVisualStateChanged += ViewModel_TimelineVisualStateChanged;
        ViewModel.AudioWaveformUpdated += ViewModel_AudioWaveformUpdated;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.TimelineFrames.CollectionChanged += TimelineFrames_CollectionChanged;
        ActualThemeChanged += EditTimelineControl_ActualThemeChanged;
    }

    private void Unsubscribe()
    {
        if (!_isSubscribed)
            return;

        _isSubscribed = false;
        ViewModel.TimelineVisualStateChanged -= ViewModel_TimelineVisualStateChanged;
        ViewModel.AudioWaveformUpdated -= ViewModel_AudioWaveformUpdated;
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        ViewModel.TimelineFrames.CollectionChanged -= TimelineFrames_CollectionChanged;
        ActualThemeChanged -= EditTimelineControl_ActualThemeChanged;
    }

    private void EditTimelineControl_ActualThemeChanged(FrameworkElement sender, object args)
    {
        ResolveThemeToggleBrushes();
        RefreshVisuals();
    }

    private void ViewModel_TimelineVisualStateChanged()
    {
        if (!_isLoaded)
            return;

        UpdateTrackEmptyState();
        SyncCanvasWidth();
        UpdateZoomControlsVisual();
        TimelineCanvas.Invalidate();
    }

    private void ViewModel_AudioWaveformUpdated()
    {
        if (_isLoaded)
            TimelineCanvas.Invalidate();
    }

    private void TimelineFrames_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_isLoaded)
            return;

        if (e.Action == NotifyCollectionChangedAction.Reset || ViewModel.TimelineFrames.Count == 0)
        {
            ClearBitmapCache();
        }

        UpdateTrackEmptyState();
        SyncCanvasWidth();
        UpdateZoomControlsVisual();
        TimelineCanvas.Invalidate();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isLoaded)
            return;

        string? name = e.PropertyName;
        if (string.IsNullOrEmpty(name))
        {
            RefreshVisuals();
            return;
        }

        if (string.Equals(name, nameof(EditViewModel.CurrentDocument), StringComparison.Ordinal))
        {
            string? nextPrimary = ViewModel.CurrentDocument?.PrimaryPath;
            if (!string.Equals(_lastDocumentPrimaryPath, nextPrimary, StringComparison.OrdinalIgnoreCase))
            {
                _lastDocumentPrimaryPath = nextPrimary;
                _zoomFactor = DesktopTimelineMath.MinZoomFactor;
                _livePlaybackPosition = null;
                EndPointerDrag(commitTrim: false);
                ClearHoverState();
                ClearBitmapCache();
                if (TimelineScrollViewer.HorizontalOffset > 0)
                    TimelineScrollViewer.ChangeView(0.0, null, null, disableAnimation: true);
            }
            RefreshVisuals();
        }
        else if (string.Equals(name, nameof(EditViewModel.IsTimelinePlaying), StringComparison.Ordinal))
        {
            if (!ViewModel.IsTimelinePlaying)
                _livePlaybackPosition = null;
            UpdateTransportToggleVisuals();
            TimelineCanvas.Invalidate();
        }
        else if (string.Equals(name, nameof(EditViewModel.IsMuted), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.IsLoopPlaybackEnabled), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.IsSelectedFrameDeleted), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.CanPlayLivePhoto), StringComparison.Ordinal))
        {
            UpdateTransportToggleVisuals();
        }
        else if (string.Equals(name, nameof(EditViewModel.IsSelectedLivePhoto), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.HasEffectiveMotionVideo), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.HasEffectiveLivePhoto), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.HasTimelineFrames), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.IsTimelineLoading), StringComparison.Ordinal) ||
                 string.Equals(name, nameof(EditViewModel.IsSelectedPairIncomplete), StringComparison.Ordinal))
        {
            UpdateTrackEmptyState();
            UpdateZoomControlsVisual();
            SyncCanvasWidth();
            TimelineCanvas.Invalidate();
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  顶栏按钮与快捷键辅助
    // ══════════════════════════════════════════════════════════════

    private void ApplyLocalizedStaticTooltips()
    {
        string setStart = ResourceService.GetString("EditPage_TrimSetStartBtn.Content");
        if (!string.IsNullOrWhiteSpace(setStart) && !string.Equals(setStart, "EditPage_TrimSetStartBtn.Content", StringComparison.Ordinal))
        {
            ToolTipService.SetToolTip(SetTrimStartButton, $"{setStart} (I)");
            AutomationProperties.SetName(SetTrimStartButton, setStart);
        }

        string setEnd = ResourceService.GetString("EditPage_TrimSetEndBtn.Content");
        if (!string.IsNullOrWhiteSpace(setEnd) && !string.Equals(setEnd, "EditPage_TrimSetEndBtn.Content", StringComparison.Ordinal))
        {
            ToolTipService.SetToolTip(SetTrimEndButton, $"{setEnd} (O)");
            AutomationProperties.SetName(SetTrimEndButton, setEnd);
        }

        bool zh = IsChineseUi();
        string zoomOutTip = zh ? "缩小时间轴 (Ctrl+滚轮)" : "Zoom out timeline (Ctrl+Wheel)";
        string zoomResetTip = zh ? "重置时间轴缩放 (100%)" : "Reset timeline zoom (100%)";
        string zoomInTip = zh ? "放大时间轴 (Ctrl+滚轮)" : "Zoom in timeline (Ctrl+Wheel)";
        ToolTipService.SetToolTip(ZoomOutButton, zoomOutTip);
        AutomationProperties.SetName(ZoomOutButton, zoomOutTip);
        ToolTipService.SetToolTip(ZoomResetButton, zoomResetTip);
        AutomationProperties.SetName(ZoomResetButton, zoomResetTip);
        ToolTipService.SetToolTip(ZoomInButton, zoomInTip);
        AutomationProperties.SetName(ZoomInButton, zoomInTip);
    }

    private void ResolveThemeToggleBrushes()
    {
        _activeSoftToggleBackground = ResolveThemeBrush("StudioAccentSoftBackgroundBrush");
        _activeAccentForeground = ResolveThemeBrush("AccentTextFillColorPrimaryBrush");
    }

    private Brush? ResolveThemeBrush(string key)
    {
        if (Application.Current?.Resources is not { } appResources)
            return null;

        string themeKey = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";

        foreach (ResourceDictionary dict in appResources.MergedDictionaries)
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out object? themeObj) &&
                themeObj is ResourceDictionary themeDict &&
                themeDict.TryGetValue(key, out object? val) &&
                val is Brush brush)
            {
                return brush;
            }

            if (dict.TryGetValue(key, out object? dictDirectVal) && dictDirectVal is Brush dictDirectBrush)
                return dictDirectBrush;
        }

        if (appResources.ThemeDictionaries.TryGetValue(themeKey, out object? appThemeObj) &&
            appThemeObj is ResourceDictionary appThemeDict &&
            appThemeDict.TryGetValue(key, out object? appVal) &&
            appVal is Brush appBrush)
        {
            return appBrush;
        }

        if (appResources.TryGetValue(key, out object? directVal) && directVal is Brush directBrush)
            return directBrush;

        return null;
    }

    private void ApplyToggleButtonVisual(Button button, FluentIcons.WinUI.SymbolIcon icon, bool isActive)
    {
        icon.IconVariant = isActive ? IconVariant.Filled : IconVariant.Regular;

        if (isActive)
        {
            if (_activeSoftToggleBackground != null)
                button.Background = _activeSoftToggleBackground;
            if (_activeAccentForeground != null)
                button.Foreground = _activeAccentForeground;
        }
        else
        {
            button.ClearValue(BackgroundProperty);
            button.ClearValue(ForegroundProperty);
        }
    }

    private void UpdateTransportToggleVisuals()
    {
        bool isPlaying = ViewModel.IsTimelinePlaying;
        PlayPauseIcon.Symbol = isPlaying ? Symbol.Pause : Symbol.Play;
        ApplyToggleButtonVisual(PlayPauseButton, PlayPauseIcon, isPlaying);

        bool isMuted = ViewModel.IsMuted;
        PreviewMuteIcon.Symbol = isMuted ? Symbol.SpeakerMute : Symbol.Speaker2;
        ApplyToggleButtonVisual(PreviewMuteButton, PreviewMuteIcon, isMuted);

        bool isLoop = ViewModel.IsLoopPlaybackEnabled;
        LoopToggleIcon.Symbol = isLoop ? Symbol.ArrowRepeatAll : Symbol.ArrowRepeatAllOff;
        ApplyToggleButtonVisual(LoopToggleButton, LoopToggleIcon, isLoop);

        bool isDeleted = ViewModel.IsSelectedFrameDeleted;
        DeleteRestoreFrameIcon.Symbol = isDeleted ? Symbol.ArrowHookUpLeft : Symbol.Delete;
        ApplyToggleButtonVisual(DeleteRestoreFrameButton, DeleteRestoreFrameIcon, isDeleted);
    }

    private void UpdateZoomControlsVisual()
    {
        int zoomPercent = (int)Math.Round(_zoomFactor * 100.0);
        ZoomResetText.Text = $"{zoomPercent.ToString(CultureInfo.InvariantCulture)}%";

        bool hasFrames = ViewModel.HasTimelineFrames;
        ZoomOutButton.IsEnabled = hasFrames && _zoomFactor > DesktopTimelineMath.MinZoomFactor + 0.001;
        ZoomInButton.IsEnabled = hasFrames && _zoomFactor < DesktopTimelineMath.MaxZoomFactor - 0.001;
        ZoomResetButton.IsEnabled = hasFrames && _zoomFactor > DesktopTimelineMath.MinZoomFactor + 0.001;
    }

    private void UpdateTrackEmptyState()
    {
        bool showEmpty = !ViewModel.HasEffectiveMotionVideo ||
                         (!ViewModel.HasTimelineFrames && !ViewModel.IsTimelineLoading);

        EmptyStateContainer.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;
        TimelineScrollViewer.Visibility = showEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (showEmpty)
            HoverReadoutPill.Visibility = Visibility.Collapsed;
    }

    private void PrevFrameButton_Click(object sender, RoutedEventArgs e)
    {
        UserSeekStarted?.Invoke();
        ViewModel.NavigatePreviousFrame();
    }

    private void NextFrameButton_Click(object sender, RoutedEventArgs e)
    {
        UserSeekStarted?.Invoke();
        ViewModel.NavigateNextFrame();
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        PlayPauseRequested?.Invoke();
        RefreshVisuals();
    }

    private void PreviewMuteButton_Click(object sender, RoutedEventArgs e)
    {
        PreviewMuteToggleRequested?.Invoke();
        RefreshVisuals();
    }

    private void LoopToggleButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.IsLoopPlaybackEnabled = !ViewModel.IsLoopPlaybackEnabled;
        RefreshVisuals();
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        AdjustZoom(-ZoomButtonStep);
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        AdjustZoom(ZoomButtonStep);
    }

    private void ZoomResetButton_Click(object sender, RoutedEventArgs e)
    {
        AdjustZoom(DesktopTimelineMath.MinZoomFactor - _zoomFactor);
    }

    private void DisplayModeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _displayMode = _displayMode == TimelineDisplayMode.FitToWidth
            ? TimelineDisplayMode.FrameProportional
            : TimelineDisplayMode.FitToWidth;

        UpdateDisplayModeToggleVisual();
        SyncCanvasWidth();
        TimelineScrollViewer.UpdateLayout();

        if (ViewModel.SelectedTimelineFrame is { } selected)
        {
            ScrollFrameIntoView(selected);
        }
        else if (TimelineScrollViewer.ScrollableWidth <= 0.5)
        {
            TimelineScrollViewer.ChangeView(0, null, null, disableAnimation: true);
        }

        TimelineCanvas.Invalidate();
    }

    private void UpdateDisplayModeToggleVisual()
    {
        bool isProportional = _displayMode == TimelineDisplayMode.FrameProportional;
        DisplayModeIcon.Symbol = isProportional ? Symbol.Grid : Symbol.ArrowAutofitWidth;
        DisplayModeLabel.Text = IsChineseUi()
            ? (isProportional ? "等比" : "顶格")
            : (isProportional ? "Tile" : "Fit");

        string tip = IsChineseUi()
            ? (isProportional
                ? "当前：等比逐帧方格（点击切换为顶格铺满模式）"
                : "当前：左右顶格铺满（点击切换为等比逐帧方格模式）")
            : (isProportional
                ? "Mode: Proportional Frame Tiles (click for Fit to Width)"
                : "Mode: Fit to Width (click for Proportional Frame Tiles)");
        ToolTipService.SetToolTip(DisplayModeToggleButton, tip);

        if (isProportional && _activeSoftToggleBackground != null && _activeAccentForeground != null)
        {
            DisplayModeToggleButton.Background = _activeSoftToggleBackground;
            DisplayModeToggleButton.Foreground = _activeAccentForeground;
        }
        else
        {
            DisplayModeToggleButton.ClearValue(Control.BackgroundProperty);
            DisplayModeToggleButton.ClearValue(Control.ForegroundProperty);
        }
    }

    private void FrameActionsFlyout_Opening(object? sender, object e)
    {
        Bindings.Update();
        FlyoutInsertFreezeItem.IsEnabled = ViewModel.CanEditTimelineFrames;
        FlyoutInsertExternalItem.IsEnabled = ViewModel.CanEditTimelineFrames;
        FlyoutClearInsertedItem.IsEnabled = ViewModel.HasSelectedFrameInsertedFrames;
        FlyoutEditExternalItem.IsEnabled = ViewModel.CanEditSelectedFrameExternal;
        FlyoutRevertExternalItem.IsEnabled = ViewModel.IsSelectedFrameExternallyEdited;
    }

    // ══════════════════════════════════════════════════════════════
    //  布局几何与缩放锚点
    // ══════════════════════════════════════════════════════════════

    private double GetEffectiveViewportWidth()
    {
        if (TimelineScrollViewer.ViewportWidth > 0)
            return TimelineScrollViewer.ViewportWidth;
        if (TimelineScrollViewer.ActualWidth > 0)
            return TimelineScrollViewer.ActualWidth;
        if (TrackHostGrid.ActualWidth > 0)
            return TrackHostGrid.ActualWidth;
        return 480.0;
    }

    private DesktopTimelineLayout ComputeCurrentLayout()
    {
        return DesktopTimelineMath.ComputeLayout(
            GetEffectiveViewportWidth(),
            _zoomFactor,
            ViewModel.TimelineFrames.Count,
            _displayMode,
            proportionalBaseFrameWidth: FilmstripHeight,
            horizontalPadding: TrackHorizontalPadding);
    }

    private void SyncCanvasWidth()
    {
        DesktopTimelineLayout layout = ComputeCurrentLayout();
        if (double.IsNaN(TimelineCanvas.Width) || Math.Abs(TimelineCanvas.Width - layout.CanvasWidth) > 0.5)
        {
            TimelineCanvas.Width = layout.CanvasWidth;
        }
    }

    private void ApplyZoomAnchored(double delta, double anchorViewportX)
    {
        double nextZoom = DesktopTimelineMath.ClampZoom(_zoomFactor + delta);
        if (Math.Abs(nextZoom - _zoomFactor) < 0.0001)
        {
            UpdateZoomControlsVisual();
            return;
        }

        double viewportWidth = GetEffectiveViewportWidth();
        double oldScrollOffset = TimelineScrollViewer.HorizontalOffset;
        DesktopTimelineLayout oldLayout = DesktopTimelineMath.ComputeLayout(
            viewportWidth, _zoomFactor, ViewModel.TimelineFrames.Count, _displayMode, FilmstripHeight, TrackHorizontalPadding);

        _zoomFactor = nextZoom;

        DesktopTimelineLayout newLayout = DesktopTimelineMath.ComputeLayout(
            viewportWidth, _zoomFactor, ViewModel.TimelineFrames.Count, _displayMode, FilmstripHeight, TrackHorizontalPadding);

        double newScrollOffset = DesktopTimelineMath.ComputeAnchoredScrollOffset(
            oldScrollOffset,
            anchorViewportX,
            oldLayout.CanvasWidth,
            newLayout.CanvasWidth,
            viewportWidth);

        TimelineCanvas.Width = newLayout.CanvasWidth;
        TimelineScrollViewer.UpdateLayout();
        TimelineScrollViewer.ChangeView(newScrollOffset, null, null, disableAnimation: true);

        UpdateZoomControlsVisual();
        TimelineCanvas.Invalidate();
    }

    private void TimelineScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SyncCanvasWidth();
        TimelineCanvas.Invalidate();
    }

    private void TimelineScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_isLoaded && ViewModel.HasTimelineFrames)
            TimelineCanvas.Invalidate();
    }

    private double GetPlayheadCanvasX(DesktopTimelineLayout layout)
    {
        int frameCount = ViewModel.TimelineFrames.Count;
        if (frameCount <= 0)
            return layout.TrackLeft;

        if (ViewModel.IsTimelinePlaying)
        {
            double playSec = _livePlaybackPosition?.TotalSeconds ?? ViewModel.PlaybackCurrentSeconds;
            long playUs = (long)Math.Round(Math.Max(0.0, playSec) * 1_000_000.0);
            return DesktopTimelineMath.TimeUsToX(playUs, ViewModel.TotalDurationUs, layout);
        }

        TimelineFrame? selected = ViewModel.SelectedTimelineFrame;
        if (selected != null)
        {
            int idx = ViewModel.TimelineFrames.IndexOf(selected);
            if (idx >= 0)
                return DesktopTimelineMath.FrameIndexToCenterX(idx, frameCount, layout);
        }

        return layout.TrackLeft;
    }

    // ══════════════════════════════════════════════════════════════
    //  Win2D 异步缩略图解码与缓存（设备安全）
    // ══════════════════════════════════════════════════════════════

    private void TimelineCanvas_CreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        if (args.Reason is CanvasCreateResourcesReason.FirstTime or CanvasCreateResourcesReason.NewDevice)
        {
            ClearBitmapCache();
            TimelineCanvas.Invalidate();
        }
    }

    private void ClearBitmapCache()
    {
        _bitmapGeneration++;
        _decodeCts?.Cancel();
        _decodeCts?.Dispose();
        _decodeCts = null;

        foreach (CanvasBitmap bmp in _bitmapCache.Values)
        {
            bmp.Dispose();
        }
        _bitmapCache.Clear();
        _loadingPaths.Clear();
        _failedPaths.Clear();
    }

    private string? ResolveFrameBitmapPath(TimelineFrame frame)
    {
        if (ViewModel.CurrentDraft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out string? editedPath) &&
            !string.IsNullOrWhiteSpace(editedPath) &&
            File.Exists(editedPath))
        {
            return editedPath;
        }

        if (frame.IsStillPhoto &&
            !string.IsNullOrWhiteSpace(ViewModel.CurrentDraft.ReplacedCoverPath) &&
            File.Exists(ViewModel.CurrentDraft.ReplacedCoverPath))
        {
            return ViewModel.CurrentDraft.ReplacedCoverPath;
        }

        if (!string.IsNullOrWhiteSpace(frame.FullFramePath) && File.Exists(frame.FullFramePath))
            return frame.FullFramePath;

        if ((frame.IsStillPhoto || frame.IsSourceStillFrame || frame.IsOriginalPhoto) &&
            !string.IsNullOrWhiteSpace(ViewModel.CurrentDocument?.PrimaryPath) &&
            File.Exists(ViewModel.CurrentDocument.PrimaryPath))
        {
            return ViewModel.CurrentDocument.PrimaryPath;
        }

        return null;
    }

    private void RequestFrameBitmapLoad(CanvasControl sender, string path)
    {
        if (_bitmapCache.ContainsKey(path) || _loadingPaths.Contains(path) || _failedPaths.Contains(path))
            return;

        _decodeCts ??= new CancellationTokenSource();
        CancellationToken ct = _decodeCts.Token;
        int generation = _bitmapGeneration;
        _loadingPaths.Add(path);

        _ = LoadThumbnailBitmapAsync(sender, path, generation, ct);
    }

    private async Task LoadThumbnailBitmapAsync(
        CanvasControl canvas,
        string path,
        int generation,
        CancellationToken ct)
    {
        try
        {
            (byte[] Pixels, int Width, int Height)? decoded = await Task.Run(async () =>
            {
                await DecodeSemaphore.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested || !File.Exists(path))
                        return null;

                    try
                    {
                        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var ras = fs.AsRandomAccessStream();
                        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct).ConfigureAwait(false);

                        uint srcW = decoder.PixelWidth;
                        uint srcH = decoder.PixelHeight;
                        if (srcW == 0 || srcH == 0)
                            return null;

                        uint dstH = Math.Min(srcH, ThumbnailDecodeTargetHeight);
                        uint dstW = Math.Max(1u, (uint)Math.Round(srcW * (dstH / (double)srcH)));

                        var transform = new BitmapTransform
                        {
                            ScaledWidth = dstW,
                            ScaledHeight = dstH,
                            InterpolationMode = BitmapInterpolationMode.Linear
                        };

                        PixelDataProvider pixelProvider = await decoder.GetPixelDataAsync(
                            BitmapPixelFormat.Bgra8,
                            BitmapAlphaMode.Premultiplied,
                            transform,
                            ExifOrientationMode.RespectExifOrientation,
                            ColorManagementMode.DoNotColorManage).AsTask(ct).ConfigureAwait(false);

                        byte[] bytes = pixelProvider.DetachPixelData();
                        return ((byte[], int, int)?)(bytes, checked((int)dstW), checked((int)dstH));
                    }
                    catch (COMException)
                    {
                        return null;
                    }
                    catch (NotSupportedException)
                    {
                        return null;
                    }
                }
                finally
                {
                    DecodeSemaphore.Release();
                }
            }, ct);

            if (ct.IsCancellationRequested || generation != _bitmapGeneration || !_isLoaded)
                return;

            CanvasBitmap? bitmap = null;
            if (decoded is { } px)
            {
                bitmap = CanvasBitmap.CreateFromBytes(
                    canvas,
                    px.Pixels,
                    px.Width,
                    px.Height,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    96f,
                    CanvasAlphaMode.Premultiplied);
            }
            else if (File.Exists(path))
            {
                bitmap = await CanvasBitmap.LoadAsync(canvas, path).AsTask(ct);
            }

            if (ct.IsCancellationRequested || generation != _bitmapGeneration || !_isLoaded)
            {
                bitmap?.Dispose();
                return;
            }

            if (bitmap != null)
            {
                if (_bitmapCache.TryGetValue(path, out CanvasBitmap? oldBmp))
                    oldBmp.Dispose();
                _bitmapCache[path] = bitmap;
                TimelineCanvas.Invalidate();
            }
            else
            {
                _failedPaths.Add(path);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.Debug($"Timeline thumbnail load failed for '{Path.GetFileName(path)}': {ex.Message}", LogSource.UI);
            if (generation == _bitmapGeneration)
                _failedPaths.Add(path);
        }
        finally
        {
            if (generation == _bitmapGeneration)
                _loadingPaths.Remove(path);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  Win2D 绘制管线
    // ══════════════════════════════════════════════════════════════

    private readonly record struct TimelinePalette(
        Color TrackBackground,
        Color RulerBackground,
        Color RulerBorder,
        Color RulerMajorTick,
        Color RulerMinorTick,
        Color RulerText,
        Color PlaceholderEven,
        Color PlaceholderOdd,
        Color FrameSeparator,
        Color TrimScrim,
        Color TrimActiveAccent,
        Color TrimIdleAccent,
        Color TrimGripBar,
        Color SelectedFrameBorder,
        Color DeletedScrim,
        Color DeletedSlash,
        Color InsertedAccent,
        Color EditedTealAccent,
        Color OriginalPinFill,
        Color CurrentPinFill,
        Color PinStroke,
        Color WaveformActive,
        Color WaveformDimmed,
        Color WaveformBaseline,
        Color HoverGhostLine,
        Color PlayheadColor,
        Color PlayheadHalo);

    private TimelinePalette GetActivePalette()
    {
        bool isDark = ActualTheme == ElementTheme.Dark;
        if (isDark)
        {
            return new TimelinePalette(
                TrackBackground: Color.FromArgb(255, 34, 34, 34),
                RulerBackground: Color.FromArgb(255, 40, 40, 40),
                RulerBorder: Color.FromArgb(40, 255, 255, 255),
                RulerMajorTick: Color.FromArgb(115, 255, 255, 255),
                RulerMinorTick: Color.FromArgb(48, 255, 255, 255),
                RulerText: Color.FromArgb(170, 255, 255, 255),
                PlaceholderEven: Color.FromArgb(255, 46, 46, 46),
                PlaceholderOdd: Color.FromArgb(255, 54, 54, 54),
                FrameSeparator: Color.FromArgb(32, 255, 255, 255),
                TrimScrim: Color.FromArgb(148, 18, 18, 18),
                TrimActiveAccent: Color.FromArgb(255, 96, 205, 255),
                TrimIdleAccent: Color.FromArgb(215, 148, 156, 168),
                TrimGripBar: Color.FromArgb(245, 255, 255, 255),
                SelectedFrameBorder: Color.FromArgb(255, 96, 205, 255),
                DeletedScrim: Color.FromArgb(135, 196, 43, 28),
                DeletedSlash: Color.FromArgb(235, 255, 138, 138),
                InsertedAccent: Color.FromArgb(240, 96, 205, 255),
                EditedTealAccent: Color.FromArgb(240, 45, 212, 191),
                OriginalPinFill: Color.FromArgb(255, 148, 163, 184),
                CurrentPinFill: Color.FromArgb(255, 245, 184, 46),
                PinStroke: Color.FromArgb(210, 24, 24, 24),
                WaveformActive: Color.FromArgb(204, 96, 205, 255),
                WaveformDimmed: Color.FromArgb(62, 160, 170, 185),
                WaveformBaseline: Color.FromArgb(40, 255, 255, 255),
                HoverGhostLine: Color.FromArgb(105, 255, 255, 255),
                PlayheadColor: Color.FromArgb(255, 248, 250, 252),
                PlayheadHalo: Color.FromArgb(140, 0, 0, 0));
        }

        return new TimelinePalette(
            TrackBackground: Color.FromArgb(255, 248, 250, 252),
            RulerBackground: Color.FromArgb(255, 243, 245, 248),
            RulerBorder: Color.FromArgb(32, 0, 0, 0),
            RulerMajorTick: Color.FromArgb(110, 0, 0, 0),
            RulerMinorTick: Color.FromArgb(45, 0, 0, 0),
            RulerText: Color.FromArgb(165, 0, 0, 0),
            PlaceholderEven: Color.FromArgb(255, 226, 232, 240),
            PlaceholderOdd: Color.FromArgb(255, 216, 222, 232),
            FrameSeparator: Color.FromArgb(30, 0, 0, 0),
            TrimScrim: Color.FromArgb(132, 18, 20, 26),
            TrimActiveAccent: Color.FromArgb(255, 0, 95, 184),
            TrimIdleAccent: Color.FromArgb(210, 100, 116, 139),
            TrimGripBar: Color.FromArgb(245, 255, 255, 255),
            SelectedFrameBorder: Color.FromArgb(255, 0, 95, 184),
            DeletedScrim: Color.FromArgb(130, 196, 43, 28),
            DeletedSlash: Color.FromArgb(240, 255, 235, 235),
            InsertedAccent: Color.FromArgb(240, 0, 95, 184),
            EditedTealAccent: Color.FromArgb(240, 13, 148, 136),
            OriginalPinFill: Color.FromArgb(255, 100, 116, 139),
            CurrentPinFill: Color.FromArgb(255, 217, 130, 11),
            PinStroke: Color.FromArgb(220, 255, 255, 255),
            WaveformActive: Color.FromArgb(195, 0, 95, 184),
            WaveformDimmed: Color.FromArgb(58, 71, 85, 105),
            WaveformBaseline: Color.FromArgb(38, 0, 0, 0),
            HoverGhostLine: Color.FromArgb(100, 0, 0, 0),
            PlayheadColor: Color.FromArgb(255, 27, 27, 27),
            PlayheadHalo: Color.FromArgb(150, 255, 255, 255));
    }

    private void TimelineCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        CanvasDrawingSession ds = args.DrawingSession;
        TimelinePalette palette = GetActivePalette();
        float canvasW = (float)sender.ActualWidth;
        if (canvasW <= 0)
            return;

        ds.Clear(palette.TrackBackground);

        var frames = ViewModel.TimelineFrames;
        if (!ViewModel.IsSelectedLivePhoto || frames.Count == 0)
            return;

        DesktopTimelineLayout layout = ComputeCurrentLayout();
        long totalUs = ViewModel.TotalDurationUs;

        DrawRulerLane(ds, layout, totalUs, palette);
        DrawFilmstripLane(ds, sender, layout, totalUs, frames, palette);
        DrawWaveformLane(ds, layout, totalUs, palette);
        DrawHoverGhostCursor(ds, palette);
        DrawPlayhead(ds, sender, layout, palette);
        // 封面标点绘制在播放头之上并与顶帽纵向错轨，重合时绝不被指针遮挡
        DrawCoverMarkers(ds, sender, layout, frames.Count, palette);
    }

    private void DrawRulerLane(
        CanvasDrawingSession ds,
        DesktopTimelineLayout layout,
        long totalUs,
        TimelinePalette palette)
    {
        float canvasW = (float)layout.CanvasWidth;
        ds.FillRectangle(0f, 0f, canvasW, RulerHeight, palette.RulerBackground);
        ds.DrawLine(0f, RulerHeight - 0.5f, canvasW, RulerHeight - 0.5f, palette.RulerBorder, 1f);

        if (totalUs > 0 && layout.TrackWidth > 1.0)
        {
            long majorStepUs = DesktopTimelineMath.ComputeRulerMajorStepUs(totalUs, layout.TrackWidth);
            long minorStepUs = Math.Max(1L, majorStepUs / 4L);

            using var textFormat = new CanvasTextFormat
            {
                FontFamily = "Segoe UI",
                FontSize = 10.5f,
                HorizontalAlignment = CanvasHorizontalAlignment.Left,
                VerticalAlignment = CanvasVerticalAlignment.Top,
                WordWrapping = CanvasWordWrapping.NoWrap
            };

            for (long stepIdx = 0; ; stepIdx++)
            {
                long t = stepIdx * minorStepUs;
                if (t > totalUs)
                    break;

                bool isMajor = stepIdx % 4 == 0;
                float x = (float)Math.Floor(DesktopTimelineMath.TimeUsToX(t, totalUs, layout)) + 0.5f;
                if (isMajor)
                {
                    ds.DrawLine(x, 14f, x, RulerHeight - 1f, palette.RulerMajorTick, 1f);
                    double sec = t / 1_000_000.0;
                    string label = majorStepUs < 100_000L
                        ? $"{sec.ToString("F2", CultureInfo.InvariantCulture)}s"
                        : $"{sec.ToString("F1", CultureInfo.InvariantCulture)}s";
                    float textX = Math.Min((float)(layout.TrackLeft + layout.TrackWidth - 34.0), x + 3f);
                    ds.DrawText(label, textX, 2f, palette.RulerText, textFormat);
                }
                else
                {
                    ds.DrawLine(x, 18f, x, RulerHeight - 1f, palette.RulerMinorTick, 1f);
                }
            }
        }
    }

    private void DrawCoverMarkers(
        CanvasDrawingSession ds,
        CanvasControl sender,
        DesktopTimelineLayout layout,
        int frameCount,
        TimelinePalette palette)
    {
        if (frameCount <= 0)
            return;

        float playheadX = (float)GetPlayheadCanvasX(layout);
        float pinY = CoverPinCenterY;
        bool isDark = ActualTheme == ElementTheme.Dark;

        // 原始封面精致双环圆点（当与当前封面不同时显示，位于标尺-胶片交界线，永不被播放头竖线遮挡）
        if (ViewModel.ShowOriginalCoverMarker)
        {
            int origIdx = ViewModel.OriginalCoverFrameIndex;
            if (origIdx >= 0 && origIdx < frameCount)
            {
                float pinX = (float)Math.Floor(DesktopTimelineMath.FrameIndexToCenterX(origIdx, frameCount, layout)) + 0.5f;
                bool isOverlap = MathF.Abs(playheadX - pinX) <= 7f;
                float radius = _hoveredCoverPin == CoverPinKind.Original ? 5.2f : 4.4f;

                if (isOverlap)
                {
                    Color halo = Color.FromArgb(110, palette.OriginalPinFill.R, palette.OriginalPinFill.G, palette.OriginalPinFill.B);
                    ds.FillCircle(pinX, pinY, radius + 3.0f, halo);
                }

                ds.FillCircle(pinX, pinY, radius, palette.RulerBackground);
                ds.DrawCircle(pinX, pinY, radius, palette.OriginalPinFill, 1.8f);
                ds.FillCircle(pinX, pinY, 1.6f, palette.OriginalPinFill);
            }
        }

        // 当前封面精致金色星标圆徽章（替换菱形：圆形金底 + 内嵌五角星，绘制在播放头之上绝不被遮挡）
        int currIdx = ViewModel.CurrentCoverFrameIndex;
        if (currIdx >= 0 && currIdx < frameCount)
        {
            float pinX = (float)Math.Floor(DesktopTimelineMath.FrameIndexToCenterX(currIdx, frameCount, layout)) + 0.5f;
            bool isOverlap = MathF.Abs(playheadX - pinX) <= 7f;
            float badgeR = _hoveredCoverPin == CoverPinKind.Current
                ? 7.4f
                : (isOverlap ? 7.0f : 6.4f);

            if (isOverlap)
            {
                Color activeRing = Color.FromArgb(120, palette.CurrentPinFill.R, palette.CurrentPinFill.G, palette.CurrentPinFill.B);
                ds.FillCircle(pinX, pinY, badgeR + 3.0f, activeRing);
            }

            ds.FillCircle(pinX, pinY, badgeR, palette.CurrentPinFill);
            ds.DrawCircle(pinX, pinY, badgeR, palette.PinStroke, 1.3f);

            Color starFill = isDark
                ? Color.FromArgb(255, 24, 22, 18)
                : Color.FromArgb(255, 255, 255, 255);
            using CanvasGeometry star = CreateFivePointStarGeometry(sender, pinX, pinY + 0.2f, badgeR * 0.62f, badgeR * 0.27f);
            ds.FillGeometry(star, starFill);
        }
    }

    private static CanvasGeometry CreateFivePointStarGeometry(
        CanvasControl sender,
        float cx,
        float cy,
        float outerRadius,
        float innerRadius)
    {
        using var builder = new CanvasPathBuilder(sender);
        for (int i = 0; i < 10; i++)
        {
            float angle = -MathF.PI * 0.5f + (i * MathF.PI / 5f);
            float r = (i & 1) == 0 ? outerRadius : innerRadius;
            float px = cx + MathF.Cos(angle) * r;
            float py = cy + MathF.Sin(angle) * r;
            if (i == 0)
                builder.BeginFigure(px, py);
            else
                builder.AddLine(px, py);
        }
        builder.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(builder);
    }

    private long[] BuildFrameStartUsArray()
    {
        var frames = ViewModel.TimelineFrames;
        int count = frames.Count;
        var starts = new long[count];
        for (int i = 0; i < count; i++)
        {
            starts[i] = Math.Max(0L, frames[i].Timestamp.Ticks / 10L);
        }
        return starts;
    }

    private (int StartBoundary, int EndBoundary, double StartEdgeX, double EndEdgeX) ResolveFrameSnappedTrimGeometry(
        DesktopTimelineLayout layout)
    {
        int count = ViewModel.TimelineFrames.Count;
        long totalUs = ViewModel.TotalDurationUs;
        if (count <= 0 || totalUs <= 0)
            return (0, 0, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);

        long[] frameStarts = BuildFrameStartUsArray();
        int startB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(ViewModel.EffectiveTrimStartUs, frameStarts, totalUs);
        int endB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(ViewModel.EffectiveTrimEndUs, frameStarts, totalUs);
        var (clampedStart, clampedEnd) = DesktopTimelineMath.ClampTrimBoundaries(startB, endB, count, editingStart: true, minSpanFrames: 1);

        double startX = DesktopTimelineMath.FrameBoundaryToX(clampedStart, count, layout);
        double endX = DesktopTimelineMath.FrameBoundaryToX(clampedEnd, count, layout);
        return (clampedStart, clampedEnd, startX, endX);
    }

    private void DrawFilmstripLane(
        CanvasDrawingSession ds,
        CanvasControl sender,
        DesktopTimelineLayout layout,
        long totalUs,
        IReadOnlyList<TimelineFrame> frames,
        TimelinePalette palette)
    {
        int count = frames.Count;
        float trackLeft = (float)layout.TrackLeft;
        float trackWidth = (float)layout.TrackWidth;

        var (_, _, trimStartX, trimEndX) = ResolveFrameSnappedTrimGeometry(layout);

        TimelineFrame? selectedFrame = ViewModel.SelectedTimelineFrame;
        int selectedDrawIndex = -1;

        using (CanvasGeometry clip = CanvasGeometry.CreateRoundedRectangle(
                   sender, trackLeft, FilmstripTop, trackWidth, FilmstripHeight, 4f, 4f))
        using (ds.CreateLayer(1.0f, clip))
        {
            for (int i = 0; i < count; i++)
            {
                TimelineFrame frame = frames[i];
                double left = DesktopTimelineMath.FrameBoundaryToX(i, count, layout);
                double right = DesktopTimelineMath.FrameBoundaryToX(i + 1, count, layout);
                float fLeft = (float)left;
                float fWidth = (float)Math.Max(1.0, right - left);
                var destRect = new Rect(left, FilmstripTop, Math.Max(1.0, right - left), FilmstripHeight);

                string? bmpPath = ResolveFrameBitmapPath(frame);
                if (bmpPath != null && _bitmapCache.TryGetValue(bmpPath, out CanvasBitmap? bmp))
                {
                    Rect srcRect = ComputeAspectFillSourceRect(bmp, destRect.Width, destRect.Height);
                    ds.DrawImage(bmp, destRect, srcRect, 1.0f, CanvasImageInterpolation.Linear);
                }
                else
                {
                    Color placeholder = (i & 1) == 0 ? palette.PlaceholderEven : palette.PlaceholderOdd;
                    ds.FillRectangle(destRect, placeholder);
                    if (bmpPath != null)
                        RequestFrameBitmapLoad(sender, bmpPath);
                }

                if (layout.FrameWidth >= 8.0 && i > 0)
                {
                    float sepX = (float)Math.Round(left) + 0.5f;
                    ds.DrawLine(sepX, FilmstripTop, sepX, FilmstripBottom, palette.FrameSeparator, 1f);
                }

                // 已删除帧：半透明红遮罩 + 对角斜线
                if (frame.IsMarkedDeleted)
                {
                    ds.FillRectangle(destRect, palette.DeletedScrim);
                    ds.DrawLine(
                        fLeft + 2f,
                        FilmstripBottom - 2f,
                        fLeft + fWidth - 2f,
                        FilmstripTop + 2f,
                        palette.DeletedSlash,
                        1.5f);
                }

                // 当前封面帧顶部金色识别条（配合交界线菱形标点提供双重确认）
                if (i == ViewModel.CurrentCoverFrameIndex)
                {
                    ds.FillRectangle(fLeft, FilmstripTop, fWidth, 2.5f, palette.CurrentPinFill);
                }

                // 后方已插帧：顶部强调细条
                if (frame.InsertedAfterCount > 0)
                {
                    float barTop = i == ViewModel.CurrentCoverFrameIndex ? FilmstripTop + 2.5f : FilmstripTop;
                    ds.FillRectangle(fLeft, barTop, fWidth, 2.5f, palette.InsertedAccent);
                }

                // 单帧外部修改：底部青色细条
                if (frame.IsExternallyEditedFrame)
                {
                    ds.FillRectangle(fLeft, FilmstripBottom - 3f, fWidth, 3f, palette.EditedTealAccent);
                }

                if (ReferenceEquals(frame, selectedFrame))
                    selectedDrawIndex = i;
            }

            // 裁切区间外暗化遮罩
            if (ViewModel.CanEditTrim && totalUs > 0)
            {
                if (trimStartX > layout.TrackLeft + 0.5)
                {
                    ds.FillRectangle(
                        trackLeft,
                        FilmstripTop,
                        (float)(trimStartX - layout.TrackLeft),
                        FilmstripHeight,
                        palette.TrimScrim);
                }

                if (trimEndX < layout.TrackLeft + layout.TrackWidth - 0.5)
                {
                    ds.FillRectangle(
                        (float)trimEndX,
                        FilmstripTop,
                        (float)((layout.TrackLeft + layout.TrackWidth) - trimEndX),
                        FilmstripHeight,
                        palette.TrimScrim);
                }
            }

            // 当前选中帧高亮框
            if (selectedDrawIndex >= 0)
            {
                double selLeft = DesktopTimelineMath.FrameBoundaryToX(selectedDrawIndex, count, layout);
                double selRight = DesktopTimelineMath.FrameBoundaryToX(selectedDrawIndex + 1, count, layout);
                float selW = (float)Math.Max(2.0, selRight - selLeft);
                ds.DrawRectangle(
                    (float)selLeft + 0.75f,
                    FilmstripTop + 0.75f,
                    Math.Max(1f, selW - 1.5f),
                    FilmstripHeight - 1.5f,
                    palette.SelectedFrameBorder,
                    1.5f);
            }
        }

        // 桌面纤细 [ ] 裁剪括号（绘制在 clip 层外侧，保证贴边时完整可见）
        if (ViewModel.CanEditTrim && totalUs > 0)
        {
            DrawTrimBrackets(ds, trimStartX, trimEndX, palette);
        }
    }

    private void DrawTrimBrackets(
        CanvasDrawingSession ds,
        double trimStartX,
        double trimEndX,
        TimelinePalette palette)
    {
        bool isActive = ViewModel.HasTrimDraft ||
                        _dragMode is TimelineDragMode.TrimStart or TimelineDragMode.TrimEnd ||
                        _hoveredTrimHandle != TimelineTrimHandleHit.None;
        Color bracketColor = isActive ? palette.TrimActiveAccent : palette.TrimIdleAccent;

        float sx = (float)trimStartX;
        float ex = (float)trimEndX;
        const float railTop = FilmstripTop - 1f;
        const float railBottom = FilmstripBottom + 1f;
        const float bracketHeight = railBottom - railTop;
        const float gripWidth = 7f;

        // 上下 1.5px 选区横轨
        if (ex > sx)
        {
            ds.FillRectangle(sx, railTop, ex - sx, 1.5f, bracketColor);
            ds.FillRectangle(sx, railBottom - 1.5f, ex - sx, 1.5f, bracketColor);
        }

        // 左侧 [ 手柄（7px 宽 + 居中白色细握把）
        float leftGripX = sx - gripWidth;
        ds.FillRoundedRectangle(leftGripX, railTop, gripWidth, bracketHeight, 2.5f, 2.5f, bracketColor);
        ds.FillRectangle(leftGripX + gripWidth - 2.5f, railTop, 2.5f, bracketHeight, bracketColor);
        ds.FillRoundedRectangle(leftGripX + 2.75f, FilmstripTop + 19f, 1.5f, 14f, 0.75f, 0.75f, palette.TrimGripBar);

        // 右侧 ] 手柄（7px 宽 + 居中白色细握把）
        ds.FillRoundedRectangle(ex, railTop, gripWidth, bracketHeight, 2.5f, 2.5f, bracketColor);
        ds.FillRectangle(ex, railTop, 2.5f, bracketHeight, bracketColor);
        ds.FillRoundedRectangle(ex + 2.75f, FilmstripTop + 19f, 1.5f, 14f, 0.75f, 0.75f, palette.TrimGripBar);
    }

    private void DrawWaveformLane(
        CanvasDrawingSession ds,
        DesktopTimelineLayout layout,
        long totalUs,
        TimelinePalette palette)
    {
        float trackLeft = (float)layout.TrackLeft;
        float trackWidth = (float)layout.TrackWidth;
        float centerY = WaveformTop + (WaveformHeight * 0.5f);

        IReadOnlyList<float> peaks = ViewModel.AudioWaveformPeaks;
        if (peaks.Count == 0)
        {
            ds.DrawLine(trackLeft, centerY, trackLeft + trackWidth, centerY, palette.WaveformBaseline, 1f);
            return;
        }

        bool muted = ViewModel.DraftRemoveAudio;
        double volumeMultiplier = muted ? 0.12 : Math.Clamp(ViewModel.DraftVolumePercent / 100.0, 0.0, 2.0);
        long trimStartUs = ViewModel.EffectiveTrimStartUs;
        long trimEndUs = ViewModel.EffectiveTrimEndUs;

        double step = layout.TrackWidth / peaks.Count;
        float barW = (float)Math.Clamp(step * 0.62, 1.5, 4.5);

        for (int i = 0; i < peaks.Count; i++)
        {
            double bx = layout.TrackLeft + (i + 0.5) * step;
            long bucketUs = totalUs > 0
                ? (long)Math.Round(((i + 0.5) / peaks.Count) * totalUs)
                : 0L;

            bool inTrim = totalUs <= 0 || (bucketUs >= trimStartUs && bucketUs <= trimEndUs);
            Color barColor = (!muted && inTrim) ? palette.WaveformActive : palette.WaveformDimmed;

            float peak = Math.Clamp(peaks[i], 0.0f, 1.0f);
            float h = (float)Math.Clamp(peak * volumeMultiplier * (WaveformHeight - 4f), 2.0, WaveformHeight - 2f);
            ds.FillRoundedRectangle(
                (float)(bx - barW * 0.5),
                centerY - h * 0.5f,
                barW,
                h,
                barW * 0.4f,
                barW * 0.4f,
                barColor);
        }
    }

    private void DrawHoverGhostCursor(CanvasDrawingSession ds, TimelinePalette palette)
    {
        if (_hoverCanvasX is not double hx || _dragMode != TimelineDragMode.None)
            return;

        using var strokeStyle = new CanvasStrokeStyle { DashStyle = CanvasDashStyle.Dash };
        float x = (float)Math.Floor(hx) + 0.5f;
        ds.DrawLine(x, RulerHeight, x, WaveformTop + WaveformHeight, palette.HoverGhostLine, 1f, strokeStyle);
    }

    private void DrawPlayhead(
        CanvasDrawingSession ds,
        CanvasControl sender,
        DesktopTimelineLayout layout,
        TimelinePalette palette)
    {
        float x = (float)Math.Floor(GetPlayheadCanvasX(layout)) + 0.5f;

        // 1.5px 像素对齐贯穿竖线（位于封面标点下方图层，重合时干净穿背而过）
        ds.DrawLine(x, 11.5f, x, CanvasHeightPx - 2.5f, palette.PlayheadHalo, 3.0f);
        ds.DrawLine(x, 11.5f, x, CanvasHeightPx - 2.5f, palette.PlayheadColor, 1.5f);

        // 标尺上缘精致倒五边形播放头帽（y: 1.5..12，与 y=22 的封面标点纵向错轨互不遮挡）
        using var builder = new CanvasPathBuilder(sender);
        builder.BeginFigure(x - 4.5f, 1.5f);
        builder.AddLine(x + 4.5f, 1.5f);
        builder.AddLine(x + 4.5f, 7.5f);
        builder.AddLine(x, 12.0f);
        builder.AddLine(x - 4.5f, 7.5f);
        builder.EndFigure(CanvasFigureLoop.Closed);
        using CanvasGeometry cap = CanvasGeometry.CreatePath(builder);

        ds.FillGeometry(cap, palette.PlayheadColor);
        ds.DrawGeometry(cap, palette.PlayheadHalo, 1f);
    }

    private static Rect ComputeAspectFillSourceRect(CanvasBitmap bitmap, double destWidth, double destHeight)
    {
        Windows.Foundation.Size bmpSize = bitmap.Size;
        double bmpW = bmpSize.Width;
        double bmpH = bmpSize.Height;
        if (bmpW <= 0 || bmpH <= 0 || destWidth <= 0 || destHeight <= 0)
            return bitmap.Bounds;

        double destAspect = destWidth / destHeight;
        double srcAspect = bmpW / bmpH;

        if (srcAspect > destAspect)
        {
            double cropW = bmpH * destAspect;
            double cropX = (bmpW - cropW) * 0.5;
            return new Rect(cropX, 0.0, cropW, bmpH);
        }

        double cropH = bmpW / destAspect;
        double cropY = (bmpH - cropH) * 0.5;
        return new Rect(0.0, cropY, bmpW, cropH);
    }

    // ══════════════════════════════════════════════════════════════
    //  指针交互：刮擦选帧、裁剪括号拖拽、滚轮缩放/滚动、右键菜单
    // ══════════════════════════════════════════════════════════════

    private void TimelineCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.IsSelectedLivePhoto || !ViewModel.HasTimelineFrames || ViewModel.TimelineFrames.Count == 0)
            return;

        PointerPoint point = e.GetCurrentPoint(TimelineCanvas);
        if (point.PointerDeviceType == PointerDeviceType.Mouse && !point.Properties.IsLeftButtonPressed)
            return;

        double x = point.Position.X;
        double y = point.Position.Y;
        DesktopTimelineLayout layout = ComputeCurrentLayout();
        int frameCount = ViewModel.TimelineFrames.Count;

        // 1. 标尺-胶片交界线封面引脚点击跳转（优先于普通选帧）
        if (y >= CoverPinHitMinY && y <= CoverPinHitMaxY)
        {
            CoverPinKind pinHit = HitTestCoverPin(x, y, frameCount, layout);
            if (pinHit == CoverPinKind.Original)
            {
                UserSeekStarted?.Invoke();
                _livePlaybackPosition = null;
                ViewModel.GoToOriginalPhotoCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (pinHit == CoverPinKind.Current)
            {
                UserSeekStarted?.Invoke();
                _livePlaybackPosition = null;
                ViewModel.GoToKeyPhotoCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        // 2. 裁剪入/出点手柄命中（按帧边界对齐）
        if (ViewModel.CanEditTrim && y >= FilmstripTop - 4.0 && y <= FilmstripBottom + 4.0 && ViewModel.TotalDurationUs > 0)
        {
            var (startB, endB, startEdgeX, endEdgeX) = ResolveFrameSnappedTrimGeometry(layout);
            TimelineTrimHandleHit hit = DesktopTimelineMath.HitTestTrimHandle(x, startEdgeX, endEdgeX, TrimHitTolerancePx);
            if (hit != TimelineTrimHandleHit.None)
            {
                UserSeekStarted?.Invoke();
                _livePlaybackPosition = null;
                _dragMode = hit == TimelineTrimHandleHit.Start ? TimelineDragMode.TrimStart : TimelineDragMode.TrimEnd;
                _trimDragStartBoundary = startB;
                _trimDragEndBoundary = endB;
                _trimDragStartUs = ViewModel.EffectiveTrimStartUs;
                _trimDragEndUs = ViewModel.EffectiveTrimEndUs;
                TimelineCanvas.CapturePointer(e.Pointer);
                ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
                int activeFrameDisplay = _dragMode == TimelineDragMode.TrimStart
                    ? Math.Clamp(startB + 1, 1, frameCount)
                    : Math.Clamp(endB, 1, frameCount);
                UpdateHoverReadoutForTrim(
                    _dragMode == TimelineDragMode.TrimStart ? _trimDragStartUs : _trimDragEndUs,
                    _dragMode,
                    activeFrameDisplay);
                e.Handled = true;
                return;
            }
        }

        // 3. 轨道刮擦 / 点击选帧
        UserSeekStarted?.Invoke();
        _livePlaybackPosition = null;
        _dragMode = TimelineDragMode.Scrub;
        TimelineCanvas.CapturePointer(e.Pointer);
        ScrubToCanvasX(x, layout);
        e.Handled = true;
    }

    private void TimelineCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.IsSelectedLivePhoto || !ViewModel.HasTimelineFrames || ViewModel.TimelineFrames.Count == 0)
        {
            ClearHoverState();
            return;
        }

        PointerPoint point = e.GetCurrentPoint(TimelineCanvas);
        double x = point.Position.X;
        double y = point.Position.Y;
        DesktopTimelineLayout layout = ComputeCurrentLayout();

        if (_dragMode == TimelineDragMode.Scrub)
        {
            _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
            ScrubToCanvasX(x, layout);
            e.Handled = true;
            return;
        }

        if (_dragMode is TimelineDragMode.TrimStart or TimelineDragMode.TrimEnd)
        {
            long totalUs = ViewModel.TotalDurationUs;
            int frameCount = ViewModel.TimelineFrames.Count;
            if (totalUs > 0 && frameCount > 0)
            {
                // 严格按视频帧边界吸附（最小裁剪单位 = 1 帧）
                int snappedBoundary = DesktopTimelineMath.SnapXToFrameBoundary(x, frameCount, layout);
                bool editingStart = _dragMode == TimelineDragMode.TrimStart;
                var (startB, endB) = DesktopTimelineMath.ClampTrimBoundaries(
                    editingStart ? snappedBoundary : _trimDragStartBoundary,
                    editingStart ? _trimDragEndBoundary : snappedBoundary,
                    frameCount,
                    editingStart,
                    minSpanFrames: 1);

                bool boundaryChanged = startB != _trimDragStartBoundary || endB != _trimDragEndBoundary;
                _trimDragStartBoundary = startB;
                _trimDragEndBoundary = endB;

                long[] frameStarts = BuildFrameStartUsArray();
                _trimDragStartUs = DesktopTimelineMath.FrameBoundaryToTimeUs(startB, frameStarts, totalUs);
                _trimDragEndUs = DesktopTimelineMath.FrameBoundaryToTimeUs(endB, frameStarts, totalUs);

                ViewModel.PreviewTrimRangeUs(_trimDragStartUs, _trimDragEndUs);

                // 拖动入/出点时同步预览当前吸附到的边界帧，提供所见即所得桌面裁剪手感
                int previewFrameIdx = editingStart
                    ? Math.Clamp(startB, 0, frameCount - 1)
                    : Math.Clamp(endB - 1, 0, frameCount - 1);
                if (boundaryChanged && !ReferenceEquals(ViewModel.SelectedTimelineFrame, ViewModel.TimelineFrames[previewFrameIdx]))
                {
                    ViewModel.SelectedTimelineFrame = ViewModel.TimelineFrames[previewFrameIdx];
                }

                UpdateHoverReadoutForTrim(
                    editingStart ? _trimDragStartUs : _trimDragEndUs,
                    _dragMode,
                    previewFrameIdx + 1);
            }
            e.Handled = true;
            return;
        }

        // 纯悬停状态更新
        _hoverCanvasX = Math.Clamp(x, layout.TrackLeft, layout.TrackLeft + layout.TrackWidth);
        UpdateHoverTargetsAndCursor(x, y, layout);
        TimelineCanvas.Invalidate();
    }

    private void TimelineCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_dragMode == TimelineDragMode.None)
            return;

        EndPointerDrag(commitTrim: true);

        PointerPoint point = e.GetCurrentPoint(TimelineCanvas);
        if (ViewModel.HasTimelineFrames)
        {
            DesktopTimelineLayout layout = ComputeCurrentLayout();
            UpdateHoverTargetsAndCursor(point.Position.X, point.Position.Y, layout);
        }

        TimelineCanvas.Invalidate();
        e.Handled = true;
    }

    private void TimelineCanvas_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_dragMode == TimelineDragMode.None)
            return;

        EndPointerDrag(commitTrim: true);
        TimelineCanvas.Invalidate();
    }

    private void TimelineCanvas_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_dragMode == TimelineDragMode.None)
        {
            ClearHoverState();
            TimelineCanvas.Invalidate();
        }
    }

    private void TimelineCanvas_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!ViewModel.IsSelectedLivePhoto || !ViewModel.HasTimelineFrames || ViewModel.TimelineFrames.Count == 0)
            return;

        PointerPoint point = e.GetCurrentPoint(TimelineCanvas);
        int delta = point.Properties.MouseWheelDelta;
        if (delta == 0)
            return;

        if (IsControlKeyPressed())
        {
            double notches = delta / 120.0;
            double anchorViewportX = e.GetCurrentPoint(TimelineScrollViewer).Position.X;
            ApplyZoomAnchored(notches * WheelZoomStep, anchorViewportX);
            e.Handled = true;
            return;
        }

        if (TimelineScrollViewer.ScrollableWidth > 0.5)
        {
            double stepOffset = point.Properties.IsHorizontalMouseWheel ? delta * 0.6 : -delta * 0.6;
            double target = Math.Clamp(
                TimelineScrollViewer.HorizontalOffset + stepOffset,
                0.0,
                TimelineScrollViewer.ScrollableWidth);
            TimelineScrollViewer.ChangeView(target, null, null, disableAnimation: true);
            e.Handled = true;
            return;
        }

        UserSeekStarted?.Invoke();
        _livePlaybackPosition = null;
        if (delta > 0)
            ViewModel.NavigatePreviousFrame();
        else
            ViewModel.NavigateNextFrame();

        e.Handled = true;
    }

    private void TimelineCanvas_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (!ViewModel.IsSelectedLivePhoto || !ViewModel.HasTimelineFrames || ViewModel.TimelineFrames.Count == 0)
            return;

        Point pos = e.GetPosition(TimelineCanvas);
        DesktopTimelineLayout layout = ComputeCurrentLayout();
        int frameIndex = DesktopTimelineMath.XToFrameIndex(pos.X, ViewModel.TimelineFrames.Count, layout);
        if (frameIndex < 0 || frameIndex >= ViewModel.TimelineFrames.Count)
            return;

        TimelineFrame hitFrame = ViewModel.TimelineFrames[frameIndex];

        UserSeekStarted?.Invoke();
        _livePlaybackPosition = null;
        if (!ReferenceEquals(ViewModel.SelectedTimelineFrame, hitFrame))
            ViewModel.SelectTimelineFrameInteractively(hitFrame);

        MenuFlyout flyout = BuildFrameContextFlyout(hitFrame);
        flyout.ShowAt(TimelineCanvas, new FlyoutShowOptions { Position = pos });
        e.Handled = true;
    }

    private void ScrubToCanvasX(double x, DesktopTimelineLayout layout)
    {
        int count = ViewModel.TimelineFrames.Count;
        int idx = DesktopTimelineMath.XToFrameIndex(x, count, layout);
        if (idx < 0 || idx >= count)
            return;

        TimelineFrame target = ViewModel.TimelineFrames[idx];
        if (!ReferenceEquals(ViewModel.SelectedTimelineFrame, target))
            ViewModel.SelectTimelineFrameInteractively(target);
        else
            TimelineCanvas.Invalidate();

        UpdateHoverReadoutForFrame(idx, target);
    }

    private void EndPointerDrag(bool commitTrim)
    {
        TimelineDragMode previousMode = _dragMode;
        if (previousMode == TimelineDragMode.None)
            return;

        // 先复位状态再释放捕获与提交，避免 PointerCaptureLost 重入重复提交。
        _dragMode = TimelineDragMode.None;
        TimelineCanvas.ReleasePointerCaptures();

        if (commitTrim && previousMode is TimelineDragMode.TrimStart or TimelineDragMode.TrimEnd)
            ViewModel.CommitTrimRangeUs(_trimDragStartUs, _trimDragEndUs);
    }

    private void ClearHoverState()
    {
        _hoverCanvasX = null;
        _hoveredTrimHandle = TimelineTrimHandleHit.None;
        _hoveredCoverPin = CoverPinKind.None;
        ProtectedCursor = null;
        HoverReadoutPill.Visibility = Visibility.Collapsed;
    }

    private CoverPinKind HitTestCoverPin(double x, double y, int frameCount, DesktopTimelineLayout layout)
    {
        if (y < CoverPinHitMinY || y > CoverPinHitMaxY || frameCount <= 0)
            return CoverPinKind.None;

        double distCurr = double.MaxValue;
        int currIdx = ViewModel.CurrentCoverFrameIndex;
        if (currIdx >= 0 && currIdx < frameCount)
            distCurr = Math.Abs(x - DesktopTimelineMath.FrameIndexToCenterX(currIdx, frameCount, layout));

        double distOrig = double.MaxValue;
        if (ViewModel.ShowOriginalCoverMarker)
        {
            int origIdx = ViewModel.OriginalCoverFrameIndex;
            if (origIdx >= 0 && origIdx < frameCount)
                distOrig = Math.Abs(x - DesktopTimelineMath.FrameIndexToCenterX(origIdx, frameCount, layout));
        }

        bool hitCurr = distCurr <= CoverPinHitTolerancePx;
        bool hitOrig = distOrig <= CoverPinHitTolerancePx;
        if (hitCurr && hitOrig)
            return distCurr <= distOrig ? CoverPinKind.Current : CoverPinKind.Original;
        if (hitCurr)
            return CoverPinKind.Current;
        if (hitOrig)
            return CoverPinKind.Original;
        return CoverPinKind.None;
    }

    private void UpdateHoverTargetsAndCursor(double x, double y, DesktopTimelineLayout layout)
    {
        int frameCount = ViewModel.TimelineFrames.Count;
        _hoveredCoverPin = HitTestCoverPin(x, y, frameCount, layout);

        _hoveredTrimHandle = TimelineTrimHandleHit.None;
        int trimStartB = 0;
        int trimEndB = frameCount;
        if (_hoveredCoverPin == CoverPinKind.None &&
            ViewModel.CanEditTrim &&
            y >= FilmstripTop - 4.0 &&
            y <= FilmstripBottom + 4.0 &&
            ViewModel.TotalDurationUs > 0)
        {
            var (sb, eb, startEdgeX, endEdgeX) = ResolveFrameSnappedTrimGeometry(layout);
            trimStartB = sb;
            trimEndB = eb;
            _hoveredTrimHandle = DesktopTimelineMath.HitTestTrimHandle(x, startEdgeX, endEdgeX, TrimHitTolerancePx);
        }

        if (_hoveredTrimHandle != TimelineTrimHandleHit.None)
        {
            _resizeHorizontalCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
            if (!ReferenceEquals(ProtectedCursor, _resizeHorizontalCursor))
                ProtectedCursor = _resizeHorizontalCursor;
            bool isStart = _hoveredTrimHandle == TimelineTrimHandleHit.Start;
            long edgeUs = isStart
                ? ViewModel.EffectiveTrimStartUs
                : ViewModel.EffectiveTrimEndUs;
            int frameNum = isStart
                ? Math.Clamp(trimStartB + 1, 1, Math.Max(1, frameCount))
                : Math.Clamp(trimEndB, 1, Math.Max(1, frameCount));
            UpdateHoverReadoutForTrim(
                edgeUs,
                isStart ? TimelineDragMode.TrimStart : TimelineDragMode.TrimEnd,
                frameNum);
            return;
        }

        if (_hoveredCoverPin != CoverPinKind.None)
        {
            _handCursor ??= InputSystemCursor.Create(InputSystemCursorShape.Hand);
            if (!ReferenceEquals(ProtectedCursor, _handCursor))
                ProtectedCursor = _handCursor;
            HoverReadoutText.Text = _hoveredCoverPin == CoverPinKind.Original
                ? ViewModel.OriginalCoverMarkerLabel
                : ViewModel.CurrentCoverMarkerLabel;
            HoverReadoutPill.Visibility = string.IsNullOrWhiteSpace(HoverReadoutText.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            return;
        }

        if (ProtectedCursor != null)
            ProtectedCursor = null;

        int idx = DesktopTimelineMath.XToFrameIndex(x, frameCount, layout);
        if (idx >= 0 && idx < frameCount)
            UpdateHoverReadoutForFrame(idx, ViewModel.TimelineFrames[idx]);
        else
            HoverReadoutPill.Visibility = Visibility.Collapsed;
    }

    private void UpdateHoverReadoutForFrame(int frameIndex, TimelineFrame frame)
    {
        string timeText = EditViewModel.FormatTabularSeconds(frame.Timestamp.TotalSeconds);
        HoverReadoutText.Text = IsChineseUi()
            ? $"帧 #{frameIndex + 1} · {timeText}"
            : $"#{frameIndex + 1} · {timeText}";
        HoverReadoutPill.Visibility = Visibility.Visible;
    }

    private void UpdateHoverReadoutForTrim(long timeUs, TimelineDragMode mode, int? frameNumber = null)
    {
        string timeText = EditViewModel.FormatTabularSeconds(timeUs / 1_000_000.0);
        string label = mode == TimelineDragMode.TrimStart
            ? ResourceService.GetString("EditPage_TrimSetStartBtn.Content")
            : ResourceService.GetString("EditPage_TrimSetEndBtn.Content");
        HoverReadoutText.Text = frameNumber is int fn && fn > 0
            ? (IsChineseUi() ? $"{label} · 帧 #{fn} · {timeText}" : $"{label} · #{fn} · {timeText}")
            : $"{label} · {timeText}";
        HoverReadoutPill.Visibility = Visibility.Visible;
    }

    private MenuFlyout BuildFrameContextFlyout(TimelineFrame hitFrame)
    {
        var flyout = new MenuFlyout();

        bool canSetCover = ViewModel.HasDocument &&
                           ViewModel.IsSelectedLivePhoto &&
                           (!hitFrame.IsStillPhoto || !string.IsNullOrWhiteSpace(ViewModel.CurrentDraft.ReplacedCoverPath));
        var setCoverItem = new MenuFlyoutItem
        {
            Text = ResourceService.GetString("EditPage_TimelineContextSetCover"),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = Symbol.Star },
            IsEnabled = canSetCover,
            Command = ViewModel.MarkSelectedFrameAsCoverCommand
        };
        flyout.Items.Add(setCoverItem);
        flyout.Items.Add(new MenuFlyoutSeparator());

        string setInLabel = ResourceService.GetString("EditPage_TrimSetStartBtn.Content");
        var setInItem = new MenuFlyoutItem
        {
            Text = $"{setInLabel} (I)",
            IsEnabled = ViewModel.CanEditTrim,
            Command = ViewModel.SetTrimStartAtCurrentFrameCommand
        };
        flyout.Items.Add(setInItem);

        string setOutLabel = ResourceService.GetString("EditPage_TrimSetEndBtn.Content");
        var setOutItem = new MenuFlyoutItem
        {
            Text = $"{setOutLabel} (O)",
            IsEnabled = ViewModel.CanEditTrim,
            Command = ViewModel.SetTrimEndAtCurrentFrameCommand
        };
        flyout.Items.Add(setOutItem);
        flyout.Items.Add(new MenuFlyoutSeparator());

        bool isDeleted = ViewModel.CurrentDraft.DeletedFrameIndices.Contains(hitFrame.FrameIndex);
        bool canDeleteOrRestore = ViewModel.CanEditTimelineFrames &&
                                  (isDeleted || (ViewModel.TimelineFrames.Count - ViewModel.CurrentDraft.DeletedFrameIndices.Count) > 1);
        var deleteRestoreItem = new MenuFlyoutItem
        {
            Text = ResourceService.GetString(isDeleted ? "EditPage_TimelineRestoreFrameText" : "EditPage_TimelineDeleteFrameText"),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = isDeleted ? Symbol.ArrowHookUpLeft : Symbol.Delete },
            IsEnabled = canDeleteOrRestore,
            Command = ViewModel.ToggleDeleteFrameCommand,
            CommandParameter = hitFrame
        };
        flyout.Items.Add(deleteRestoreItem);
        flyout.Items.Add(new MenuFlyoutSeparator());

        var insertFreezeItem = new MenuFlyoutItem
        {
            Text = ResourceService.GetString("EditPage_TimelineContextInsertFreeze"),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = Symbol.Pin },
            IsEnabled = ViewModel.CanEditTimelineFrames,
            Command = ViewModel.InsertFreezeFrameAfterFrameCommand,
            CommandParameter = hitFrame
        };
        flyout.Items.Add(insertFreezeItem);

        var insertExternalItem = new MenuFlyoutItem
        {
            Text = ResourceService.GetString("EditPage_TimelineContextInsertExternal"),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = Symbol.ImageAdd },
            IsEnabled = ViewModel.CanEditTimelineFrames,
            Command = ViewModel.InsertExternalImageAfterFrameCommand,
            CommandParameter = hitFrame
        };
        flyout.Items.Add(insertExternalItem);

        if (hitFrame.InsertedAfterCount > 0)
        {
            var clearInsertedItem = new MenuFlyoutItem
            {
                Text = ResourceService.Format("EditPage_TimelineContextClearInserted", hitFrame.InsertedAfterCount),
                Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = Symbol.DismissCircle },
                Command = ViewModel.ClearInsertedFramesAfterFrameCommand,
                CommandParameter = hitFrame
            };
            flyout.Items.Add(clearInsertedItem);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        var editExternalItem = new MenuFlyoutItem
        {
            Text = ResourceService.GetString("EditPage_TimelineContextEditExternal"),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = Symbol.ImageEdit },
            IsEnabled = ViewModel.CanEditSelectedFrameExternal,
            Command = ViewModel.EditFrameInExternalAppCommand,
            CommandParameter = hitFrame
        };
        flyout.Items.Add(editExternalItem);

        if (hitFrame.IsExternallyEditedFrame)
        {
            var revertExternalItem = new MenuFlyoutItem
            {
                Text = ResourceService.GetString("EditPage_TimelineContextRevertExternal"),
                Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = Symbol.ArrowHookUpLeft },
                Command = ViewModel.RevertExternalFrameEditCommand,
                CommandParameter = hitFrame
            };
            flyout.Items.Add(revertExternalItem);
        }

        return flyout;
    }

    private static bool IsControlKeyPressed()
    {
        return (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0 ||
               (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.LeftControl) & CoreVirtualKeyStates.Down) != 0 ||
               (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.RightControl) & CoreVirtualKeyStates.Down) != 0;
    }

    private static bool IsChineseUi() =>
        CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
}
