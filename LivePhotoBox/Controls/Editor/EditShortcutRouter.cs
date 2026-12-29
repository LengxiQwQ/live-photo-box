using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.ViewModels.Editor;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 编辑页唯一快捷键路由真相源：统一处理全局与文档级快捷键、输入控件与活跃滑块让位、
/// Bare Alt 拦截以及按住 <c>C</c> 对比原图（含失焦/切页自动释放防粘滞）。
/// </summary>
public sealed class EditShortcutRouter : IDisposable
{
    private readonly Control _host;
    private readonly EditViewModel _viewModel;
    private readonly EditTopBar _topBar;
    private readonly EditStageCanvas _stageCanvas;
    private readonly EditTimelineControl _timelineControl;

    private Slider? _activeDraggedSlider;
    private bool _isHoldingCompareKey;
    private bool _disposed;

    public EditShortcutRouter(
        Control host,
        EditViewModel viewModel,
        EditTopBar topBar,
        EditStageCanvas stageCanvas,
        EditTimelineControl timelineControl)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _topBar = topBar ?? throw new ArgumentNullException(nameof(topBar));
        _stageCanvas = stageCanvas ?? throw new ArgumentNullException(nameof(stageCanvas));
        _timelineControl = timelineControl ?? throw new ArgumentNullException(nameof(timelineControl));

        _host.AddHandler(InputElement.PointerPressedEvent, OnHostPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerReleasedEvent, OnHostPointerEnded, RoutingStrategies.Tunnel, handledEventsToo: true);
        _host.AddHandler(InputElement.PointerCaptureLostEvent, OnHostPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    public void HandleKeyDown(KeyEventArgs e)
    {
        if (_disposed || e.Handled)
            return;

        // 1. Bare Alt 防护：阻止 Win32/Avalonia 进入 AccessKey 系统菜单态而吞掉滚轮或拖拽
        if (e.Key is Key.LeftAlt or Key.RightAlt)
        {
            e.Handled = true;
            return;
        }

        // 2. 文本/选择输入控件让位
        IInputElement? focused = TopLevel.GetTopLevel(_host)?.FocusManager?.GetFocusedElement();
        if (IsTextOrPopupInputFocused(focused))
            return;

        // 3. 滑块焦点防护：仅在滑块正被鼠标拖拽或指针捕获时向其让出 ←/→/Home/End，否则无缝逐帧步进
        if (e.KeyModifiers == KeyModifiers.None &&
            e.Key is Key.Left or Key.Right or Key.Home or Key.End &&
            TryGetFocusedSlider(focused) is { } slider &&
            IsSliderActivelyDragging(slider))
        {
            return;
        }

        // 4. 全局（无文档也可用）快捷键
        if (e.KeyModifiers == KeyModifiers.Control)
        {
            if (e.Key == Key.O)
            {
                ObserveAsync(_viewModel.PickAndOpenFilesAsync(), nameof(EditViewModel.PickAndOpenFilesAsync));
                e.Handled = true;
                return;
            }

            if (e.Key == Key.I)
            {
                _viewModel.ToggleInspectorCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        if (!_viewModel.HasDocument)
            return;

        // 5. 文档级组合键路由
        switch (e.KeyModifiers)
        {
            case KeyModifiers.Control:
                HandleControlShortcut(e);
                return;

            case KeyModifiers.Control | KeyModifiers.Shift:
                HandleControlShiftShortcut(e);
                return;

            case KeyModifiers.Shift:
                HandleShiftShortcut(e);
                return;

            case KeyModifiers.Alt:
                HandleAltShortcut(e);
                return;

            case KeyModifiers.None:
                HandleUnmodifiedShortcut(e);
                return;
        }
    }

    public void HandleKeyUp(KeyEventArgs e)
    {
        if (_disposed)
            return;

        if (e.Key == Key.C && _isHoldingCompareKey)
        {
            _isHoldingCompareKey = false;
            _stageCanvas.EndCompareOriginal();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.LeftAlt or Key.RightAlt)
            e.Handled = true;
    }

    /// <summary>
    /// 在窗口失活、切离编辑页、切换文档或控件卸载时释放所有按住态快捷键，确保按住 <c>C</c> 永不粘滞。
    /// </summary>
    public void ReleaseHeldShortcuts()
    {
        _activeDraggedSlider = null;

        if (_isHoldingCompareKey || _viewModel.Cover.IsComparingOriginalCover)
        {
            _isHoldingCompareKey = false;
            _stageCanvas.EndCompareOriginal();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        ReleaseHeldShortcuts();
        _host.RemoveHandler(InputElement.PointerPressedEvent, OnHostPointerPressed);
        _host.RemoveHandler(InputElement.PointerReleasedEvent, OnHostPointerEnded);
        _host.RemoveHandler(InputElement.PointerCaptureLostEvent, OnHostPointerCaptureLost);
    }

    private void HandleControlShortcut(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Z:
                if (_viewModel.DraftStore.CanUndo)
                {
                    _viewModel.Undo();
                    e.Handled = true;
                }
                break;

            case Key.Y:
                if (_viewModel.DraftStore.CanRedo)
                {
                    _viewModel.Redo();
                    e.Handled = true;
                }
                break;

            case Key.S:
                if (_viewModel.Output.CanSaveCopy)
                {
                    ObserveAsync(_viewModel.Output.SaveAsync(), nameof(EditOutputAndExportViewModel.SaveAsync));
                    e.Handled = true;
                }
                break;

            case Key.L:
                if (_viewModel.Timeline.CanToggleAudioLink)
                {
                    _viewModel.Timeline.ToggleAudioLinkCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.E:
                if (_viewModel.Output.CanExportCurrentFrame)
                {
                    ObserveAsync(
                        _viewModel.Output.ExportCurrentFrameCommand.ExecuteAsync(null),
                        nameof(EditOutputAndExportViewModel.ExportCurrentFrameCommand));
                    e.Handled = true;
                }
                break;

            case Key.B:
                if (_viewModel.Timeline.CanSplitAtPlayhead)
                {
                    _viewModel.Timeline.SplitAtPlayheadCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.A:
                if (_viewModel.Timeline.IsFrameGridMode)
                {
                    _viewModel.Timeline.SelectAllFrameSlices();
                    e.Handled = true;
                }
                break;

            case Key.OemPlus:
            case Key.Add:
                if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                {
                    _timelineControl.AdjustZoom(1.0);
                    e.Handled = true;
                }
                break;

            case Key.OemMinus:
            case Key.Subtract:
                if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                {
                    _timelineControl.AdjustZoom(-1.0);
                    e.Handled = true;
                }
                break;

            case Key.D0:
            case Key.NumPad0:
                if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                {
                    _timelineControl.FitTimelineToViewport();
                    e.Handled = true;
                }
                break;
        }
    }

    private void HandleControlShiftShortcut(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.S:
                if (_viewModel.Output.CanSaveCopy)
                {
                    ObserveAsync(_viewModel.Output.SaveAsAsync(), nameof(EditOutputAndExportViewModel.SaveAsAsync));
                    e.Handled = true;
                }
                break;

            case Key.Z:
                if (_viewModel.DraftStore.CanRedo)
                {
                    _viewModel.Redo();
                    e.Handled = true;
                }
                break;

            case Key.E:
                if (_viewModel.Output.CanExportMultiFrame)
                {
                    ObserveAsync(
                        _viewModel.Output.ExportAllFramesCommand.ExecuteAsync(null),
                        nameof(EditOutputAndExportViewModel.ExportAllFramesCommand));
                    e.Handled = true;
                }
                break;

            case Key.OemPlus:
            case Key.Add:
                if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                {
                    _timelineControl.AdjustZoom(1.0);
                    e.Handled = true;
                }
                break;
        }
    }

    private void HandleShiftShortcut(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.M:
                if (_viewModel.Timeline.CanToggleMuteSelectedAudioClip)
                {
                    _viewModel.Timeline.ToggleMuteSelectedAudioClipCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.Left:
                if (_viewModel.Timeline.IsFrameGridMode)
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Timeline.StepOrExtendFrameGridSlice(-1, extendRange: true);
                    e.Handled = true;
                }
                break;

            case Key.Right:
                if (_viewModel.Timeline.IsFrameGridMode)
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Timeline.StepOrExtendFrameGridSlice(1, extendRange: true);
                    e.Handled = true;
                }
                break;

            case Key.O:
                if (_viewModel.Timeline.HasOriginalPhotoFrame &&
                    _viewModel.Timeline.GoToOriginalPhotoCommand.CanExecute(null))
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Timeline.GoToOriginalPhotoCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.OemPlus:
            case Key.Add:
                if (_timelineControl.IsPointerOver)
                {
                    if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                    {
                        _timelineControl.AdjustZoom(1.0);
                        e.Handled = true;
                    }
                }
                else
                {
                    _stageCanvas.ZoomIn();
                    e.Handled = true;
                }
                break;
        }
    }

    private void HandleAltShortcut(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.E:
                if (_viewModel.Output.IsExportMenuEnabled && !_viewModel.IsCanvasMaximized)
                {
                    _topBar.OpenExportMenu();
                    e.Handled = true;
                }
                break;

            case Key.Left:
                if (_viewModel.Timeline.HasTimelineFrames)
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Timeline.StepEffectiveFrame(-1);
                    e.Handled = true;
                }
                break;

            case Key.Right:
                if (_viewModel.Timeline.HasTimelineFrames)
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Timeline.StepEffectiveFrame(1);
                    e.Handled = true;
                }
                break;
        }
    }

    private void HandleUnmodifiedShortcut(KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
                if (_viewModel.CanPlayLivePhoto)
                {
                    _stageCanvas.TogglePlayPause();
                    e.Handled = true;
                }
                break;

            case Key.Left:
                if (_viewModel.Timeline.HasTimelineFrames)
                {
                    _stageCanvas.PauseIfPlaying();
                    if (_viewModel.Timeline.IsFrameGridMode)
                        _viewModel.Timeline.StepOrExtendFrameGridSlice(-1, extendRange: false);
                    else
                        _viewModel.Timeline.StepEffectiveFrame(-1);
                    e.Handled = true;
                }
                break;

            case Key.Right:
                if (_viewModel.Timeline.HasTimelineFrames)
                {
                    _stageCanvas.PauseIfPlaying();
                    if (_viewModel.Timeline.IsFrameGridMode)
                        _viewModel.Timeline.StepOrExtendFrameGridSlice(1, extendRange: false);
                    else
                        _viewModel.Timeline.StepEffectiveFrame(1);
                    e.Handled = true;
                }
                break;

            case Key.Home:
                if (_viewModel.Timeline.HasTimelineFrames)
                {
                    _stageCanvas.PauseIfPlaying();
                    if (_viewModel.Timeline.IsFrameGridMode)
                    {
                        _viewModel.Timeline.SelectFrameSlice(0);
                        if (_viewModel.Timeline.TimelineFrames.Count > 0)
                            _timelineControl.ScrollFrameIntoView(_viewModel.Timeline.TimelineFrames[0]);
                    }
                    else
                    {
                        _viewModel.Timeline.MarkPlayheadMovedByUser();
                        _viewModel.Timeline.SeekEffectiveTimelineUs(0L, emitPreview: true);
                    }
                    e.Handled = true;
                }
                break;

            case Key.End:
                if (_viewModel.Timeline.HasTimelineFrames)
                {
                    _stageCanvas.PauseIfPlaying();
                    if (_viewModel.Timeline.IsFrameGridMode)
                    {
                        int lastIdx = Math.Max(0, _viewModel.Timeline.TimelineFrames.Count - 1);
                        _viewModel.Timeline.SelectFrameSlice(int.MaxValue);
                        if (lastIdx < _viewModel.Timeline.TimelineFrames.Count)
                            _timelineControl.ScrollFrameIntoView(_viewModel.Timeline.TimelineFrames[lastIdx]);
                    }
                    else
                    {
                        _viewModel.Timeline.MarkPlayheadMovedByUser();
                        _viewModel.Timeline.SeekEffectiveTimelineUs(_viewModel.Timeline.EffectiveTimelineDurationUs, emitPreview: true);
                    }
                    e.Handled = true;
                }
                break;

            case Key.S:
                if (_viewModel.Timeline.CanSplitAtPlayhead)
                {
                    _viewModel.Timeline.SplitAtPlayheadCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.OemOpenBrackets:
            case Key.I:
                if (_viewModel.Timeline.CanTrimClipStartToPlayhead)
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Timeline.TrimClipStartToPlayheadCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.OemCloseBrackets:
            case Key.O:
                if (_viewModel.Timeline.CanTrimClipEndToPlayhead)
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Timeline.TrimClipEndToPlayheadCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.K:
                if (_viewModel.Cover.CanMarkSelectedFrameAsCover)
                {
                    _stageCanvas.PauseIfPlaying();
                    _viewModel.Cover.ExtractCurrentFrameAsCoverCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.C:
                if (_isHoldingCompareKey)
                {
                    e.Handled = true;
                }
                else if (_viewModel.Cover.CanCompareOriginalCover)
                {
                    _isHoldingCompareKey = true;
                    _stageCanvas.BeginCompareOriginal();
                    e.Handled = true;
                }
                break;

            case Key.M:
                if (_viewModel.CanPlayLivePhoto && _viewModel.Timeline.HasEditableTimelineAudio)
                {
                    _viewModel.IsMuted = !_viewModel.IsMuted;
                    e.Handled = true;
                }
                break;

            case Key.F11:
                _viewModel.ToggleCanvasMaximizeCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Delete:
            case Key.Back:
                if (_viewModel.Timeline.IsFrameGridMode)
                {
                    if (_viewModel.Timeline.CanDeleteSelectedFrameSlices)
                    {
                        _viewModel.Timeline.DeleteSelectedFrameSlicesCommand.Execute(null);
                        e.Handled = true;
                    }
                }
                else if (_viewModel.Timeline.CanDeleteSelectedClip)
                {
                    _viewModel.Timeline.DeleteSelectedClipCommand.Execute(null);
                    e.Handled = true;
                }
                break;

            case Key.OemBackslash:
            case Key.OemPipe:
                if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                {
                    _timelineControl.FitTimelineToViewport();
                    e.Handled = true;
                }
                break;

            case Key.D0:
            case Key.NumPad0:
                if (_timelineControl.IsPointerOver)
                {
                    if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                    {
                        _timelineControl.FitTimelineToViewport();
                        e.Handled = true;
                    }
                }
                else
                {
                    _stageCanvas.ResetZoom();
                    e.Handled = true;
                }
                break;

            case Key.OemPlus:
            case Key.Add:
                if (_timelineControl.IsPointerOver)
                {
                    if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                    {
                        _timelineControl.AdjustZoom(1.0);
                        e.Handled = true;
                    }
                }
                else
                {
                    _stageCanvas.ZoomIn();
                    e.Handled = true;
                }
                break;

            case Key.OemMinus:
            case Key.Subtract:
                if (_timelineControl.IsPointerOver)
                {
                    if (!_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasTimelineFrames)
                    {
                        _timelineControl.AdjustZoom(-1.0);
                        e.Handled = true;
                    }
                }
                else
                {
                    _stageCanvas.ZoomOut();
                    e.Handled = true;
                }
                break;

            case Key.Escape:
                HandleEscapeShortcut(e);
                break;
        }
    }

    private void HandleEscapeShortcut(KeyEventArgs e)
    {
        if (_viewModel.Timeline.IsTimelinePlaying)
        {
            _stageCanvas.PauseIfPlaying();
            e.Handled = true;
        }
        else if (_viewModel.Timeline.IsFrameGridMode && _viewModel.Timeline.HasMultiFrameSliceSelection)
        {
            _viewModel.Timeline.ClearFrameSliceSelection();
            e.Handled = true;
        }
        else if (_viewModel.Timeline.HasAnySelectedClip)
        {
            _viewModel.Timeline.ClearClipSelection();
            e.Handled = true;
        }
        else if (_viewModel.IsCanvasMaximized)
        {
            _viewModel.ToggleCanvasMaximizeCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual visual)
            _activeDraggedSlider = visual as Slider ?? visual.FindAncestorOfType<Slider>();
        else
            _activeDraggedSlider = null;
    }

    private void OnHostPointerEnded(object? sender, PointerReleasedEventArgs e) =>
        _activeDraggedSlider = null;

    private void OnHostPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) =>
        _activeDraggedSlider = null;

    private static bool IsTextOrPopupInputFocused(IInputElement? focused) =>
        focused is TextBox or NumericUpDown or CalendarDatePicker ||
        focused is ComboBox { IsDropDownOpen: true };

    private static Slider? TryGetFocusedSlider(IInputElement? focused) =>
        focused as Slider ?? (focused is Visual visual ? visual.FindAncestorOfType<Slider>() : null);

    private bool IsSliderActivelyDragging(Slider slider)
    {
        if (ReferenceEquals(_activeDraggedSlider, slider))
            return true;

        if (slider.Classes.Contains(":pressed"))
            return true;

        if (slider.FindDescendantOfType<Track>() is { Thumb: { } thumb } &&
            thumb.Classes.Contains(":pressed"))
        {
            return true;
        }

        return false;
    }

    private static async void ObserveAsync(Task task, string operationName)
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
            LogService.Warn($"Edit shortcut {operationName} failed: {ex.Message}", source: LogSource.UI);
        }
    }
}
