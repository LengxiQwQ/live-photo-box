using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using LivePhotoBox.Controls.Editor;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Views;

/// <summary>
/// 编辑页精简组装壳层：
/// 编排顶栏 (<see cref="EditTopBar"/>)、暗房双层舞台 (<see cref="EditStageCanvas"/>)、
/// 3 Tab 检查器 (<see cref="EditInspectorPanel"/>)、一体化时间轴 (<see cref="EditTimelineControl"/>)、
/// 快捷键路由 (<see cref="EditShortcutRouter"/>) 与拖放协调器 (<see cref="EditorDropCoordinator"/>)。
/// </summary>
public partial class EditPage : UserControl
{
    public EditViewModel ViewModel { get; }

    private readonly DualModeSplitterPersistence _splitterPersistence;
    private readonly EditShortcutRouter _shortcutRouter;
    private readonly EditorDropCoordinator _dropCoordinator;
    private bool _isCleanedUp;

    public EditPage()
    {
        ViewModel = new EditViewModel
        {
            IsInspectorOpen = WindowLayoutMemoryService.ReadSaved(WindowLayoutMemoryService.EditInspectorOpenKey, true)
        };
        DataContext = ViewModel;
        InitializeComponent();

        _splitterPersistence = new DualModeSplitterPersistence(
            grid: WorkspaceContentGrid,
            splitter: InspectorSplitter,
            targetColumnIndex: 2,
            windowRatioKey: WindowLayoutMemoryService.EditRatioWindowKey,
            fullscreenRatioKey: WindowLayoutMemoryService.EditRatioFullscreenKey,
            legacyPixelKey: null,
            defaultWindowRatio: 0.295,
            defaultFullscreenRatio: 0.235,
            minPanelWidth: 260,
            maxWindowPanelWidth: 460,
            maxFullscreenPanelWidth: 840,
            minOppositeStarWidth: 340,
            isPanelVisible: () => ViewModel.IsInspectorOpen);

        if (!ViewModel.IsInspectorOpen && WorkspaceContentGrid.ColumnDefinitions.Count >= 3)
        {
            WorkspaceContentGrid.ColumnDefinitions[2].MinWidth = 0;
            WorkspaceContentGrid.ColumnDefinitions[2].Width = new GridLength(0);
        }

        StageCanvas.AttachViewModel(ViewModel);
        TimelineControl.AttachViewModel(ViewModel);
        StageCanvas.AttachExternalThumbLookup(TimelineControl.TryGetCachedExternalImageThumb);

        TimelineControl.UserSeekStarted += OnTimelineUserSeekStarted;
        TimelineControl.HoverLoupeChanged += OnTimelineHoverLoupeChanged;
        StageCanvas.PlaybackVisualSyncRequested += OnStagePlaybackVisualSyncRequested;

        _shortcutRouter = new EditShortcutRouter(this, ViewModel, TopBar, StageCanvas, TimelineControl);
        _dropCoordinator = new EditorDropCoordinator(EditPageRootGrid, ViewModel, StageCanvas, InspectorPanel);

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        AttachedToVisualTree += OnEditPageAttached;
        DetachedFromVisualTree += OnEditPageDetached;

        UpdatePageChromeLayout();
    }

    public void HandleWindowKeyDown(KeyEventArgs e) => _shortcutRouter.HandleKeyDown(e);

    public void HandleWindowKeyUp(KeyEventArgs e) => _shortcutRouter.HandleKeyUp(e);

    public void ReleaseHeldShortcuts() => _shortcutRouter.ReleaseHeldShortcuts();

    public void PauseIfPlaying() => StageCanvas.PauseIfPlaying();

    public void CleanupResources()
    {
        if (_isCleanedUp)
            return;
        _isCleanedUp = true;

        _shortcutRouter.Dispose();
        _dropCoordinator.Detach();
        InspectorPanel.CloseTransientEditors();

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        AttachedToVisualTree -= OnEditPageAttached;
        DetachedFromVisualTree -= OnEditPageDetached;

        TimelineControl.UserSeekStarted -= OnTimelineUserSeekStarted;
        TimelineControl.HoverLoupeChanged -= OnTimelineHoverLoupeChanged;
        StageCanvas.PlaybackVisualSyncRequested -= OnStagePlaybackVisualSyncRequested;

        StageCanvas.AttachExternalThumbLookup(null);
        StageCanvas.CleanupResources();
        TimelineControl.AttachViewModel(null);
        ViewModel.Cleanup();
    }

    public Task<bool> OpenExternalFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0)
            return Task.FromResult(false);
        return ViewModel.OpenFilesAsync(paths);
    }

    public Task<bool> OpenExternalFileAsync(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
            return Task.FromResult(false);
        return ViewModel.OpenFilesAsync([localPath]);
    }

    private void OnEditPageAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_isCleanedUp)
            return;

        UpdatePageChromeLayout();
        StageCanvas.OnPageAttached();
    }

    private void OnEditPageDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        _shortcutRouter.ReleaseHeldShortcuts();
        _dropCoordinator.ClearAllVisuals();
        InspectorPanel.CloseTransientEditors();
        StageCanvas.OnPageDetached();
    }

    private void OnTimelineUserSeekStarted() => StageCanvas.PauseIfPlaying();

    private void OnTimelineHoverLoupeChanged(TimelineHoverLoupeInfo? info) =>
        StageCanvas.UpdateHoverLoupe(info, TimelineControl.ViewportWidth);

    private void OnStagePlaybackVisualSyncRequested(TimeSpan? position)
    {
        if (position.HasValue)
            TimelineControl.SyncPlaybackVisual(position.Value);
        else
            TimelineControl.ClearPlaybackVisual();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditViewModel.IsInspectorOpen) &&
            WorkspaceContentGrid.ColumnDefinitions.Count >= 3)
        {
            if (ViewModel.IsInspectorOpen)
            {
                WorkspaceContentGrid.ColumnDefinitions[2].MinWidth = 260;
                _splitterPersistence.ApplySavedRatioForCurrentMode();
            }
            else
            {
                WorkspaceContentGrid.ColumnDefinitions[2].MinWidth = 0;
                WorkspaceContentGrid.ColumnDefinitions[2].Width = new GridLength(0);
            }

            if (!ViewModel.IsCanvasMaximized && SettingsViewModel.Instance.IsRememberWindowLayout)
                AppSettingsService.SetValue(WindowLayoutMemoryService.EditInspectorOpenKey, ViewModel.IsInspectorOpen);
        }
        else if (e.PropertyName == nameof(EditViewModel.IsCanvasMaximized))
        {
            UpdatePageChromeLayout();
        }
        else if (e.PropertyName == nameof(EditViewModel.CurrentDocument))
        {
            InspectorPanel.CloseTransientEditors();
            _shortcutRouter.ReleaseHeldShortcuts();
            _dropCoordinator.ClearAllVisuals();
        }
    }

    private void UpdatePageChromeLayout()
    {
        bool isMax = ViewModel.IsCanvasMaximized;
        EditPageRootGrid.Margin = isMax
            ? new Thickness(0)
            : new Thickness(8, 2, 8, 8);
        EditPageRootGrid.RowSpacing = isMax ? 0 : 6;
    }
}
