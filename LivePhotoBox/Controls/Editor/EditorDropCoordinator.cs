using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.ViewModels.Editor;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 编辑页全局拖放协调器：
/// 统一编排舞台拖放卡片、检查器封面/视频槽位高亮以及非目标区域死区吸收，
/// 彻底杜绝拖偏时事件冒泡到 <c>MainWindow</c> 误替换当前文档，并确保所有异步落点操作均有异常观测。
/// </summary>
public sealed class EditorDropCoordinator
{
    private readonly Control _rootTarget;
    private readonly EditViewModel _viewModel;
    private readonly EditStageCanvas _stageCanvas;
    private readonly EditInspectorPanel _inspectorPanel;
    private readonly Control _stageTarget;
    private readonly Border _coverSlotTarget;
    private readonly Border _videoSlotTarget;

    private object? _cachedTransfer;
    private string[] _cachedPaths = [];
    private bool _detached;

    public EditorDropCoordinator(
        Control rootTarget,
        EditViewModel viewModel,
        EditStageCanvas stageCanvas,
        EditInspectorPanel inspectorPanel)
    {
        _rootTarget = rootTarget ?? throw new ArgumentNullException(nameof(rootTarget));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _stageCanvas = stageCanvas ?? throw new ArgumentNullException(nameof(stageCanvas));
        _inspectorPanel = inspectorPanel ?? throw new ArgumentNullException(nameof(inspectorPanel));

        _stageTarget = _stageCanvas.StageDropTarget;
        _coverSlotTarget = _inspectorPanel.CoverSlotDropTarget;
        _videoSlotTarget = _inspectorPanel.VideoSlotDropTarget;

        DragDrop.SetAllowDrop(_rootTarget, true);
        DragDrop.SetAllowDrop(_stageTarget, true);
        DragDrop.SetAllowDrop(_coverSlotTarget, true);
        DragDrop.SetAllowDrop(_videoSlotTarget, true);

        _rootTarget.AddHandler(DragDrop.DragEnterEvent, OnRootDrag);
        _rootTarget.AddHandler(DragDrop.DragOverEvent, OnRootDrag);
        _rootTarget.AddHandler(DragDrop.DragLeaveEvent, OnRootDragLeave);
        _rootTarget.AddHandler(DragDrop.DropEvent, OnRootDrop);

        _stageTarget.AddHandler(DragDrop.DragEnterEvent, OnStageDrag);
        _stageTarget.AddHandler(DragDrop.DragOverEvent, OnStageDrag);
        _stageTarget.AddHandler(DragDrop.DragLeaveEvent, OnStageDragLeave);
        _stageTarget.AddHandler(DragDrop.DropEvent, OnStageDrop);

        _coverSlotTarget.AddHandler(DragDrop.DragEnterEvent, OnCoverSlotDrag);
        _coverSlotTarget.AddHandler(DragDrop.DragOverEvent, OnCoverSlotDrag);
        _coverSlotTarget.AddHandler(DragDrop.DragLeaveEvent, OnCoverSlotDragLeave);
        _coverSlotTarget.AddHandler(DragDrop.DropEvent, OnCoverSlotDrop);

        _videoSlotTarget.AddHandler(DragDrop.DragEnterEvent, OnVideoSlotDrag);
        _videoSlotTarget.AddHandler(DragDrop.DragOverEvent, OnVideoSlotDrag);
        _videoSlotTarget.AddHandler(DragDrop.DragLeaveEvent, OnVideoSlotDragLeave);
        _videoSlotTarget.AddHandler(DragDrop.DropEvent, OnVideoSlotDrop);

        _stageCanvas.StageDropCommitted += OnStageDropCommitted;
    }

    public void ClearAllVisuals()
    {
        _cachedTransfer = null;
        _cachedPaths = [];
        _stageCanvas.ClearStageDropOverlay();
        _inspectorPanel.SetCoverSlotDropHighlight(false);
        _inspectorPanel.SetVideoSlotDropHighlight(false);
    }

    public void Detach()
    {
        if (_detached)
            return;
        _detached = true;

        ClearAllVisuals();

        _rootTarget.RemoveHandler(DragDrop.DragEnterEvent, OnRootDrag);
        _rootTarget.RemoveHandler(DragDrop.DragOverEvent, OnRootDrag);
        _rootTarget.RemoveHandler(DragDrop.DragLeaveEvent, OnRootDragLeave);
        _rootTarget.RemoveHandler(DragDrop.DropEvent, OnRootDrop);

        _stageTarget.RemoveHandler(DragDrop.DragEnterEvent, OnStageDrag);
        _stageTarget.RemoveHandler(DragDrop.DragOverEvent, OnStageDrag);
        _stageTarget.RemoveHandler(DragDrop.DragLeaveEvent, OnStageDragLeave);
        _stageTarget.RemoveHandler(DragDrop.DropEvent, OnStageDrop);

        _coverSlotTarget.RemoveHandler(DragDrop.DragEnterEvent, OnCoverSlotDrag);
        _coverSlotTarget.RemoveHandler(DragDrop.DragOverEvent, OnCoverSlotDrag);
        _coverSlotTarget.RemoveHandler(DragDrop.DragLeaveEvent, OnCoverSlotDragLeave);
        _coverSlotTarget.RemoveHandler(DragDrop.DropEvent, OnCoverSlotDrop);

        _videoSlotTarget.RemoveHandler(DragDrop.DragEnterEvent, OnVideoSlotDrag);
        _videoSlotTarget.RemoveHandler(DragDrop.DragOverEvent, OnVideoSlotDrag);
        _videoSlotTarget.RemoveHandler(DragDrop.DragLeaveEvent, OnVideoSlotDragLeave);
        _videoSlotTarget.RemoveHandler(DragDrop.DropEvent, OnVideoSlotDrop);

        _stageCanvas.StageDropCommitted -= OnStageDropCommitted;
    }

    // ══════════════════════════════════════════════════════════════
    //  Stage 目标卡片拖放
    // ══════════════════════════════════════════════════════════════

    private void OnStageDrag(object? sender, DragEventArgs e)
    {
        if (_detached)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        _inspectorPanel.SetCoverSlotDropHighlight(false);
        _inspectorPanel.SetVideoSlotDropHighlight(false);

        Point stagePos = e.GetPosition(_stageTarget);
        StageDropAction action = e.RoutedEvent == DragDrop.DragEnterEvent
            ? _stageCanvas.BeginStageDrag(paths, stagePos)
            : _stageCanvas.UpdateStageDrag(paths, stagePos);

        e.DragEffects = action == StageDropAction.None ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnStageDragLeave(object? sender, DragEventArgs e)
    {
        if (_detached)
            return;

        _stageCanvas.ClearStageDropOverlay();
    }

    private void OnStageDrop(object? sender, DragEventArgs e)
    {
        if (_detached)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        _inspectorPanel.SetCoverSlotDropHighlight(false);
        _inspectorPanel.SetVideoSlotDropHighlight(false);

        Point stagePos = e.GetPosition(_stageTarget);
        var (_, handled) = _stageCanvas.CompleteStageDrag(paths, stagePos);
        ResetTransferCache();

        e.DragEffects = handled ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnStageDropCommitted(StageDropAction action, IReadOnlyList<string> paths)
    {
        if (_detached || paths.Count == 0 || IsEditorBusy)
            return;

        switch (action)
        {
            case StageDropAction.Open:
                ObserveDropAsync(_viewModel.OpenFilesAsync(paths), nameof(EditViewModel.OpenFilesAsync));
                break;

            case StageDropAction.ReplaceCover:
                if (paths.Count == 1 && IsSupportedImageFile(paths[0]))
                    ObserveDropAsync(_viewModel.Cover.SetCoverPhotoFromSlotAsync(paths[0]), nameof(EditCoverViewModel.SetCoverPhotoFromSlotAsync));
                break;

            case StageDropAction.ReplaceMotion:
                if (paths.Count == 1 && IsSupportedVideoFile(paths[0]))
                    ObserveDropAsync(_viewModel.Cover.SetMotionVideoFromSlotAsync(paths[0]), nameof(EditCoverViewModel.SetMotionVideoFromSlotAsync));
                else
                    ObserveDropAsync(_viewModel.Timeline.ApplyImageMotionAsync(paths), nameof(EditTimelineViewModel.ApplyImageMotionAsync));
                break;

            case StageDropAction.InsertAtPlayhead:
                long playheadUs = _viewModel.Timeline.PlayheadEffectiveUs;
                if (paths.Count == 1 && IsSupportedVideoFile(paths[0]))
                {
                    ObserveDropAsync(_viewModel.Timeline.InsertVideoAtAsync(paths[0], playheadUs), nameof(EditTimelineViewModel.InsertVideoAtAsync));
                }
                else
                {
                    try
                    {
                        _viewModel.Timeline.InsertImagesAtTime(paths, playheadUs);
                    }
                    catch (Exception ex)
                    {
                        LogService.Warn($"Stage drop InsertImagesAtTime failed: {ex.Message}", source: LogSource.UI);
                    }
                }
                break;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  检查器封面 / 视频槽位拖放
    // ══════════════════════════════════════════════════════════════

    private void OnCoverSlotDrag(object? sender, DragEventArgs e)
    {
        if (_detached)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        _stageCanvas.ClearStageDropOverlay();
        _inspectorPanel.SetVideoSlotDropHighlight(false);

        bool canDrop = !IsEditorBusy && paths.Length == 1 && IsSupportedImageFile(paths[0]);
        _inspectorPanel.SetCoverSlotDropHighlight(canDrop);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnCoverSlotDragLeave(object? sender, DragEventArgs e)
    {
        if (!_detached)
            _inspectorPanel.SetCoverSlotDropHighlight(false);
    }

    private void OnCoverSlotDrop(object? sender, DragEventArgs e)
    {
        if (_detached)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        ClearAllVisuals();
        e.Handled = true;

        if (!IsEditorBusy && paths.Length == 1 && IsSupportedImageFile(paths[0]))
        {
            _stageCanvas.PauseIfPlaying();
            e.DragEffects = DragDropEffects.Copy;
            ObserveDropAsync(_viewModel.Cover.SetCoverPhotoFromSlotAsync(paths[0]), nameof(EditCoverViewModel.SetCoverPhotoFromSlotAsync));
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnVideoSlotDrag(object? sender, DragEventArgs e)
    {
        if (_detached)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        _stageCanvas.ClearStageDropOverlay();
        _inspectorPanel.SetCoverSlotDropHighlight(false);

        bool canDrop = !IsEditorBusy && IsValidMotionSlotPayload(paths);
        _inspectorPanel.SetVideoSlotDropHighlight(canDrop);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnVideoSlotDragLeave(object? sender, DragEventArgs e)
    {
        if (!_detached)
            _inspectorPanel.SetVideoSlotDropHighlight(false);
    }

    private void OnVideoSlotDrop(object? sender, DragEventArgs e)
    {
        if (_detached)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        ClearAllVisuals();
        e.Handled = true;

        if (!IsEditorBusy && IsValidMotionSlotPayload(paths))
        {
            _stageCanvas.PauseIfPlaying();
            e.DragEffects = DragDropEffects.Copy;
            if (paths.Length == 1 && IsSupportedVideoFile(paths[0]))
                ObserveDropAsync(_viewModel.Cover.SetMotionVideoFromSlotAsync(paths[0]), nameof(EditCoverViewModel.SetMotionVideoFromSlotAsync));
            else
                ObserveDropAsync(_viewModel.Timeline.ApplyImageMotionAsync(paths), nameof(EditTimelineViewModel.ApplyImageMotionAsync));
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  EditPage 根容器死区吸收（有文档时阻断冒泡，空态时允许直接打开）
    // ══════════════════════════════════════════════════════════════

    private void OnRootDrag(object? sender, DragEventArgs e)
    {
        if (_detached || e.Handled)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        _inspectorPanel.SetCoverSlotDropHighlight(false);
        _inspectorPanel.SetVideoSlotDropHighlight(false);
        e.Handled = true;

        // 已有文档时，非目标区（顶栏、检查器空白区、时间轴工具栏等）强制吸收为 None，绝不冒泡到 MainWindow
        if (_viewModel.HasDocument)
        {
            _stageCanvas.ClearStageDropOverlay();
            e.DragEffects = DragDropEffects.None;
            return;
        }

        // 空态下任意位置拖入均映射到舞台打开卡片
        StageDropAction action = e.RoutedEvent == DragDrop.DragEnterEvent
            ? _stageCanvas.BeginStageDrag(paths, default)
            : _stageCanvas.UpdateStageDrag(paths, default);

        e.DragEffects = action == StageDropAction.Open ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnRootDragLeave(object? sender, DragEventArgs e)
    {
        if (_detached || e.Handled)
            return;

        ClearAllVisuals();
    }

    private void OnRootDrop(object? sender, DragEventArgs e)
    {
        if (_detached || e.Handled)
            return;

        string[] paths = GetDroppedPaths(e);
        if (paths.Length == 0)
            return;

        ClearAllVisuals();
        e.Handled = true;

        if (_viewModel.HasDocument || IsEditorBusy || !paths.All(IsSupportedDropPath))
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        ObserveDropAsync(_viewModel.OpenFilesAsync(paths), nameof(EditViewModel.OpenFilesAsync));
    }

    // ══════════════════════════════════════════════════════════════
    //  辅助方法
    // ══════════════════════════════════════════════════════════════

    private bool IsEditorBusy => _viewModel.Output.IsExportInProgress || _viewModel.IsOpeningMedia;

    private string[] GetDroppedPaths(DragEventArgs e)
    {
        if (ReferenceEquals(_cachedTransfer, e.DataTransfer))
            return _cachedPaths;

        _cachedTransfer = e.DataTransfer;
        _cachedPaths = e.DataTransfer.TryGetFiles()?
            .Select(item => item.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToArray() ?? [];
        return _cachedPaths;
    }

    private void ResetTransferCache()
    {
        _cachedTransfer = null;
        _cachedPaths = [];
    }

    private static bool IsSupportedImageFile(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        !Directory.Exists(path) &&
        EditViewModel.IsSupportedImageExtension(Path.GetExtension(path));

    private static bool IsSupportedVideoFile(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        !Directory.Exists(path) &&
        EditViewModel.IsSupportedVideoExtension(Path.GetExtension(path));

    private static bool IsValidMotionSlotPayload(string[] paths) =>
        (paths.Length == 1 && IsSupportedVideoFile(paths[0])) ||
        (paths.Length > 1 && paths.All(IsSupportedImageFile));

    private static bool IsSupportedDropPath(string path) =>
        !string.IsNullOrWhiteSpace(path) &&
        (Directory.Exists(path) || EditOpenPipeline.IsSupportedMedia(Path.GetExtension(path)));

    private static async void ObserveDropAsync(Task task, string operationName)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogService.Warn($"Editor drop {operationName} failed: {ex.Message}", source: LogSource.UI);
        }
    }
}
