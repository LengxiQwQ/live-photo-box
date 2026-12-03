/*
 * SplitPage.xaml.cs
 *
 * 实况照片拆分页面的页面级协调器。
 * 负责组合 SplitTopBar / SplitConfigPanel / SplitTaskQueuePanel，
 * 并统一管理任务自动滚动、窗口级快捷键、左右分栏分隔条、全屏 Lightbox 预览、
 * 错误详情 TeachingTip 以及分步引导教程。
 *
 * 对应 ViewModel：SplitViewModel
 */

using LivePhotoBox.Controls.Split;
using LivePhotoBox.Helpers;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Views
{
    public sealed partial class SplitPage : Page
    {
        // 任务列表自动滚动器，在处理/扫描过程中保持当前任务可见
        private readonly TaskListAutoScroller _scroller;

        // 是否已绑定 ViewModel 事件，防止重复绑定
        private bool _eventsHooked;
        private bool _backendSettingsHooked;

        // 页面激活期间接管窗口级快捷键，避免外层 NavigationView 抢占队列方向键。
        private UIElement? _splitShortcutHost;
        private readonly List<KeyboardAccelerator> _splitKeyboardAccelerators = [];

        // 停止不可恢复，必须在一秒内连续按两次 Esc。
        private long _lastStopEscapeTick;

        // 关联的 SplitViewModel
        public SplitViewModel ViewModel => AppViewModel.Instance.Split;

        // 构造函数：初始化组件、创建自动滚动器、注册加载/卸载事件
        public SplitPage()
        {
            InitializeComponent();

            _scroller = new TaskListAutoScroller(
                "Split",
                isActive: () => ViewModel.IsProcessing || ViewModel.IsScanning,
                getTaskCount: () => ViewModel.DisplayTasks.Count,
                getTaskAt: idx => ViewModel.DisplayTasks[idx]);

            Loaded += SplitPage_Loaded;
            Unloaded += SplitPage_Unloaded;
        }

        private void SplitPage_Loaded(object sender, RoutedEventArgs e)
        {
            AttachSplitShortcuts();
            _scroller.Attach(TaskQueuePanel.TaskListView);

            if (!_backendSettingsHooked)
            {
                ProcessingBackendSettingsService.Changed += OnProcessingBackendSettingsChanged;
                _backendSettingsHooked = true;
            }

            if (_eventsHooked) return;

            ViewModel.TaskStartedForScroll += OnTaskStarted;
            ViewModel.ProcessingCompletedForScroll += OnAllCompleted;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.ScanPresentationRequested += PrepareScanPresentationAsync;
            ViewModel.ScanSessionStarting += OnScanSessionStarting;
            ViewModel.ScanResultsFinalizing += OnScanResultsFinalizing;
            _eventsHooked = true;

            // 恢复上次的自定义命名片段
            ViewModel.LoadSegmentsFromTemplate();

            // 恢复上次拖拽的左侧面板宽度
            RestoreLeftPanelWidth();

            // 监听窗口最大化 ⇄ 还原切换，按模式恢复各自保存的比例
            var appWindow = App.MainWindow?.AppWindow;
            if (appWindow != null)
                appWindow.Changed += AppWindow_Changed;
        }

        // 页面卸载时分离自动滚动器，解绑 ViewModel 事件
        private void SplitPage_Unloaded(object sender, RoutedEventArgs e)
        {
            ErrorDetailTip.Dismiss();
            DetachSplitShortcuts();

            _scroller.NotifyPageUnloading();
            _scroller.Detach();

            var appWindow = App.MainWindow?.AppWindow;
            if (appWindow != null)
                appWindow.Changed -= AppWindow_Changed;

            if (_backendSettingsHooked)
            {
                ProcessingBackendSettingsService.Changed -= OnProcessingBackendSettingsChanged;
                _backendSettingsHooked = false;
            }

            if (!_eventsHooked) return;

            ViewModel.TaskStartedForScroll -= OnTaskStarted;
            ViewModel.ProcessingCompletedForScroll -= OnAllCompleted;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.ScanPresentationRequested -= PrepareScanPresentationAsync;
            ViewModel.ScanSessionStarting -= OnScanSessionStarting;
            ViewModel.ScanResultsFinalizing -= OnScanResultsFinalizing;
            _eventsHooked = false;
        }

        private void OnProcessingBackendSettingsChanged(object? sender, EventArgs e)
        {
            if (!IsLoaded) return;
        }

        // 任务开始处理时通知自动滚动器定位
        private void OnTaskStarted(object? sender, SplitTask task) =>
            _scroller.NotifyTaskStarted(ViewModel.DisplayTasks.IndexOf(task));

        // 所有任务处理完成时通知自动滚动器
        private void OnAllCompleted(object? sender, EventArgs e) =>
            _scroller.NotifyAllCompleted(wasCancelled: ViewModel.WasStoppedByUser);

        // 响应 ViewModel 属性变更，通知自动滚动器状态变化
        private void OnScanResultsFinalizing(object? sender, EventArgs args) => _scroller.NotifyScanFinished();

        private void OnScanSessionStarting(object? sender, EventArgs e)
        {
            TaskQueuePanel.InvalidateColumnMeasurements();
            _scroller.NotifyScanStarting();
        }

        private async Task PrepareScanPresentationAsync(CancellationToken token)
        {
            try { await TaskQueuePanel.RefreshColumnMinimumsAsync(allowShrink: true, token); }
            catch (OperationCanceledException) when (!IsLoaded && !token.IsCancellationRequested) { return; }
            await ScanResultsPresenter.WaitForLayoutAsync(
                this, token, TaskQueuePanel.TaskListView, TaskQueuePanel.DiagnosticListView);
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ViewModel.ScanDiagnosticsCount))
                TaskQueuePanel.ScheduleColumnMinimumRefresh(allowShrink: true);
            if (e.PropertyName == nameof(ViewModel.IsScanning))
            {
                if (!ViewModel.IsScanning)
                {
                    _scroller.NotifyScanFinished();
                }
            }
            else if (e.PropertyName == nameof(ViewModel.IsProcessing) && ViewModel.IsProcessing)
            {
                _scroller.NotifyProcessingStarting();
            }
            else if (e.PropertyName == nameof(ViewModel.IsPaused) && !ViewModel.IsPaused)
            {
                _scroller.NotifyProcessingResumed();
            }
        }

        // ── 子面板事件协调（预览 / 错误详情 / 列宽约束） ──────────────────────────────────

        private void TaskQueuePanel_TaskPreviewRequested(object? sender, SplitTask task) => PreviewTask(task);

        private void PreviewTask(SplitTask task)
        {
            string? path = task.SourcePath;
            if (string.IsNullOrWhiteSpace(path)) return;
            var tasks = ViewModel.Tasks.ToList();
            int idx = tasks.FindIndex(item => item.SourcePath == path);
            if (idx < 0) return;
            _ = ((MainWindow)App.MainWindow!).Lightbox.ShowInspectedAsync(
                () => LightboxItemSource.FromSplitTasksAsync(tasks), idx);
        }

        private void TaskQueuePanel_StatusDetailRequested(object? sender, SplitStatusDetailRequestedEventArgs e)
        {
            ErrorDetailTip.Title = ResourceService.GetString("ProductOutcome_ResultTitle");
            ErrorDetailText.Text = e.Summary;
            ErrorDetailTip.ToggleAt(e.Target, e.IsDiagnostic);
        }

        private void TaskQueuePanel_DismissStatusDetailRequested(object? sender, EventArgs e)
        {
            ErrorDetailTip.Dismiss();
        }

        private void TaskQueuePanel_MinimumSurfaceWidthChanged(object? sender, double requiredSurfaceWidth)
        {
            if (ContentGrid.ColumnDefinitions.Count <= 2) return;

            ContentGrid.ColumnDefinitions[2].MinWidth = Math.Ceiling(Math.Max(
                _DesiredRightWidth,
                requiredSurfaceWidth));

            if (!_isSplitterDragging && ConfigPanel.ActualWidth > MaxLeftWidthFor(ContentGrid))
                ContentGrid.ColumnDefinitions[0].Width = new GridLength(MaxLeftWidthFor(ContentGrid));
        }

        // ── 窗口级快捷键 ──────────────────────────────────

        private void AttachSplitShortcuts()
        {
            if (_splitShortcutHost != null || App.MainWindow?.Content is not UIElement host)
                return;

            host.PreviewKeyDown += SplitShortcutHost_PreviewKeyDown;
            _splitShortcutHost = host;
            RegisterSplitKeyboardAccelerators();
        }

        private void RegisterSplitKeyboardAccelerators()
        {
            RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift, () =>
                {
                    if (!ViewModel.CanEditInputConfiguration) return false;
                    ConfigPanel.TriggerBrowseInput();
                    return true;
                });

            RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    if (!ViewModel.CanEditInputConfiguration) return false;
                    TopBar.TriggerAddFiles();
                    return true;
                });

            RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Menu, () =>
                {
                    if (!ViewModel.CanEditOutputConfiguration) return false;
                    ConfigPanel.TriggerBrowseOutput();
                    return true;
                });

            RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey.I,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift,
                () => TryExecuteSplitCommand(ViewModel.OpenSplitInputFolderCommand));

            RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey.E,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift,
                () => TryExecuteSplitCommand(ViewModel.OpenSplitOutputFolderCommand));

            RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey.Enter,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    if (ViewModel.IsScanning || ViewModel.IsProcessing) return false;
                    return TryExecuteSplitCommand(ViewModel.ToggleProcessCommand);
                });

            RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey.F,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    TaskQueuePanel.FocusSearchBox();
                    return true;
                });
        }

        private void RegisterSplitKeyboardAccelerator(Windows.System.VirtualKey key,
            Windows.System.VirtualKeyModifiers modifiers, Func<bool> execute)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) => args.Handled = execute();
            _splitShortcutHost!.KeyboardAccelerators.Add(accelerator);
            _splitKeyboardAccelerators.Add(accelerator);
        }

        private static bool TryExecuteSplitCommand(System.Windows.Input.ICommand command)
        {
            if (!command.CanExecute(null)) return false;
            command.Execute(null);
            return true;
        }

        private void DetachSplitShortcuts()
        {
            if (_splitShortcutHost == null)
                return;

            _splitShortcutHost.PreviewKeyDown -= SplitShortcutHost_PreviewKeyDown;
            foreach (var accelerator in _splitKeyboardAccelerators)
                _splitShortcutHost.KeyboardAccelerators.Remove(accelerator);
            _splitKeyboardAccelerators.Clear();
            _splitShortcutHost = null;
        }

        private void SplitShortcutHost_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (App.MainWindow is MainWindow { Lightbox.IsOpen: true })
                return;

            bool controlDown = IsSplitModifierDown(Windows.System.VirtualKey.Control);
            bool shiftDown = IsSplitModifierDown(Windows.System.VirtualKey.Shift);
            bool altDown = IsSplitModifierDown(Windows.System.VirtualKey.Menu);

            bool isGlobalShortcut = e.Key is Windows.System.VirtualKey.F1
                    or Windows.System.VirtualKey.F5
                    or Windows.System.VirtualKey.Escape
                || (controlDown && e.Key is Windows.System.VirtualKey.O
                    or Windows.System.VirtualKey.I
                    or Windows.System.VirtualKey.E
                    or Windows.System.VirtualKey.F
                    or Windows.System.VirtualKey.Enter)
                || (altDown && e.Key == Windows.System.VirtualKey.O);

            DependencyObject? focused = _splitShortcutHost?.XamlRoot != null
                ? FocusManager.GetFocusedElement(_splitShortcutHost.XamlRoot) as DependencyObject
                : null;
            if (ShouldPreserveSplitShortcut(focused) && !isGlobalShortcut)
                return;

            bool noModifiers = !controlDown && !shiftDown && !altDown;
            bool onlyControl = controlDown && !shiftDown && !altDown;
            bool controlShift = controlDown && shiftDown && !altDown;
            bool focusQueue = false;

            if (onlyControl && e.Key == Windows.System.VirtualKey.O && ViewModel.CanEditInputConfiguration)
            {
                TopBar.TriggerAddFiles();
                e.Handled = true;
            }
            else if (controlShift && e.Key == Windows.System.VirtualKey.O && ViewModel.CanEditInputConfiguration)
            {
                ConfigPanel.TriggerBrowseInput();
                e.Handled = true;
            }
            else if (altDown && !controlDown && !shiftDown
                && e.Key == Windows.System.VirtualKey.O && ViewModel.CanEditOutputConfiguration)
            {
                ConfigPanel.TriggerBrowseOutput();
                e.Handled = true;
            }
            else if (controlShift && e.Key == Windows.System.VirtualKey.I
                && ViewModel.OpenSplitInputFolderCommand.CanExecute(null))
            {
                ViewModel.OpenSplitInputFolderCommand.Execute(null);
                e.Handled = true;
            }
            else if (controlShift && e.Key == Windows.System.VirtualKey.E
                && ViewModel.OpenSplitOutputFolderCommand.CanExecute(null))
            {
                ViewModel.OpenSplitOutputFolderCommand.Execute(null);
                e.Handled = true;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.F5
                && !ViewModel.IsScanning && !ViewModel.IsProcessing
                && ViewModel.ScanDirectoryCommand.CanExecute(null))
            {
                ViewModel.ScanDirectoryCommand.Execute(null);
                e.Handled = true;
            }
            else if (onlyControl && e.Key == Windows.System.VirtualKey.Enter
                && !ViewModel.IsScanning && !ViewModel.IsProcessing
                && ViewModel.ToggleProcessCommand.CanExecute(null))
            {
                ViewModel.ToggleProcessCommand.Execute(null);
                e.Handled = true;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.Escape
                && (ViewModel.IsScanning || ViewModel.IsProcessing))
            {
                long now = Environment.TickCount64;
                bool confirmed = now - _lastStopEscapeTick <= 1000;
                _lastStopEscapeTick = confirmed ? 0 : now;

                if (confirmed && ViewModel.IsScanning && ViewModel.ScanDirectoryCommand.CanExecute(null))
                {
                    ViewModel.ScanDirectoryCommand.Execute(null);
                }
                else if (confirmed && ViewModel.IsProcessing && ViewModel.ToggleProcessCommand.CanExecute(null))
                {
                    ViewModel.ToggleProcessCommand.Execute(null);
                }
                e.Handled = true;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.C
                && !ViewModel.IsScanning && !ViewModel.IsProcessing && ViewModel.Tasks.Count > 0)
            {
                ViewModel.ToggleSecondaryActionCommand.Execute(null);
                e.Handled = true;
                focusQueue = true;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.P && ViewModel.IsProcessing)
            {
                ViewModel.ToggleSecondaryActionCommand.Execute(null);
                e.Handled = true;
            }
            else if (onlyControl && e.Key == Windows.System.VirtualKey.F)
            {
                TaskQueuePanel.FocusSearchBox();
                e.Handled = true;
                return;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.F1)
            {
                HelpBtn_Click(this, e);
                e.Handled = true;
            }
            else if (noModifiers && e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
            {
                e.Handled = TaskQueuePanel.TryNavigateTask(e.Key);
                focusQueue = e.Handled;
            }
            else if (noModifiers && e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space
                && TaskQueuePanel.SelectedTask is SplitTask previewTask)
            {
                PreviewTask(previewTask);
                e.Handled = true;
                focusQueue = true;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.Delete
                && !ViewModel.IsScanning && !ViewModel.IsProcessing
                && TaskQueuePanel.SelectedTask is SplitTask deleteTask)
            {
                ViewModel.RemoveTask(deleteTask);
                e.Handled = true;
                focusQueue = true;
            }

            if (focusQueue)
                TaskQueuePanel.FocusTaskList();
        }

        private static bool IsSplitModifierDown(Windows.System.VirtualKey key)
        {
            if (IsSplitKeyDown(key)) return true;
            return key switch
            {
                Windows.System.VirtualKey.Control =>
                    IsSplitKeyDown(Windows.System.VirtualKey.LeftControl)
                    || IsSplitKeyDown(Windows.System.VirtualKey.RightControl),
                Windows.System.VirtualKey.Shift =>
                    IsSplitKeyDown(Windows.System.VirtualKey.LeftShift)
                    || IsSplitKeyDown(Windows.System.VirtualKey.RightShift),
                Windows.System.VirtualKey.Menu =>
                    IsSplitKeyDown(Windows.System.VirtualKey.LeftMenu)
                    || IsSplitKeyDown(Windows.System.VirtualKey.RightMenu),
                _ => false
            };
        }

        private static bool IsSplitKeyDown(Windows.System.VirtualKey key) =>
            (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        private static bool ShouldPreserveSplitShortcut(DependencyObject? source)
        {
            for (DependencyObject? current = source; current != null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is TextBox
                    or RichEditBox
                    or PasswordBox
                    or NumberBox
                    or ComboBox
                    or Slider)
                    return true;
            }
            return false;
        }

        // ── 拖拽分隔条（GridSplitter） ──
        private const double _MinLeftWidth = 260;
        private const double _MaxLeftWidth = 520;
        private const double _DesiredRightWidth = 440;
        private const double _MaxLeftWidthFullscreen = 960;
        // 与合成页共用同一组存储键：两页分隔条比例始终同步
        private const string _RatioKeyWindow = "MergePage_LeftPanelRatio_Window";
        private const string _RatioKeyFullscreen = "MergePage_LeftPanelRatio_Fullscreen";

        private bool _isMaximized;                // 当前是否处于最大化/全屏状态
        private bool _isSplitterDragging;
        private double _splitterAnchorX;          // 按下时鼠标在父 Grid 中的 X
        private double _splitterAnchorWidth;      // 按下时左栏的实际宽度

        // 当前状态对应的比例存储键
        private string CurrentRatioKey => _isMaximized ? _RatioKeyFullscreen : _RatioKeyWindow;

        // 检测窗口是否处于最大化/全屏状态
        private void UpdateMaximizedState()
        {
            bool maximized = false;
            var window = App.MainWindow;
            if (window != null)
                maximized = IsZoomed(WinRT.Interop.WindowNative.GetWindowHandle(window));
            _isMaximized = maximized
                || App.MainWindow?.AppWindow?.Presenter is FullScreenPresenter;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool IsZoomed(IntPtr hWnd);

        // 左栏最大宽度：普通窗口维持 520px 上限；最大化/全屏时按内容区宽度放大（约 50%，绝对上限 960px）。
        private double MaxLeftWidthFor(Grid parentGrid)
        {
            double total = parentGrid.ActualWidth - 4;
            if (total <= 0) return _MaxLeftWidth;
            double desiredRightWidth = parentGrid.ColumnDefinitions.Count > 2
                ? Math.Max(_DesiredRightWidth, parentGrid.ColumnDefinitions[2].MinWidth)
                : _DesiredRightWidth;
            double rightLimit = Math.Max(_MinLeftWidth, total - desiredRightWidth);
            if (!_isMaximized)
                return Math.Min(_MaxLeftWidth, rightLimit);
            return Math.Clamp(total * 0.5, _MinLeftWidth, Math.Min(_MaxLeftWidthFullscreen, rightLimit));
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (ConfigPanel.Parent is not Grid parentGrid) return;
            bool wasMaximized = _isMaximized;
            UpdateMaximizedState();
            if (args.DidPresenterChange || wasMaximized != _isMaximized)
                ApplyCurrentRatio(parentGrid);
        }

        // 分隔条按下：记录锚点（鼠标 X + 左栏宽度）
        private void Splitter_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            TaskQueuePanel.ScheduleColumnMinimumRefresh(allowShrink: true);
            UpdateMaximizedState();
            _isSplitterDragging = true;
            var parentGrid = (Grid)ConfigPanel.Parent!;
            var point = e.GetCurrentPoint(parentGrid);
            _splitterAnchorX = point.Position.X;
            _splitterAnchorWidth = ConfigPanel.ActualWidth;
            GridSplitterBar.CapturePointer(e.Pointer);
            e.Handled = true;
        }

        // 分隔条拖动：鼠标的移动量原样加到左栏宽度上
        private void Splitter_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isSplitterDragging) return;
            if (ConfigPanel.Parent is not Grid parentGrid) return;
            var point = e.GetCurrentPoint(parentGrid);
            var newWidth = _splitterAnchorWidth + (point.Position.X - _splitterAnchorX);
            newWidth = Math.Clamp(newWidth, _MinLeftWidth, MaxLeftWidthFor(parentGrid));
            parentGrid.ColumnDefinitions[0].Width = new GridLength(newWidth);
            e.Handled = true;
        }

        // 分隔条释放：停止拖动，并把当前宽度保存到当前模式的比例
        private void Splitter_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            _isSplitterDragging = false;
            GridSplitterBar.ReleasePointerCapture(e.Pointer);
            SaveCurrentRatio();
            if (ConfigPanel.Parent is Grid parentGrid)
                ApplyCurrentRatio(parentGrid);
            e.Handled = true;
        }

        private void Splitter_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
        {
            _isSplitterDragging = false;
            TaskQueuePanel.ScheduleFinalLayoutRefresh();
        }

        private Microsoft.UI.Input.InputSystemCursor? _splitterCursor;

        // 鼠标进入分隔条 → 显示左右拖拽光标
        private void Splitter_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _splitterCursor ??= Microsoft.UI.Input.InputSystemCursor.Create(
                Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);
            if (!ReferenceEquals(this.ProtectedCursor, _splitterCursor))
                this.ProtectedCursor = _splitterCursor;
        }

        // 鼠标离开分隔条 → 恢复默认光标
        private void Splitter_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            this.ProtectedCursor = null;
        }

        // 双击分隔条：当前模式重置为默认的 1:2 比例
        private void Splitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (ConfigPanel.Parent is Grid parentGrid)
            {
                double applied = ApplyLeftRatio(parentGrid, DefaultRatioFor());
                SaveCurrentRatio(applied);
                TaskQueuePanel.ScheduleFinalLayoutRefresh();
            }
            e.Handled = true;
        }

        // 恢复当前模式保存的比例；无保存时按默认 1:2 比例
        private void RestoreLeftPanelWidth()
        {
            if (ConfigPanel.Parent is not Grid parentGrid) return;
            UpdateMaximizedState();
            ApplyCurrentRatio(parentGrid);
        }

        // 按当前模式保存的比例设置左栏
        private void ApplyCurrentRatio(Grid parentGrid)
        {
            UpdateMaximizedState();
            double ratio = AppSettingsService.GetValue(CurrentRatioKey, DefaultRatioFor());
            ApplyLeftRatio(parentGrid, ratio);
            TaskQueuePanel.ScheduleFinalLayoutRefresh();
        }

        // 默认比例：左栏 1 份 : 右栏 2 份（1:2，左栏占 1/3），与窗口宽度无关
        private static double DefaultRatioFor() => 1.0 / 3.0;

        private double ApplyLeftRatio(Grid parentGrid, double ratio)
        {
            double total = parentGrid.ActualWidth - 4;
            if (total <= 0) return ratio;

            double px = ratio * total;
            px = Math.Clamp(px, _MinLeftWidth, MaxLeftWidthFor(parentGrid));
            double leftRatio = px / total;

            parentGrid.ColumnDefinitions[0].Width = new GridLength(leftRatio, GridUnitType.Star);
            parentGrid.ColumnDefinitions[2].Width = new GridLength(1 - leftRatio, GridUnitType.Star);
            return leftRatio;
        }

        // 保存比例到当前模式；不传参时按当前实际宽度换算
        private void SaveCurrentRatio(double? ratio = null)
        {
            UpdateMaximizedState();
            if (ratio is null)
            {
                if (ConfigPanel.Parent is not Grid parentGrid) return;
                double px = ConfigPanel.ActualWidth;
                double total = parentGrid.ActualWidth - 4;
                if (px <= 0 || total <= 0) return;
                ratio = Math.Clamp(px / total, 0.10, 0.90);
            }
            AppSettingsService.SetValue(CurrentRatioKey, Math.Round(ratio.Value, 4));
        }

        private void ContentGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is not Grid parentGrid) return;
            if (_isSplitterDragging) return;

            ApplyCurrentRatio(parentGrid);
        }

        // ── 拆分引导教程 ──────────────────────────────────

        // 教学步骤定义：目标控件名 + 标题 + 说明文字（全部走资源文件多语言）
        private struct TutorialStep
        {
            public string? TargetName;                 // 目标控件 x:Name（延迟解析，防止引用前未初始化）
            public string? TitleKey;                   // 标题资源 key
            public string? ContentKey;                 // 正文资源 key
            public TeachingTipPlacementMode Placement; // 弹窗位置
            public bool IsLast;
            public bool UseTip2;                       // 是否使用独立气泡（锚定在分隔条列）
        }

        private int _tutorialIndex = -1;
        private int _tutorialPendingIndex = -1;
        private readonly List<TutorialStep> _tutorialSteps = new();

        // 点击顶栏帮助按钮或按 F1：启动拆分页的引导教程
        private void HelpBtn_Click(object sender, RoutedEventArgs e)
        {
            if (TutorialTip.IsOpen) { TutorialTip.IsOpen = false; return; }
            ShowTutorialStep(0);
        }

        // 显示指定步骤的 TeachingTip；每步都有「下一步」和「关闭」，最后一步只有「完成」
        private void ShowTutorialStep(int index)
        {
            if (_tutorialSteps.Count == 0) BuildTutorialSteps();
            if (index < 0 || index >= _tutorialSteps.Count) return;

            _tutorialIndex = index;
            var step = _tutorialSteps[index];

            // 第 2 步（拖拽与扫描）用独立的气泡，锚定在分隔条列，从中间弹出
            if (step.UseTip2)
            {
                ShowTutorialStep2();
                return;
            }

            // 延迟解析目标控件：跨子控件名称作用域解析锚点
            TutorialTip.Target = ResolveTarget(step.TargetName);

            int total = _tutorialSteps.Count;
            TutorialTip.Title = step.TitleKey != null
                ? $"{ResourceService.GetString(step.TitleKey)}（{index + 1}/{total}）"
                : "";

            var content = step.ContentKey != null ? ResourceService.GetString(step.ContentKey) : "";
            BuildTutorialContent(TutorialContentPanel, content);

            TutorialTip.PreferredPlacement = step.Placement;
            TutorialTip.ActionButtonContent = step.IsLast ? null : ResourceService.GetString("SplitTutorial_Btn_Next");
            TutorialTip.CloseButtonContent = ResourceService.GetString(step.IsLast ? "SplitTutorial_Btn_Done" : "SplitTutorial_Btn_Close");

            TutorialTip.IsOpen = true;
        }

        // 显示第 2 步（拖拽与扫描）：锚定在分隔条列的中间
        private void ShowTutorialStep2()
        {
            _tutorialIndex = 1;

            int total = _tutorialSteps.Count;
            TutorialTip2.Title = $"{ResourceService.GetString("SplitTutorial_Step02_Title")}（2/{total}）";
            BuildTutorialContent(TutorialContentPanel2, ResourceService.GetString("SplitTutorial_Step02_Content"));

            TutorialTip2.ActionButtonContent = ResourceService.GetString("SplitTutorial_Btn_Next");
            TutorialTip2.CloseButtonContent = ResourceService.GetString("SplitTutorial_Btn_Close");

            TutorialTip2.Target = TutorialTip2Anchor;
            TutorialTip2.PreferredPlacement = TeachingTipPlacementMode.Bottom;

            TutorialTip2.IsOpen = true;
        }

        // 按段落拆分正文，段内支持 **粗体** 标记
        private static void BuildTutorialContent(StackPanel panel, string text)
        {
            panel.Children.Clear();

            var paragraphs = text.Split('\n');
            foreach (var raw in paragraphs)
            {
                var para = raw.Trim();
                if (para.Length == 0) continue;

                var tb = new TextBlock
                {
                    MaxWidth = 400,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    LineHeight = 20,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    IsTextSelectionEnabled = true,
                };

                AppendBoldSegments(tb, para);
                panel.Children.Add(tb);
            }
        }

        // 解析一段文字中的 **粗体** 标记，拆成普通/粗体 Run 追加到 TextBlock
        private static void AppendBoldSegments(TextBlock tb, string para)
        {
            int idx = 0;
            while (idx < para.Length)
            {
                int boldStart = para.IndexOf("**", idx);
                if (boldStart < 0)
                {
                    tb.Inlines.Add(new Run { Text = para[idx..] });
                    return;
                }

                if (boldStart > idx)
                    tb.Inlines.Add(new Run { Text = para[idx..boldStart] });

                int boldEnd = para.IndexOf("**", boldStart + 2);
                if (boldEnd < 0)
                {
                    tb.Inlines.Add(new Run { Text = para[boldStart..] });
                    return;
                }

                tb.Inlines.Add(new Run { Text = para[(boldStart + 2)..boldEnd], FontWeight = FontWeights.SemiBold });
                idx = boldEnd + 2;
            }
        }

        // 跨当前页面与子控件名称作用域解析引导锚点
        private FrameworkElement? ResolveTarget(string? name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return FindName(name) as FrameworkElement
                ?? ConfigPanel.ResolveTutorialTarget(name)
                ?? TopBar.ResolveTutorialTarget(name);
        }

        // 构建拆分页的引导步骤
        private void BuildTutorialSteps()
        {
            _tutorialSteps.Clear();

            // 第 1 步：输入输出目录
            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "InputOutputSection",
                TitleKey = "SplitTutorial_Step01_Title",
                ContentKey = "SplitTutorial_Step01_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            // 第 2 步：拖拽与扫描（锚定在分隔条列中间）
            _tutorialSteps.Add(new TutorialStep
            {
                TitleKey = "SplitTutorial_Step02_Title",
                ContentKey = "SplitTutorial_Step02_Content",
                Placement = TeachingTipPlacementMode.Auto,
                UseTip2 = true,
            });

            // 第 3 步：匹配方式
            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "MatchProtocolComboBox",
                TitleKey = "SplitTutorial_Step03_Title",
                ContentKey = "SplitTutorial_Step03_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            // 第 4 步：输出协议
            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "ProtocolComboBox",
                TitleKey = "SplitTutorial_Step04_Title",
                ContentKey = "SplitTutorial_Step04_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            // 第 5 步：输出格式
            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "OutputFormatComboBox",
                TitleKey = "SplitTutorial_Step05_Title",
                ContentKey = "SplitTutorial_Step05_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            // 第 6 步：命名格式
            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "CustomNamingSection",
                TitleKey = "SplitTutorial_Step06_Title",
                ContentKey = "SplitTutorial_Step06_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            // 第 7 步：开始拆分
            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "StartSplitButton",
                TitleKey = "SplitTutorial_Step07_Title",
                ContentKey = "SplitTutorial_Step07_Content",
                Placement = TeachingTipPlacementMode.Bottom,
                IsLast = true,
            });
        }

        private void TutorialTip_ActionButtonClick(TeachingTip sender, object args)
        {
            int next = _tutorialIndex + 1;
            if (next < _tutorialSteps.Count)
            {
                _tutorialPendingIndex = next;
                TutorialTip.IsOpen = false;
            }
        }

        private void TutorialTip_CloseButtonClick(TeachingTip sender, object args)
        {
            _tutorialPendingIndex = -1;
            TutorialTip.IsOpen = false;
            _tutorialIndex = -1;
        }

        private void TutorialTip_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
        {
            ShowTutorialPendingIfAny();
        }

        private void TutorialTip2_ActionButtonClick(TeachingTip sender, object args)
        {
            int next = _tutorialIndex + 1;
            if (next < _tutorialSteps.Count)
            {
                _tutorialPendingIndex = next;
                TutorialTip2.IsOpen = false;
            }
        }

        private void TutorialTip2_CloseButtonClick(TeachingTip sender, object args)
        {
            _tutorialPendingIndex = -1;
            TutorialTip2.IsOpen = false;
            _tutorialIndex = -1;
        }

        private void TutorialTip2_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
        {
            ShowTutorialPendingIfAny();
        }

        private void ShowTutorialPendingIfAny()
        {
            if (_tutorialPendingIndex < 0) return;
            int next = _tutorialPendingIndex;
            _tutorialPendingIndex = -1;
            ShowTutorialStep(next);
        }
    }
}
