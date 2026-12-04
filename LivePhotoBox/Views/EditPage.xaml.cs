/*
 * EditPage.xaml.cs
 *
 * 单张实况照片精修工作台（Live Photo Studio）页面编排器。
 * 职责聚焦于：
 *   1. 协调 4 大独立子控件（EditTopBar / EditStageCanvas / EditInspectorPanel / EditTimelineControl）；
 *   2. 管理单文件与双文件配对打开、拖放导入及未保存草稿二次确认；
 *   3. 协调 PhotoViewer / PureMediaViewer 预览切换、缩放平移同步与时间轴播放联动；
 *   4. 处理桌面端全局快捷键与生命周期事件（绝不干涉主窗口左侧 NavigationView 折叠态）。
 */

using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;

namespace LivePhotoBox.Views;

public sealed partial class EditPage : Page
{
    public EditViewModel ViewModel => AppViewModel.Instance.Edit;

    private UIElement? _keyboardInputHost;
    private bool _isInspectorOpen = true;
    private bool _isPreviewMaximized;
    private bool _isDropHasSupportedFiles;
    private IReadOnlyList<string> _stagedDropImagePaths = Array.Empty<string>();
    private IReadOnlyList<string> _stagedDropVideoPaths = Array.Empty<string>();
    private bool _isPickingFiles;

    // ── 预览与播放同步状态 ──
    private bool _isApplyingPreviewMode;
    private int _previewModeGeneration;
    private CancellationTokenSource? _videoPreviewCts;
    private CancellationTokenSource? _systemMediaMetadataCts;
    private InMemoryRandomAccessStream? _systemMediaThumbnailStream;

    private double _sharedZoomScale = 1.0;
    private double _sharedPanX = 0.5;
    private double _sharedPanY = 0.5;

    private bool _isTimelinePlaybackActive;
    private bool _isComparePointerHeld;
    private bool _isCompareKeyHeld;
    private TimeSpan _pendingStopSnapPosition;
    private bool _hasPendingStopSnap;
    private bool _suppressCloseResetSelection;

    public EditPage()
    {
        InitializeComponent();

        StageCanvas.DragEnter += StageCanvas_DragEnter;
        StageCanvas.DragOver += StageCanvas_DragOver;
        StageCanvas.DragLeave += StageCanvas_DragLeave;
        StageCanvas.Drop += StageCanvas_Drop;

        ViewModel.RequestScrollToFrame += OnRequestScrollToFrame;
        ViewModel.PreviewClearRequested += OnPreviewClearRequested;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;

        StageCanvas.PhotoViewerControl.ScaleChanged += OnPhotoViewerScaleChanged;
        StageCanvas.PureMediaViewerControl.ScaleChanged += OnPureMediaViewerScaleChanged;
        StageCanvas.PureMediaViewerControl.CloseRequested += OnPureMediaViewerCloseRequested;
        StageCanvas.PureMediaViewerControl.PlaybackStateChanged += OnPureMediaViewerPlaybackStateChanged;
        StageCanvas.PureMediaViewerControl.PlaybackPositionChanged += OnPureMediaViewerPlaybackPositionChanged;

        Loaded += EditPage_Loaded;
        Unloaded += EditPage_Unloaded;
    }

    // ══════════════════════════════════════════════════════════════
    //  页面生命周期
    // ══════════════════════════════════════════════════════════════

    private void EditPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow != null)
        {
            App.MainWindow.Activated += MainWindow_Activated;
            if (App.MainWindow.AppWindow != null)
                App.MainWindow.AppWindow.Changed += AppWindow_Changed;
        }

        UpdateMaximizedState();
        ApplyLayoutVisibilityState();
        TopBar.SetInspectorOpenVisual(_isInspectorOpen);
        InspectorPanel.SyncExportVolumeSlider();
        TimelineControl.RefreshVisuals();
        StageCanvas.UpdateContextBadgeVisual();
        UpdateZoomPercentDisplay();
    }

    private void EditPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ReleaseCompareHoldIfActive();
        StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
        CancelVideoPreviewLoad();
        ResetSystemMediaMetadata();

        if (App.MainWindow != null)
        {
            App.MainWindow.Activated -= MainWindow_Activated;
            if (App.MainWindow.AppWindow != null)
                App.MainWindow.AppWindow.Changed -= AppWindow_Changed;
        }

        DetachKeyboardShortcuts();
        ViewModel.CleanupExternalEditSessions();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AttachKeyboardShortcuts();
        TimelineControl.RefreshVisuals();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ReleaseCompareHoldIfActive();
        StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
        CancelVideoPreviewLoad();
        DetachKeyboardShortcuts();
        base.OnNavigatedFrom(e);
    }

    private void MainWindow_Activated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            ReleaseCompareHoldIfActive();
            return;
        }

        // 切回主窗口时触发外部编辑防漏同步
        if (ViewModel.IsCoverExternalEditing)
            _ = ViewModel.SyncExternalCoverNowCommand.ExecuteAsync(null);
        if (ViewModel.IsVideoExternalEditing)
            _ = ViewModel.SyncExternalVideoNowCommand.ExecuteAsync(null);
        if (ViewModel.IsSingleFrameExternalEditing)
            _ = ViewModel.SyncExternalFrameNowCommand.ExecuteAsync(null);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditViewModel.CurrentDocument) or nameof(EditViewModel.SelectedFilePath) ||
            (e.PropertyName == nameof(EditViewModel.TimelineState) &&
             ViewModel.IsSelectedFileVideo &&
             !ViewModel.HasEffectiveCoverPhoto &&
             ViewModel.TimelineState == TimelineState.Failed))
        {
            _sharedZoomScale = 1.0;
            _sharedPanX = 0.5;
            _sharedPanY = 0.5;
            StageCanvas.PhotoViewerControl.ResetToFit();
            UpdateZoomPercentDisplay();
            _ = ApplyPreviewModeAsync();
        }
    }

    private void OnRequestScrollToFrame(TimelineFrame frame)
    {
        TimelineControl.ScrollFrameIntoView(frame);
    }

    private void OnPreviewClearRequested()
    {
        StageCanvas.PhotoViewerControl.ClearImage();
    }

    // ══════════════════════════════════════════════════════════════
    //  单文件 / 双文件配对打开、拖放与关闭（含未保存草稿确认）
    // ══════════════════════════════════════════════════════════════

    private void OnOpenFilesRequested()
    {
        _ = PickAndOpenFilesAsync();
    }

    private async Task PickAndOpenFilesAsync()
    {
        if (_isPickingFiles) return;
        _isPickingFiles = true;

        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.Thumbnail,
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".heic");
            picker.FileTypeFilter.Add(".heif");
            picker.FileTypeFilter.Add(".mov");
            picker.FileTypeFilter.Add(".mp4");

            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0)
                return;

            var paths = files
                .Select(f => f.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p) && EditViewModel.IsSupportedMediaExtension(Path.GetExtension(p)))
                .ToList();

            if (paths.Count == 0)
                return;

            if (!await ConfirmDiscardUnsavedDraftIfNeededAsync())
                return;

            ReleaseCompareHoldIfActive();
            StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
            bool opened = await ViewModel.OpenFilesAsync(paths);
            if (!opened && XamlRoot != null)
            {
                await DialogService.ShowSingleAsync(
                    XamlRoot,
                    GetLocalizedOrFallback("EditPage_OpenFailedTitle", "无法打开所选文件"),
                    GetLocalizedOrFallback("EditPage_OpenFailedMessage", "请确认文件完整且为受支持的图片（JPG / HEIC）或视频（MP4 / MOV）格式。"),
                    GetLocalizedOrFallback("Msg_GotIt", "知道了"));
            }
        }
        catch (Exception ex)
        {
            LogService.FileOp($"EditPage PickAndOpenFilesAsync failed: {ex.GetType().Name}: {ex.Message}", LogLevel.Error, ex);
            if (XamlRoot != null)
            {
                await DialogService.ShowSingleAsync(
                    XamlRoot,
                    GetLocalizedOrFallback("EditPage_OpenFailedTitle", "无法打开所选文件"),
                    ex.Message,
                    GetLocalizedOrFallback("Msg_GotIt", "知道了"));
            }
        }
        finally
        {
            _isPickingFiles = false;
        }
    }

    private async Task OpenMediaWithDraftGuardAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0)
            return;

        if (!await ConfirmDiscardUnsavedDraftIfNeededAsync())
            return;

        ReleaseCompareHoldIfActive();
        StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
        await ViewModel.OpenFilesAsync(filePaths);
    }

    private void OnCloseFileRequested()
    {
        _ = CloseDocumentWithDraftGuardAsync();
    }

    private async Task CloseDocumentWithDraftGuardAsync()
    {
        if (!ViewModel.HasDocument && !ViewModel.HasSelectedFile)
            return;

        if (!await ConfirmDiscardUnsavedDraftIfNeededAsync())
            return;

        ReleaseCompareHoldIfActive();
        if (StageCanvas.PureMediaViewerControl.Visibility == Visibility.Visible)
            StageCanvas.PureMediaViewerControl.Close();

        ViewModel.CloseMedia();
        if (_isPreviewMaximized)
        {
            _isPreviewMaximized = false;
            ApplyLayoutVisibilityState();
        }
    }

    private async Task<bool> ConfirmDiscardUnsavedDraftIfNeededAsync()
    {
        if (!ViewModel.IsDraftDirty || XamlRoot == null)
            return true;

        string title = GetLocalizedOrFallback("EditPage_UnsavedDraftTitle", "存在未保存的编辑草稿");
        string message = GetLocalizedOrFallback("EditPage_UnsavedDraftMessage", "当前照片有尚未保存副本的修改，继续操作将丢弃这些内存草稿（原文件不会被改动）。是否继续？");
        string discard = GetLocalizedOrFallback("EditPage_UnsavedDraftDiscardBtn", "丢弃并继续");
        string cancel = GetLocalizedOrFallback("Msg_Cancel", "取消");

        return await DialogService.ShowDualAsync(XamlRoot, title, message, discard, cancel);
    }

    // ── 主舞台智能拖放（空态/完整实况态打开，单图/单视频缺口态智能合成） ──

    private async void StageCanvas_DragEnter(object sender, DragEventArgs e)
    {
        _isDropHasSupportedFiles = false;
        _stagedDropImagePaths = Array.Empty<string>();
        _stagedDropVideoPaths = Array.Empty<string>();
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var filePaths = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p) && EditViewModel.IsSupportedMediaExtension(Path.GetExtension(p)))
                .ToList();

            _stagedDropImagePaths = filePaths
                .Where(p => EditOpenPipeline.IsSupportedImage(Path.GetExtension(p)))
                .ToList();
            _stagedDropVideoPaths = filePaths
                .Where(p => EditOpenPipeline.IsSupportedVideo(Path.GetExtension(p)))
                .ToList();
            _isDropHasSupportedFiles = filePaths.Count > 0;
        }
        catch
        {
            _isDropHasSupportedFiles = false;
            _stagedDropImagePaths = Array.Empty<string>();
            _stagedDropVideoPaths = Array.Empty<string>();
        }
        finally
        {
            deferral.Complete();
        }
    }

    private string ResolveStageDropMessage()
    {
        if (ViewModel.HasDocument &&
            !ViewModel.HasEffectiveMotionVideo &&
            _stagedDropImagePaths.Count == 0 &&
            _stagedDropVideoPaths.Count == 1)
        {
            return GetLocalizedOrFallback("EditPage_DropAddVideoToCompose", "松开以添加动态视频，组合为实况照片");
        }

        if (ViewModel.HasDocument &&
            !ViewModel.HasEffectiveCoverPhoto &&
            _stagedDropVideoPaths.Count == 0 &&
            _stagedDropImagePaths.Count == 1)
        {
            return GetLocalizedOrFallback("EditPage_DropAddPhotoToCompose", "松开以添加封面照片，组合为实况照片");
        }

        if (_stagedDropImagePaths.Count == 1 && _stagedDropVideoPaths.Count == 1)
        {
            return GetLocalizedOrFallback("EditPage_DropOpenOrComposePair", "释放以打开或组合为实况照片");
        }

        return GetLocalizedOrFallback("EditPage_DropToView.Text", "释放以查看或自动配对实况照片");
    }

    private void StageCanvas_DragOver(object sender, DragEventArgs e)
    {
        if (_isDropHasSupportedFiles)
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.IsGlyphVisible = true;
            e.DragUIOverride.IsCaptionVisible = false;
            StageCanvas.SetDragOverlayVisible(true, ResolveStageDropMessage());
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
        e.Handled = true;
    }

    private void StageCanvas_DragLeave(object sender, DragEventArgs e)
    {
        _isDropHasSupportedFiles = false;
        _stagedDropImagePaths = Array.Empty<string>();
        _stagedDropVideoPaths = Array.Empty<string>();
        StageCanvas.SetDragOverlayVisible(false);
        e.Handled = true;
    }

    private async void StageCanvas_Drop(object sender, DragEventArgs e)
    {
        StageCanvas.SetDragOverlayVisible(false);
        _isDropHasSupportedFiles = false;
        _stagedDropImagePaths = Array.Empty<string>();
        _stagedDropVideoPaths = Array.Empty<string>();

        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
                return;

            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items
                .OfType<StorageFile>()
                .Select(f => f.Path)
                .Where(p => !string.IsNullOrWhiteSpace(p) && EditViewModel.IsSupportedMediaExtension(Path.GetExtension(p)))
                .ToList();

            if (paths.Count == 0)
                return;

            e.Handled = true;

            var imagePaths = paths.Where(p => EditOpenPipeline.IsSupportedImage(Path.GetExtension(p))).ToList();
            var videoPaths = paths.Where(p => EditOpenPipeline.IsSupportedVideo(Path.GetExtension(p))).ToList();

            // 智能组合：单图状态拖入 1 视频 / 单视频状态拖入 1 照片，直接补全当前实况双轨
            if (ViewModel.HasDocument &&
                !ViewModel.HasEffectiveMotionVideo &&
                imagePaths.Count == 0 &&
                videoPaths.Count == 1)
            {
                await ViewModel.SetMotionVideoFromSlotAsync(videoPaths[0]);
                return;
            }

            if (ViewModel.HasDocument &&
                !ViewModel.HasEffectiveCoverPhoto &&
                videoPaths.Count == 0 &&
                imagePaths.Count == 1)
            {
                await ViewModel.SetCoverPhotoFromSlotAsync(imagePaths[0]);
                return;
            }

            await OpenMediaWithDraftGuardAsync(paths);
        }
        catch (Exception ex)
        {
            LogService.FileOp($"EditPage StageCanvas Drop failed: {ex.GetType().Name}: {ex.Message}", LogLevel.Error, ex);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  右侧检查器折叠、拖拽比例分栏（窗口/全屏独立记忆）与窄窗适配
    // ══════════════════════════════════════════════════════════════

    private const double MinInspectorWidth = 260.0;
    private const double MaxInspectorWidthWindow = 480.0;
    private const double MaxInspectorWidthFullscreen = 640.0;
    private const double MinStageWidth = 340.0;
    private const double OverlayNarrowThreshold = 620.0;
    private const double DefaultInspectorRatioWindow = 0.30;
    private const double DefaultInspectorRatioFullscreen = 0.24;
    private const string RatioKeyWindow = "EditPage_InfoRatio_Window";
    private const string RatioKeyFullscreen = "EditPage_InfoRatio_Fullscreen";

    private bool _isWindowMaximized;
    private bool _isSplitterDragging;
    private double _splitterAnchorX;
    private double _splitterAnchorWidth;

    private string CurrentRatioKey => _isWindowMaximized ? RatioKeyFullscreen : RatioKeyWindow;
    private double DefaultRatioForCurrentMode => _isWindowMaximized ? DefaultInspectorRatioFullscreen : DefaultInspectorRatioWindow;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hWnd);

    private void UpdateMaximizedState()
    {
        bool maximized = false;
        var window = App.MainWindow;
        if (window != null)
            maximized = IsZoomed(WinRT.Interop.WindowNative.GetWindowHandle(window));
        _isWindowMaximized = maximized
            || App.MainWindow?.AppWindow?.Presenter is FullScreenPresenter;
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        bool wasMaximized = _isWindowMaximized;
        UpdateMaximizedState();
        if (args.DidPresenterChange || wasMaximized != _isWindowMaximized)
            ApplyLayoutVisibilityState();
    }

    private double MaxInspectorWidthFor(double totalWidth)
    {
        double maxByStage = Math.Max(MinInspectorWidth, totalWidth - MinStageWidth);
        if (!_isWindowMaximized)
            return Math.Min(MaxInspectorWidthWindow, maxByStage);
        return Math.Clamp(totalWidth * 0.45, MinInspectorWidth, Math.Min(MaxInspectorWidthFullscreen, maxByStage));
    }

    private void OnToggleInspectorRequested()
    {
        if (_isPreviewMaximized)
        {
            _isPreviewMaximized = false;
            _isInspectorOpen = true;
        }
        else
        {
            _isInspectorOpen = !_isInspectorOpen;
        }

        ApplyLayoutVisibilityState();
    }

    private void OnMaximizeToggleRequested()
    {
        if (!ViewModel.HasSelectedFile && !_isPreviewMaximized)
            return;

        _isPreviewMaximized = !_isPreviewMaximized;
        ApplyLayoutVisibilityState();
    }

    private void ApplyLayoutVisibilityState()
    {
        bool showInspector = _isInspectorOpen && !_isPreviewMaximized;

        WorkspaceRootGrid.Padding = _isPreviewMaximized
            ? new Thickness(0)
            : new Thickness(10, 4, 10, 10);
        WorkspaceRootGrid.RowSpacing = _isPreviewMaximized ? 0 : 6;

        TopBar.Visibility = _isPreviewMaximized ? Visibility.Collapsed : Visibility.Visible;
        TimelineControl.Visibility = _isPreviewMaximized ? Visibility.Collapsed : Visibility.Visible;
        TopBar.SetInspectorOpenVisual(_isInspectorOpen);
        StageCanvas.SetMaximizeState(_isPreviewMaximized);

        if (!showInspector)
        {
            Grid.SetColumn(InspectorPanel, 2);
            Grid.SetColumnSpan(InspectorPanel, 1);
            InspectorPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
            InspectorPanel.Margin = new Thickness(0);
            InspectorPanel.Width = double.NaN;
            InspectorPanel.Visibility = Visibility.Collapsed;
            GridSplitterHost.Visibility = Visibility.Collapsed;
            StageColumn.MinWidth = 0;
            StageColumn.Width = new GridLength(1, GridUnitType.Star);
            InspectorColumn.MinWidth = 0;
            InspectorColumn.Width = new GridLength(0);
            return;
        }

        double totalWidth = WorkspaceContentGrid.ActualWidth;
        bool useOverlay = totalWidth > 0 && totalWidth < OverlayNarrowThreshold;

        InspectorPanel.Visibility = Visibility.Visible;

        if (useOverlay)
        {
            // 超窄窗口下切换为右侧浮层，避免将暗房预览画布挤扁
            GridSplitterHost.Visibility = Visibility.Collapsed;
            StageColumn.MinWidth = 0;
            StageColumn.Width = new GridLength(1, GridUnitType.Star);
            InspectorColumn.MinWidth = 0;
            InspectorColumn.Width = new GridLength(0);

            Grid.SetColumn(InspectorPanel, 0);
            Grid.SetColumnSpan(InspectorPanel, 3);
            InspectorPanel.HorizontalAlignment = HorizontalAlignment.Right;
            InspectorPanel.Margin = new Thickness(8, 0, 0, 0);
            InspectorPanel.Width = Math.Clamp(totalWidth * 0.62, MinInspectorWidth, 300.0);
            return;
        }

        Grid.SetColumn(InspectorPanel, 2);
        Grid.SetColumnSpan(InspectorPanel, 1);
        InspectorPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
        InspectorPanel.Margin = new Thickness(0);
        InspectorPanel.Width = double.NaN;
        GridSplitterHost.Visibility = Visibility.Visible;
        StageColumn.MinWidth = MinStageWidth;
        InspectorColumn.MinWidth = MinInspectorWidth;

        ApplyCurrentInspectorRatio();
    }

    private void WorkspaceContentGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isSplitterDragging)
            return;

        UpdateMaximizedState();
        ApplyLayoutVisibilityState();
    }

    private void ApplyCurrentInspectorRatio()
    {
        UpdateMaximizedState();
        double ratio = AppSettingsService.GetValue(CurrentRatioKey, DefaultRatioForCurrentMode);
        ApplyInspectorRatio(ratio);
    }

    private double ApplyInspectorRatio(double ratio)
    {
        double total = WorkspaceContentGrid.ActualWidth;
        if (total <= 0)
        {
            double clampedFallback = Math.Clamp(ratio, 0.16, 0.45);
            StageColumn.Width = new GridLength(1.0 - clampedFallback, GridUnitType.Star);
            InspectorColumn.Width = new GridLength(clampedFallback, GridUnitType.Star);
            return clampedFallback;
        }

        double maxInspector = MaxInspectorWidthFor(total);
        double px = Math.Clamp(ratio * total, MinInspectorWidth, maxInspector);
        double appliedRatio = Math.Clamp(px / total, 0.12, 0.55);

        StageColumn.Width = new GridLength(1.0 - appliedRatio, GridUnitType.Star);
        InspectorColumn.Width = new GridLength(appliedRatio, GridUnitType.Star);
        return appliedRatio;
    }

    private void SaveCurrentInspectorRatio(double? ratio = null)
    {
        UpdateMaximizedState();
        if (ratio is null)
        {
            double total = WorkspaceContentGrid.ActualWidth;
            double px = InspectorPanel.ActualWidth;
            if (total <= 0 || px <= 0) return;
            ratio = Math.Clamp(px / total, 0.12, 0.55);
        }

        AppSettingsService.SetValue(CurrentRatioKey, Math.Round(ratio.Value, 4));
    }

    private void Splitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        UpdateMaximizedState();
        _isSplitterDragging = true;
        var point = e.GetCurrentPoint(WorkspaceContentGrid);
        _splitterAnchorX = point.Position.X;
        _splitterAnchorWidth = InspectorPanel.ActualWidth;
        SplitterHoverIndicator.Opacity = 0.85;
        GridSplitterHost.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void Splitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSplitterDragging) return;

        double total = WorkspaceContentGrid.ActualWidth;
        if (total <= 0) return;

        var point = e.GetCurrentPoint(WorkspaceContentGrid);
        // 检查器位于右侧：向左拖（X 减小）增加检查器宽度，向右拖减小宽度
        double newWidth = _splitterAnchorWidth - (point.Position.X - _splitterAnchorX);
        newWidth = Math.Clamp(newWidth, MinInspectorWidth, MaxInspectorWidthFor(total));

        StageColumn.Width = new GridLength(1, GridUnitType.Star);
        InspectorColumn.Width = new GridLength(newWidth);
        e.Handled = true;
    }

    private void Splitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSplitterDragging) return;
        _isSplitterDragging = false;
        GridSplitterHost.ReleasePointerCapture(e.Pointer);
        SplitterHoverIndicator.Opacity = 0;
        SaveCurrentInspectorRatio();
        ApplyCurrentInspectorRatio();
        e.Handled = true;
    }

    private void Splitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isSplitterDragging = false;
        SplitterHoverIndicator.Opacity = 0;
        ProtectedCursor = null;
    }

    private InputSystemCursor? _splitterCursor;

    private void Splitter_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _splitterCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        if (!ReferenceEquals(ProtectedCursor, _splitterCursor))
            ProtectedCursor = _splitterCursor;
        SplitterHoverIndicator.Opacity = _isSplitterDragging ? 0.85 : 0.45;
    }

    private void Splitter_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isSplitterDragging)
        {
            ProtectedCursor = null;
            SplitterHoverIndicator.Opacity = 0;
        }
    }

    private void Splitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        UpdateMaximizedState();
        double applied = ApplyInspectorRatio(DefaultRatioForCurrentMode);
        SaveCurrentInspectorRatio(applied);
        e.Handled = true;
    }

    // ══════════════════════════════════════════════════════════════
    //  画布缩放、按住对比原封面与视频播放联动
    // ══════════════════════════════════════════════════════════════

    private bool IsVideoActive() =>
        StageCanvas.PureMediaViewerControl.Visibility == Visibility.Visible &&
        StageCanvas.PureMediaViewerControl.Opacity > 0.99;

    private void OnZoomInRequested()
    {
        if (IsVideoActive())
            StageCanvas.PureMediaViewerControl.ZoomIn();
        else
            StageCanvas.PhotoViewerControl.ZoomIn();
        UpdateZoomPercentDisplay();
    }

    private void OnZoomOutRequested()
    {
        if (IsVideoActive())
            StageCanvas.PureMediaViewerControl.ZoomOut();
        else
            StageCanvas.PhotoViewerControl.ZoomOut();
        UpdateZoomPercentDisplay();
    }

    private void OnZoomResetRequested()
    {
        if (IsVideoActive())
            StageCanvas.PureMediaViewerControl.ToggleFitVsPixel();
        else
            StageCanvas.PhotoViewerControl.ToggleFitVsPixel();
        UpdateZoomPercentDisplay();
    }

    private void UpdateZoomPercentDisplay()
    {
        double scale = IsVideoActive()
            ? StageCanvas.PureMediaViewerControl.CurrentScale
            : StageCanvas.PhotoViewerControl.CurrentScale;
        StageCanvas.SetZoomPercentText((int)Math.Round(scale * 100));
    }

    private void OnPhotoViewerScaleChanged(double newScale)
    {
        _sharedZoomScale = newScale;
        if (!IsVideoActive())
            UpdateZoomPercentDisplay();
    }

    private void OnPureMediaViewerScaleChanged(double newScale)
    {
        _sharedZoomScale = newScale;
        if (IsVideoActive())
            UpdateZoomPercentDisplay();
    }

    private void OnCompareHoldStarted()
    {
        if (!ViewModel.CanCompareOriginalCover) return;
        _isComparePointerHeld = true;
        StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
        _ = ViewModel.BeginCompareOriginalCoverAsync();
    }

    private void OnCompareHoldEnded()
    {
        if (!_isComparePointerHeld) return;
        _isComparePointerHeld = false;
        if (!_isCompareKeyHeld)
            _ = ViewModel.EndCompareOriginalCoverAsync();
    }

    private void ReleaseCompareHoldIfActive()
    {
        bool wasHeld = _isComparePointerHeld || _isCompareKeyHeld || ViewModel.IsComparingOriginalCover;
        _isComparePointerHeld = false;
        _isCompareKeyHeld = false;
        StageCanvas.ReleaseCompareHoldVisual();
        if (wasHeld)
            _ = ViewModel.EndCompareOriginalCoverAsync();
    }

    private void OnTimelinePlayPauseRequested()
    {
        _ = ToggleTimelinePlaybackAsync();
    }

    private void OnPreviewMuteToggleRequested()
    {
        ViewModel.IsMuted = !ViewModel.IsMuted;
        StageCanvas.PureMediaViewerControl.IsMuted = ViewModel.IsMuted;
        TimelineControl.RefreshVisuals();
    }

    private void OnTimelineUserSeekStarted()
    {
        StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
    }

    private bool IsStandaloneVideoFallbackActive =>
        ViewModel.IsSelectedFileVideo &&
        !ViewModel.HasEffectiveCoverPhoto &&
        ViewModel.TimelineState == TimelineState.Failed;

    private async Task ToggleTimelinePlaybackAsync()
    {
        var mediaViewer = StageCanvas.PureMediaViewerControl;
        var photoViewer = StageCanvas.PhotoViewerControl;

        if (IsStandaloneVideoFallbackActive)
        {
            mediaViewer.TogglePlayback();
            return;
        }

        if (!ViewModel.CanPlayLivePhoto)
            return;

        if (_isTimelinePlaybackActive || mediaViewer.Visibility == Visibility.Visible)
        {
            StopTimelinePlaybackIfActive(snapToPlaybackPos: true);
            return;
        }

        ReleaseCompareHoldIfActive();

        var videoPath = await ViewModel.GetPlayableMotionVideoAsync();
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return;

        try
        {
            var mediaSource = MediaSource.CreateFromUri(new Uri(videoPath));
            bool loop = ViewModel.IsLoopPlaybackEnabled;

            mediaViewer.IsLoopingEnabled = loop;
            mediaViewer.AutoCloseOnEnd = !loop;
            mediaViewer.ShowCloseButton = false;
            mediaViewer.ShowTransportControls = false;
            mediaViewer.ZoomEnabled = true;

            var photoState = photoViewer.GetZoomPanState();
            _sharedZoomScale = photoState.scale;
            _sharedPanX = photoState.panX;
            _sharedPanY = photoState.panY;

            TimeSpan startPos = TimeSpan.Zero;
            var selected = ViewModel.SelectedTimelineFrame;
            if (selected != null && ViewModel.TimelineFrames.Count > 1)
            {
                int idx = ViewModel.TimelineFrames.IndexOf(selected);
                if (idx > 0 && idx < ViewModel.TimelineFrames.Count - 1)
                    startPos = selected.Timestamp;
            }

            if (ViewModel.HasTrimDraft)
            {
                long startUs = startPos.Ticks / 10L;
                long trimStartUs = ViewModel.EffectiveTrimStartUs;
                long trimEndUs = ViewModel.EffectiveTrimEndUs;
                if (startUs < trimStartUs || startUs >= Math.Max(trimStartUs, trimEndUs - 50_000L))
                    startPos = TimeSpan.FromTicks(trimStartUs * 10L);
            }

            mediaViewer.VideoSource = mediaSource;

            var tcs = new TaskCompletionSource<bool>();
            Action onOpened = null!;
            onOpened = () =>
            {
                mediaViewer.VideoOpened -= onOpened;
                photoViewer.Opacity = 0;
                _isTimelinePlaybackActive = true;
                _hasPendingStopSnap = false;
                mediaViewer.ShowDirectAt(startPos, autoPlay: true);
                mediaViewer.ApplyZoomPanState(_sharedZoomScale, _sharedPanX, _sharedPanY);
                tcs.TrySetResult(true);
            };
            mediaViewer.VideoOpened += onOpened;

            await Task.WhenAny(tcs.Task, Task.Delay(3000));

            if (mediaViewer.Visibility != Visibility.Visible)
            {
                mediaViewer.VideoOpened -= onOpened;
                _isTimelinePlaybackActive = false;
                ViewModel.IsTimelinePlaying = false;
                photoViewer.Opacity = 1;
                TimelineControl.RefreshVisuals();
                return;
            }

            mediaViewer.IsMuted = ViewModel.IsMuted;
            ViewModel.IsTimelinePlaying = true;
            TimelineControl.RefreshVisuals();
            StageCanvas.UpdateContextBadgeVisual();
        }
        catch (Exception ex)
        {
            LogService.Debug($"[EditPage] Timeline playback failed: {ex.Message}", LogSource.UI);
            _isTimelinePlaybackActive = false;
            ViewModel.IsTimelinePlaying = false;
            photoViewer.Opacity = 1;
            TimelineControl.RefreshVisuals();
        }
    }

    private void StopTimelinePlaybackIfActive(bool snapToPlaybackPos)
    {
        var mediaViewer = StageCanvas.PureMediaViewerControl;
        if (!_isTimelinePlaybackActive && mediaViewer.Visibility != Visibility.Visible)
            return;

        if (IsStandaloneVideoFallbackActive)
            return;

        if (snapToPlaybackPos)
        {
            _pendingStopSnapPosition = mediaViewer.CurrentPosition;
            _hasPendingStopSnap = true;
            _suppressCloseResetSelection = false;
        }
        else
        {
            _hasPendingStopSnap = false;
            _suppressCloseResetSelection = true;
        }

        mediaViewer.Close();
    }

    private void OnPureMediaViewerCloseRequested(object? sender, EventArgs e)
    {
        if (_isApplyingPreviewMode) return;

        var mediaViewer = StageCanvas.PureMediaViewerControl;
        var photoViewer = StageCanvas.PhotoViewerControl;

        bool wasTimelinePlayback = _isTimelinePlaybackActive;
        _isTimelinePlaybackActive = false;
        ViewModel.IsTimelinePlaying = false;
        TimelineControl.RefreshVisuals();
        StageCanvas.UpdateContextBadgeVisual();

        var videoState = mediaViewer.GetZoomPanState();
        _sharedZoomScale = videoState.scale;
        _sharedPanX = videoState.panX;
        _sharedPanY = videoState.panY;

        photoViewer.Opacity = 1;
        photoViewer.ApplyZoomPanState(_sharedZoomScale, _sharedPanX, _sharedPanY);
        UpdateZoomPercentDisplay();

        if (wasTimelinePlayback && !IsStandaloneVideoFallbackActive)
        {
            if (_hasPendingStopSnap)
            {
                var snapPos = _pendingStopSnapPosition;
                _hasPendingStopSnap = false;
                ViewModel.SelectTimelineFrameFromPlaybackPause(snapPos);
            }
            else if (!_suppressCloseResetSelection)
            {
                var fallbackFrame = ViewModel.SelectedTimelineFrame ?? ViewModel.TimelineFrames.FirstOrDefault();
                if (fallbackFrame != null)
                    ViewModel.SelectTimelineFrameProgrammatically(fallbackFrame);
            }
        }

        _hasPendingStopSnap = false;
        _suppressCloseResetSelection = false;
    }

    private void OnPureMediaViewerPlaybackStateChanged(bool isPlaying)
    {
        if (_isApplyingPreviewMode || IsStandaloneVideoFallbackActive)
            return;

        if (_isTimelinePlaybackActive)
        {
            ViewModel.IsTimelinePlaying = isPlaying;
            TimelineControl.RefreshVisuals();
            StageCanvas.UpdateContextBadgeVisual();
        }
    }

    private void OnPureMediaViewerPlaybackPositionChanged(TimeSpan position, TimeSpan duration)
    {
        if (!_isTimelinePlaybackActive || IsStandaloneVideoFallbackActive)
            return;

        if (ViewModel.HasTrimDraft && ViewModel.EffectiveTrimEndUs > ViewModel.EffectiveTrimStartUs)
        {
            long posUs = position.Ticks / 10L;
            if (posUs >= ViewModel.EffectiveTrimEndUs)
            {
                if (ViewModel.IsLoopPlaybackEnabled)
                    StageCanvas.PureMediaViewerControl.SeekTo(TimeSpan.FromTicks(ViewModel.EffectiveTrimStartUs * 10L));
                else
                    StopTimelinePlaybackIfActive(snapToPlaybackPos: true);
                return;
            }
        }

        ViewModel.UpdatePlaybackClock(position, duration);
        TimelineControl.SyncPlaybackVisual(position);
    }

    // ── 纯视频 vs 图片/实况预览模式切换 ──

    private void CancelVideoPreviewLoad()
    {
        _videoPreviewCts?.Cancel();
        _videoPreviewCts?.Dispose();
        _videoPreviewCts = null;
    }

    private async Task ApplyPreviewModeAsync()
    {
        int gen = Interlocked.Increment(ref _previewModeGeneration);
        CancelVideoPreviewLoad();
        var cts = new CancellationTokenSource();
        _videoPreviewCts = cts;
        var token = cts.Token;

        var expectedDoc = ViewModel.CurrentDocument;
        var expectedPath = expectedDoc?.PrimaryPath ?? ViewModel.SelectedFilePath;
        bool isVideoFallback = expectedDoc?.MediaKind == EditMediaKind.Video &&
                               !ViewModel.HasEffectiveCoverPhoto &&
                               ViewModel.TimelineState == TimelineState.Failed;

        var mediaViewer = StageCanvas.PureMediaViewerControl;
        var photoViewer = StageCanvas.PhotoViewerControl;

        _isApplyingPreviewMode = true;
        try
        {
            if (mediaViewer.Visibility == Visibility.Visible)
                mediaViewer.Close();
            _isTimelinePlaybackActive = false;
            ViewModel.IsTimelinePlaying = false;
            ResetSystemMediaMetadata();

            bool IsStale() =>
                token.IsCancellationRequested ||
                gen != Volatile.Read(ref _previewModeGeneration) ||
                (expectedDoc != null && !ReferenceEquals(ViewModel.CurrentDocument, expectedDoc)) ||
                !string.Equals(ViewModel.SelectedFilePath, expectedPath, StringComparison.OrdinalIgnoreCase);

            if (isVideoFallback && !string.IsNullOrEmpty(expectedPath) && File.Exists(expectedPath))
            {
                try
                {
                    var storageFile = await StorageFile.GetFileFromPathAsync(expectedPath);
                    if (IsStale()) return;

                    var mediaSource = MediaSource.CreateFromStorageFile(storageFile);
                    var playbackItem = new MediaPlaybackItem(mediaSource)
                    {
                        AutoLoadedDisplayProperties = AutoLoadedDisplayPropertyKind.None
                    };
                    var displayProps = playbackItem.GetDisplayProperties();
                    displayProps.Type = MediaPlaybackType.Video;
                    displayProps.VideoProperties.Title = Path.GetFileNameWithoutExtension(expectedPath);
                    playbackItem.ApplyDisplayProperties(displayProps);

                    if (IsStale()) return;

                    mediaViewer.AutoCloseOnEnd = false;
                    mediaViewer.ShowCloseButton = false;
                    mediaViewer.ShowTransportControls = true;
                    mediaViewer.ZoomEnabled = false;
                    mediaViewer.IsMuted = false;

                    mediaViewer.SetPlaybackSource(playbackItem);
                    mediaViewer.Play();

                    _systemMediaMetadataCts = new CancellationTokenSource();
                    _ = UpdateSystemMediaThumbnailAsync(playbackItem, expectedPath, _systemMediaMetadataCts.Token);

                    await Task.Delay(100, token);
                    if (IsStale()) return;

                    StageCanvas.SetZoomControlsVisible(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (IsStale()) return;
                    LogService.Debug($"[EditPage] Standalone video autoplay failed: {ex.Message}", LogSource.UI);
                }
            }

            if (IsStale()) return;

            photoViewer.Visibility = Visibility.Visible;
            photoViewer.Opacity = 1;
            StageCanvas.SetZoomControlsVisible(ViewModel.HasSelectedFile);
        }
        finally
        {
            if (gen == Volatile.Read(ref _previewModeGeneration))
                _isApplyingPreviewMode = false;
        }
    }

    private void ResetSystemMediaMetadata()
    {
        _systemMediaMetadataCts?.Cancel();
        _systemMediaMetadataCts?.Dispose();
        _systemMediaMetadataCts = null;

        _systemMediaThumbnailStream?.Dispose();
        _systemMediaThumbnailStream = null;
    }

    private async Task UpdateSystemMediaThumbnailAsync(
        MediaPlaybackItem playbackItem,
        string videoPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var (data, _, _) = await ThumbnailService.LoadVideoThumbnailDataAsync(videoPath, 320, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (data.Length == 0) return;

            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream))
            {
                writer.WriteBytes(data);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);

            if (cancellationToken.IsCancellationRequested)
            {
                stream.Dispose();
                return;
            }

            var displayProps = playbackItem.GetDisplayProperties();
            displayProps.Thumbnail = RandomAccessStreamReference.CreateFromStream(stream);
            playbackItem.ApplyDisplayProperties(displayProps);

            _systemMediaThumbnailStream?.Dispose();
            _systemMediaThumbnailStream = stream;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Debug($"[EditPage] SMTC thumbnail update failed: {ex.Message}", LogSource.UI);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  桌面端全局快捷键路由
    // ══════════════════════════════════════════════════════════════

    private void AttachKeyboardShortcuts()
    {
        if (_keyboardInputHost != null || App.MainWindow?.Content is not UIElement host)
            return;

        host.PreviewKeyDown += OnHostPreviewKeyDown;
        host.PreviewKeyUp += OnHostPreviewKeyUp;
        _keyboardInputHost = host;
    }

    private void DetachKeyboardShortcuts()
    {
        if (_keyboardInputHost == null)
            return;

        _keyboardInputHost.PreviewKeyDown -= OnHostPreviewKeyDown;
        _keyboardInputHost.PreviewKeyUp -= OnHostPreviewKeyUp;
        _keyboardInputHost = null;
    }

    private void OnHostPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        const VirtualKey oemPipe = (VirtualKey)220;
        if (e.Key == oemPipe && _isCompareKeyHeld)
        {
            _isCompareKeyHeld = false;
            if (!_isComparePointerHeld)
                _ = ViewModel.EndCompareOriginalCoverAsync();
            e.Handled = true;
        }
    }

    private void OnHostPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (App.MainWindow is MainWindow { Lightbox.IsOpen: true })
            return;

        DependencyObject? focused = _keyboardInputHost?.XamlRoot != null
            ? FocusManager.GetFocusedElement(_keyboardInputHost.XamlRoot) as DependencyObject
            : null;
        if (ShouldPreserveControlInput(focused))
            return;

        const VirtualKey oemPlus = (VirtualKey)187;
        const VirtualKey oemMinus = (VirtualKey)189;
        const VirtualKey oemPipe = (VirtualKey)220;

        bool ctrl = IsModifierDown(VirtualKey.Control);
        bool shift = IsModifierDown(VirtualKey.Shift);
        bool alt = IsModifierDown(VirtualKey.Menu);

        bool noMod = !ctrl && !shift && !alt;
        bool onlyCtrl = ctrl && !shift && !alt;
        bool ctrlShift = ctrl && shift && !alt;
        bool onlyShift = shift && !ctrl && !alt;
        bool onlyAlt = alt && !ctrl && !shift;

        if ((noMod || onlyShift) && (e.Key is VirtualKey.Add or oemPlus))
        {
            if (ViewModel.HasSelectedFile)
            {
                OnZoomInRequested();
                e.Handled = true;
            }
        }
        else if (noMod && (e.Key is VirtualKey.Subtract or oemMinus))
        {
            if (ViewModel.HasSelectedFile)
            {
                OnZoomOutRequested();
                e.Handled = true;
            }
        }
        else if (noMod && e.Key == VirtualKey.Number0)
        {
            if (ViewModel.HasSelectedFile)
            {
                if (IsVideoActive())
                    StageCanvas.PureMediaViewerControl.ResetToFit();
                else
                    StageCanvas.PhotoViewerControl.ResetToFit();
                UpdateZoomPercentDisplay();
                e.Handled = true;
            }
        }
        else if (noMod && e.Key == VirtualKey.Space)
        {
            if (IsStandaloneVideoFallbackActive)
            {
                StageCanvas.PureMediaViewerControl.TogglePlayback();
                e.Handled = true;
            }
            else if (ViewModel.CanPlayLivePhoto)
            {
                _ = ToggleTimelinePlaybackAsync();
                e.Handled = true;
            }
        }
        else if (noMod && e.Key == oemPipe)
        {
            if (ViewModel.CanCompareOriginalCover)
            {
                if (!_isCompareKeyHeld)
                {
                    _isCompareKeyHeld = true;
                    StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
                    _ = ViewModel.BeginCompareOriginalCoverAsync();
                }
                e.Handled = true;
            }
        }
        else if (noMod && e.Key is VirtualKey.Left or VirtualKey.Right)
        {
            if (IsStandaloneVideoFallbackActive)
            {
                StageCanvas.PureMediaViewerControl.SeekBy(TimeSpan.FromSeconds(e.Key == VirtualKey.Left ? -5 : 5));
                e.Handled = true;
            }
            else if (ViewModel.HasTimelineFrames)
            {
                StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
                if (e.Key == VirtualKey.Left) ViewModel.NavigatePreviousFrame();
                else ViewModel.NavigateNextFrame();
                e.Handled = true;
            }
        }
        else if (noMod && e.Key is VirtualKey.Home or VirtualKey.End)
        {
            if (ViewModel.HasTimelineFrames)
            {
                StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
                int target = e.Key == VirtualKey.Home ? 0 : ViewModel.TimelineFrames.Count - 1;
                ViewModel.SelectTimelineFrameByIndex(target, interactive: false);
                e.Handled = true;
            }
        }
        else if (noMod && e.Key == VirtualKey.I)
        {
            if (ViewModel.CanEditTrim)
            {
                StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
                e.Handled = TryExecuteCommand(ViewModel.SetTrimStartAtCurrentFrameCommand);
            }
        }
        else if (noMod && e.Key == VirtualKey.O)
        {
            if (ViewModel.CanEditTrim)
            {
                StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
                e.Handled = TryExecuteCommand(ViewModel.SetTrimEndAtCurrentFrameCommand);
            }
        }
        else if (onlyShift && e.Key == VirtualKey.O)
        {
            StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
            e.Handled = TryExecuteCommand(ViewModel.GoToOriginalPhotoCommand);
        }
        else if (noMod && e.Key == VirtualKey.K)
        {
            StopTimelinePlaybackIfActive(snapToPlaybackPos: false);
            e.Handled = TryExecuteCommand(ViewModel.GoToKeyPhotoCommand);
        }
        else if (noMod && e.Key == VirtualKey.M)
        {
            if (IsStandaloneVideoFallbackActive)
            {
                StageCanvas.PureMediaViewerControl.ToggleMute();
                e.Handled = true;
            }
            else if (ViewModel.CanPlayLivePhoto)
            {
                OnPreviewMuteToggleRequested();
                e.Handled = true;
            }
        }
        else if (noMod && e.Key == VirtualKey.F11)
        {
            if (ViewModel.HasSelectedFile || _isPreviewMaximized)
            {
                OnMaximizeToggleRequested();
                e.Handled = true;
            }
        }
        else if (noMod && e.Key == VirtualKey.Escape)
        {
            if (ViewModel.CanPlayLivePhoto && IsVideoActive())
            {
                StopTimelinePlaybackIfActive(snapToPlaybackPos: true);
                e.Handled = true;
            }
            else if (_isPreviewMaximized)
            {
                OnMaximizeToggleRequested();
                e.Handled = true;
            }
        }
        else if (onlyCtrl && e.Key == VirtualKey.O)
        {
            _ = PickAndOpenFilesAsync();
            e.Handled = true;
        }
        else if (onlyCtrl && e.Key == VirtualKey.W)
        {
            _ = CloseDocumentWithDraftGuardAsync();
            e.Handled = true;
        }
        else if (onlyCtrl && e.Key == VirtualKey.Z)
        {
            e.Handled = TryExecuteCommand(ViewModel.UndoCommand);
        }
        else if ((onlyCtrl && e.Key == VirtualKey.Y) || (ctrlShift && e.Key == VirtualKey.Z))
        {
            e.Handled = TryExecuteCommand(ViewModel.RedoCommand);
        }
        else if (onlyCtrl && e.Key == VirtualKey.I)
        {
            OnToggleInspectorRequested();
            e.Handled = true;
        }
        else if (onlyCtrl && e.Key == VirtualKey.S)
        {
            e.Handled = TryExecuteCommand(ViewModel.SaveCommand);
        }
        else if (ctrlShift && e.Key == VirtualKey.S)
        {
            e.Handled = TryExecuteCommand(ViewModel.SaveAsCommand);
        }
        else if (onlyCtrl && e.Key == VirtualKey.E)
        {
            e.Handled = TryExecuteCommand(ViewModel.ExportCurrentFrameCommand);
        }
        else if (ctrlShift && e.Key == VirtualKey.E)
        {
            e.Handled = TryExecuteCommand(ViewModel.ExportAllFramesCommand);
        }
        else if (onlyAlt && e.Key == VirtualKey.E)
        {
            TopBar.ShowExportMenu();
            e.Handled = true;
        }
    }

    private static bool TryExecuteCommand(System.Windows.Input.ICommand command)
    {
        if (!command.CanExecute(null))
            return false;
        command.Execute(null);
        return true;
    }

    private static bool ShouldPreserveControlInput(DependencyObject? source)
    {
        for (DependencyObject? cur = source; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is TextBox or RichEditBox or PasswordBox or NumberBox or ComboBox or Slider or DatePicker or TimePicker)
                return true;
        }
        return false;
    }

    private static bool IsModifierDown(VirtualKey key)
    {
        if (IsKeyDown(key)) return true;
        return key switch
        {
            VirtualKey.Control => IsKeyDown(VirtualKey.LeftControl) || IsKeyDown(VirtualKey.RightControl),
            VirtualKey.Shift => IsKeyDown(VirtualKey.LeftShift) || IsKeyDown(VirtualKey.RightShift),
            VirtualKey.Menu => IsKeyDown(VirtualKey.LeftMenu) || IsKeyDown(VirtualKey.RightMenu),
            _ => false
        };
    }

    private static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private static string GetLocalizedOrFallback(string key, string fallback)
    {
        string value = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(value) || string.Equals(value, key, StringComparison.Ordinal)
            ? fallback
            : value;
    }
}
