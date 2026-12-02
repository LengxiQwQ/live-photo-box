using Symbol = FluentIcons.Common.Symbol;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.Graphics.Canvas.UI.Xaml;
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
using Windows.UI;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 无框沉浸式暗房预览舞台控件。
/// 封装图片/视频双视图、旋转/水平镜像变换宿主、左上角状态胶囊、
/// 右上角对比原图/缩放/最大化浮动胶囊、空状态引导与拖拽导入覆盖层。
/// </summary>
public sealed partial class EditStageCanvas : UserControl
{
    private bool _isSubscribedToViewModel;
    private bool _isComparePointerHeld;
    private bool _isDragOverlayVisible;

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

    /// <summary>同步最大化/还原按钮图标与提示文本。</summary>
    public void SetMaximizeState(bool isMaximized)
    {
        MaximizeButtonIcon.Symbol = isMaximized ? Symbol.FullScreenMinimize : Symbol.FullScreenMaximize;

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

    /// <summary>切换拖拽导入遮罩层；显示时临时隐藏空状态提示以避免重叠，关闭后按文档状态恢复。</summary>
    public void SetDragOverlayVisible(bool visible)
    {
        _isDragOverlayVisible = visible;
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

        SyncAutomationNameFromTooltip(ZoomOutButton);
        SyncAutomationNameFromTooltip(ZoomPercentButton);
        SyncAutomationNameFromTooltip(ZoomInButton);
        SyncAutomationNameFromTooltip(MaximizeButton);

        UpdateContextBadgeVisual();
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
        UpdateContextBadgeVisual();
        StageBackdropCanvas.Invalidate();
    }

    private void StageBackdropCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        if (width <= 0 || height <= 0)
            return;

        bool isDark = ActualTheme == ElementTheme.Dark;
        Color baseColor = isDark
            ? Color.FromArgb(255, 18, 19, 22)
            : Color.FromArgb(255, 234, 236, 239);
        Color dotColor = isDark
            ? Color.FromArgb(28, 255, 255, 255)
            : Color.FromArgb(30, 0, 0, 0);
        Color gridLineColor = isDark
            ? Color.FromArgb(10, 255, 255, 255)
            : Color.FromArgb(12, 0, 0, 0);

        var ds = args.DrawingSession;
        ds.Clear(baseColor);

        // 24px 细微工程格线 + 交点圆点（兼顾暗房专业质感与透明背景识别度）
        const float step = 24f;
        for (float x = step * 0.5f; x < width; x += step)
        {
            float sx = MathF.Floor(x) + 0.5f;
            ds.DrawLine(sx, 0f, sx, height, gridLineColor, 1f);
        }

        for (float y = step * 0.5f; y < height; y += step)
        {
            float sy = MathF.Floor(y) + 0.5f;
            ds.DrawLine(0f, sy, width, sy, gridLineColor, 1f);
        }

        for (float y = step * 0.5f; y < height; y += step)
        {
            float sy = MathF.Floor(y) + 0.5f;
            for (float x = step * 0.5f; x < width; x += step)
            {
                float sx = MathF.Floor(x) + 0.5f;
                ds.FillCircle(sx, sy, 1.0f, dotColor);
            }
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        bool shouldRefreshBadge = string.IsNullOrEmpty(e.PropertyName) ||
            e.PropertyName is nameof(EditViewModel.IsComparingOriginalCover)
                or nameof(EditViewModel.IsTimelinePlaying)
                or nameof(EditViewModel.IsCanvasResolutionDiffActive);

        bool shouldGuardEmptyHint = _isDragOverlayVisible &&
            (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName is nameof(EditViewModel.HasSelectedFile));

        if (!shouldRefreshBadge && !shouldGuardEmptyHint)
        {
            return;
        }

        void ApplyUpdates()
        {
            if (shouldRefreshBadge)
            {
                UpdateContextBadgeVisual();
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

            if (Resources.TryGetValue("CompareLabelActiveStyle", out object? labelStyleObj) &&
                labelStyleObj is Style labelStyle &&
                !ReferenceEquals(CompareOriginalLabel.Style, labelStyle))
            {
                CompareOriginalLabel.Style = labelStyle;
            }

            if (Resources.TryGetValue("CompareIconActiveStyle", out object? iconStyleObj) &&
                iconStyleObj is Style iconStyle &&
                !ReferenceEquals(CompareOriginalIcon.Style, iconStyle))
            {
                CompareOriginalIcon.Style = iconStyle;
            }
        }
        else
        {
            CompareOriginalActiveBackdrop.Opacity = 0.0;
            CompareOriginalLabel.ClearValue(FrameworkElement.StyleProperty);
            CompareOriginalIcon.ClearValue(FrameworkElement.StyleProperty);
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
