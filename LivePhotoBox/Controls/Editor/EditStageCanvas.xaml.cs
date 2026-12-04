using Symbol = FluentIcons.Common.Symbol;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.ComponentModel;
using System.Globalization;
using Windows.Foundation;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 圆角暗房预览舞台控件。
/// 封装纯净画布、照片/视频双视图、旋转/水平镜像变换自适应宿主、左上角状态胶囊、
/// 右上角对比原图/缩放/最大化浮动胶囊、空状态引导与拖拽导入覆盖层。
/// </summary>
public sealed partial class EditStageCanvas : UserControl
{
    private bool _isSubscribedToViewModel;
    private bool _isComparePointerHeld;
    private bool _isDragOverlayVisible;
    private Brush? _accentForegroundBrush;

    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    public PhotoViewer PhotoViewerControl => PhotoViewer;

    public PureMediaViewer PureMediaViewerControl => PureMediaViewer;

    public event Action? OpenFilesRequested;

    public event Action? CompareHoldStarted;

    public event Action? CompareHoldEnded;

    public event Action? ZoomInRequested;

    public event Action? ZoomOutRequested;

    public event Action? ZoomResetRequested;

    public event Action? MaximizeToggleRequested;

    public EditStageCanvas()
    {
        InitializeComponent();

        // 使用 AddHandler(..., handledEventsToo: true) 确保 Button 内部标记 Handled 后仍能可靠捕获按住/松开
        var pressHandler = new PointerEventHandler(OnCompareOriginalPointerPressed);
        var releaseHandler = new PointerEventHandler(OnCompareOriginalPointerEnded);

        CompareOriginalButton.AddHandler(UIElement.PointerPressedEvent, pressHandler, handledEventsToo: true);
        CompareOriginalButton.AddHandler(UIElement.PointerReleasedEvent, releaseHandler, handledEventsToo: true);
        CompareOriginalButton.AddHandler(UIElement.PointerCanceledEvent, releaseHandler, handledEventsToo: true);
        CompareOriginalButton.AddHandler(UIElement.PointerCaptureLostEvent, releaseHandler, handledEventsToo: true);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += OnActualThemeChanged;
    }

    /// <summary>更新右上角缩放百分比文本（如 100%）。</summary>
    public void SetZoomPercentText(int percent)
    {
        ZoomPercentText.Text = string.Create(CultureInfo.InvariantCulture, $"{percent}%");
    }

    /// <summary>显式控制右上角缩放控制胶囊可见性。</summary>
    public void SetZoomControlsVisible(bool visible)
    {
        ZoomControlsPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>同步最大化/还原按钮图标、提示文本及卡片外框圆角留白。</summary>
    public void SetMaximizeState(bool isMaximized)
    {
        MaximizeButtonIcon.Symbol = isMaximized ? Symbol.FullScreenMinimize : Symbol.FullScreenMaximize;

        StageCardBorder.CornerRadius = isMaximized ? new CornerRadius(0) : new CornerRadius(6);
        StageCardBorder.BorderThickness = isMaximized ? new Thickness(0) : new Thickness(1);
        StageViewportHost.Margin = isMaximized ? new Thickness(0) : new Thickness(14);

        string tooltipKey = isMaximized
            ? "EditPage_RestorePreviewTooltip"
            : "EditPage_MaximizePreviewTooltip";
        string tooltip = ResourceService.GetString(tooltipKey);
        if (!string.IsNullOrWhiteSpace(tooltip) && !string.Equals(tooltip, tooltipKey, StringComparison.Ordinal))
        {
            ToolTipService.SetToolTip(MaximizeButton, tooltip);
            AutomationProperties.SetName(MaximizeButton, tooltip);
        }
    }

    /// <summary>切换拖拽导入遮罩层；显示时临时隐藏空状态提示以避免重叠，并动态更新意图提示文案。</summary>
    public void SetDragOverlayVisible(bool visible, string? message = null)
    {
        _isDragOverlayVisible = visible;
        if (visible)
        {
            DragOverlayText.Text = !string.IsNullOrWhiteSpace(message)
                ? message
                : ResourceService.GetString("EditPage_DropToView.Text");
        }
        DragOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        StageEmptyHint.Visibility = (visible || ViewModel.HasSelectedFile)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>根据当前对比/播放/分辨率差异状态刷新左上角状态点与对比按钮激活态。</summary>
    public void UpdateContextBadgeVisual()
    {
        string dotStyleKey;
        if (ViewModel.IsComparingOriginalCover || ViewModel.IsTimelinePlaying)
        {
            dotStyleKey = "ContextDotAccentStyle";
        }
        else if (ViewModel.IsCanvasResolutionDiffActive)
        {
            dotStyleKey = "ContextDotCautionStyle";
        }
        else
        {
            dotStyleKey = "ContextDotDefaultStyle";
        }

        if (Resources.TryGetValue(dotStyleKey, out object? styleObj) &&
            styleObj is Style dotStyle &&
            !ReferenceEquals(CanvasContextDot.Style, dotStyle))
        {
            CanvasContextDot.Style = dotStyle;
        }

        UpdateCompareButtonVisual(_isComparePointerHeld || ViewModel.IsComparingOriginalCover);
    }

    /// <summary>重置按住对比按钮的本地按压追踪与高亮视觉状态。</summary>
    public void ReleaseCompareHoldVisual()
    {
        _isComparePointerHeld = false;
        CompareOriginalButton.ReleasePointerCaptures();
        UpdateCompareButtonVisual(isActive: false);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_isSubscribedToViewModel)
        {
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _isSubscribedToViewModel = true;
        }

        ResolveThemeBrushes();
        SyncAutomationNameFromTooltip(ZoomOutButton);
        SyncAutomationNameFromTooltip(ZoomPercentButton);
        SyncAutomationNameFromTooltip(ZoomInButton);
        SyncAutomationNameFromTooltip(MaximizeButton);

        UpdateContextBadgeVisual();
        UpdateCanvasTransformHostBounds();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_isSubscribedToViewModel)
        {
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _isSubscribedToViewModel = false;
        }

        EndComparePointerHold();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ResolveThemeBrushes();
        UpdateContextBadgeVisual();
    }

    private void ResolveThemeBrushes()
    {
        if (Application.Current?.Resources is { } appResources &&
            appResources.TryGetValue("AccentTextFillColorPrimaryBrush", out object? val) &&
            val is Brush brush)
        {
            _accentForegroundBrush = brush;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        bool shouldRefreshBadge = string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(EditViewModel.IsComparingOriginalCover)
                or nameof(EditViewModel.IsTimelinePlaying)
                or nameof(EditViewModel.IsCanvasResolutionDiffActive);

        bool shouldUpdateRotationBounds = string.IsNullOrEmpty(e.PropertyName) ||
            string.Equals(e.PropertyName, nameof(EditViewModel.CanvasRotationAngle), StringComparison.Ordinal);

        bool shouldGuardEmptyHint = _isDragOverlayVisible &&
            (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(EditViewModel.HasSelectedFile));

        if (!shouldRefreshBadge && !shouldUpdateRotationBounds && !shouldGuardEmptyHint)
        {
            return;
        }

        void ApplyUpdates()
        {
            if (shouldRefreshBadge)
            {
                UpdateContextBadgeVisual();
            }

            if (shouldUpdateRotationBounds)
            {
                UpdateCanvasTransformHostBounds();
            }

            if (shouldGuardEmptyHint && _isDragOverlayVisible)
            {
                StageEmptyHint.Visibility = Visibility.Collapsed;
            }
        }

        if (DispatcherQueue is { HasThreadAccess: false } dispatcher)
        {
            _ = dispatcher.TryEnqueue(ApplyUpdates);
        }
        else
        {
            ApplyUpdates();
        }
    }

    private void StageRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            StageRootGrid.Clip = new RectangleGeometry
            {
                Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height)
            };
        }
    }

    private void StageViewportHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCanvasTransformHostBounds();
    }

    /// <summary>
    /// 在 90°/270° 旋转时交换变换宿主宽高，使 PhotoViewer 的 Uniform Fit 与旋转后视口精确对齐而不裁切。
    /// </summary>
    private void UpdateCanvasTransformHostBounds()
    {
        double vw = StageViewportHost.ActualWidth;
        double vh = StageViewportHost.ActualHeight;
        int deg = ((int)Math.Round(ViewModel.CanvasRotationAngle) % 360 + 360) % 360;
        bool isRotatedQuarterTurn = deg is 90 or 270;

        if (isRotatedQuarterTurn && vw > 1.0 && vh > 1.0)
        {
            CanvasTransformHost.HorizontalAlignment = HorizontalAlignment.Center;
            CanvasTransformHost.VerticalAlignment = VerticalAlignment.Center;

            if (double.IsNaN(CanvasTransformHost.Width) || Math.Abs(CanvasTransformHost.Width - vh) > 0.5)
                CanvasTransformHost.Width = vh;

            if (double.IsNaN(CanvasTransformHost.Height) || Math.Abs(CanvasTransformHost.Height - vw) > 0.5)
                CanvasTransformHost.Height = vw;
        }
        else
        {
            CanvasTransformHost.HorizontalAlignment = HorizontalAlignment.Stretch;
            CanvasTransformHost.VerticalAlignment = VerticalAlignment.Stretch;

            if (!double.IsNaN(CanvasTransformHost.Width))
                CanvasTransformHost.Width = double.NaN;

            if (!double.IsNaN(CanvasTransformHost.Height))
                CanvasTransformHost.Height = double.NaN;
        }
    }

    private void OnCompareOriginalPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!CompareOriginalButton.IsEnabled || _isComparePointerHeld)
        {
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
            !e.GetCurrentPoint(CompareOriginalButton).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isComparePointerHeld = true;
        _ = CompareOriginalButton.CapturePointer(e.Pointer);
        UpdateCompareButtonVisual(isActive: true);
        CompareHoldStarted?.Invoke();
    }

    private void OnCompareOriginalPointerEnded(object sender, PointerRoutedEventArgs e)
    {
        EndComparePointerHold();
    }

    private void EndComparePointerHold()
    {
        if (!_isComparePointerHeld)
        {
            return;
        }

        _isComparePointerHeld = false;
        UpdateCompareButtonVisual(isActive: false);
        CompareHoldEnded?.Invoke();
    }

    private void UpdateCompareButtonVisual(bool isActive)
    {
        if (isActive)
        {
            CompareOriginalActiveBackdrop.Opacity = 1.0;
            if (_accentForegroundBrush != null)
            {
                CompareOriginalLabel.Foreground = _accentForegroundBrush;
                CompareOriginalIcon.Foreground = _accentForegroundBrush;
            }
        }
        else
        {
            CompareOriginalActiveBackdrop.Opacity = 0.0;
            CompareOriginalLabel.ClearValue(TextBlock.ForegroundProperty);
            CompareOriginalIcon.ClearValue(IconElement.ForegroundProperty);
        }
    }

    private void SelectFilesEmptyButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFilesRequested?.Invoke();
    }

    private void ZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        ZoomOutRequested?.Invoke();
    }

    private void ZoomPercentButton_Click(object sender, RoutedEventArgs e)
    {
        ZoomResetRequested?.Invoke();
    }

    private void ZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        ZoomInRequested?.Invoke();
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        MaximizeToggleRequested?.Invoke();
    }

    private static void SyncAutomationNameFromTooltip(DependencyObject element)
    {
        if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(element)))
        {
            return;
        }

        if (ToolTipService.GetToolTip(element) is string tooltip && !string.IsNullOrWhiteSpace(tooltip))
        {
            AutomationProperties.SetName(element, tooltip);
        }
    }
}