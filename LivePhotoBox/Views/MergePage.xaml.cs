/*
 * MergePage.xaml.cs
 *
 * 实况照片合并页面的协调层代码后置。
 * 协调 MergeTopBar、MergeConfigPanel、MergeTaskQueuePanel 三个独立子控件以及共享 BatchStatusFooter，
 * 负责页面级生命周期、自动滚动、回到顶部按钮、窗口快捷键、全屏预览、错误详情提示、引导教程与分栏分隔条。
 *
 * 对应 ViewModel：MergeViewModel
 */

using LivePhotoBox.Controls.Merge;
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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Views
{
    public sealed partial class MergePage : Page
    {
        // 任务列表自动滚动器，在处理/扫描过程中保持当前任务可见
        private readonly TaskListAutoScroller _scroller;

        // 回到顶部悬浮按钮辅助类
        private ScrollToTopButtonHelper? _scrollToTopHelper;

        // 是否已绑定 ViewModel 事件，防止重复绑定
        private bool _eventsHooked;

        // 页面激活期间接管窗口级快捷键，避免外层 NavigationView 抢走方向键。
        private UIElement? _mergeShortcutHost;
        private readonly List<KeyboardAccelerator> _mergeKeyboardAccelerators = [];

        // 停止不可恢复，必须在一秒内连续按两次 Esc。
        private long _lastStopEscapeTick;

        // 关联的 MergeViewModel
        public MergeViewModel ViewModel => AppViewModel.Instance.Merge;

        // 构造函数：初始化组件、创建自动滚动器、注册加载/卸载事件
        public MergePage()
        {
            InitializeComponent();

            _scroller = new TaskListAutoScroller(
                "Merge",
                isActive: () => ViewModel.IsProcessing || ViewModel.IsScanning,
                getTaskCount: () => ViewModel.DisplayTasks.Count,
                getTaskAt: idx => ViewModel.DisplayTasks[idx]);

            Loaded += MergePage_Loaded;
            Unloaded += MergePage_Unloaded;
        }

        private void MergePage_Loaded(object sender, RoutedEventArgs e)
        {
            AttachMergeShortcuts();
            _scroller.Attach(TaskQueuePanel.TaskListView);

            // 回到顶部悬浮按钮
            _scrollToTopHelper ??= new ScrollToTopButtonHelper(
                TaskQueuePanel.TaskListView,
                TaskQueuePanel.ScrollToTopActionButton);
            _scrollToTopHelper.Attach();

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
        private void MergePage_Unloaded(object sender, RoutedEventArgs e)
        {
            ErrorDetailTip.Dismiss();
            DetachMergeShortcuts();
            _scrollToTopHelper?.Detach();

            _scroller.NotifyPageUnloading();
            _scroller.Detach();

            var appWindow = App.MainWindow?.AppWindow;
            if (appWindow != null)
                appWindow.Changed -= AppWindow_Changed;

            if (!_eventsHooked) return;

            ViewModel.TaskStartedForScroll -= OnTaskStarted;
            ViewModel.ProcessingCompletedForScroll -= OnAllCompleted;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.ScanPresentationRequested -= PrepareScanPresentationAsync;
            ViewModel.ScanSessionStarting -= OnScanSessionStarting;
            ViewModel.ScanResultsFinalizing -= OnScanResultsFinalizing;
            _eventsHooked = false;
        }

        // ── ViewModel 滚动与扫描展示协调 ──────────────────────────────────

        private void OnTaskStarted(object? sender, MergeTask task) =>
            _scroller.NotifyTaskStarted(ViewModel.DisplayTasks.IndexOf(task));

        private void OnAllCompleted(object? sender, EventArgs e) =>
            _scroller.NotifyAllCompleted(wasCancelled: ViewModel.WasStoppedByUser);

        private void OnScanResultsFinalizing(object? sender, EventArgs args) =>
            _scroller.NotifyScanFinished();

        private void OnScanSessionStarting(object? sender, EventArgs e)
        {
            TaskQueuePanel.InvalidateMeasurementVersion();
            _scroller.NotifyScanStarting();
        }

        private async Task PrepareScanPresentationAsync(CancellationToken token)
        {
            try { await TaskQueuePanel.RefreshColumnMinimumsAsync(allowShrink: true, token); }
            catch (OperationCanceledException) when (!IsLoaded && !token.IsCancellationRequested) { return; }
            await ScanResultsPresenter.WaitForLayoutAsync(
                this,
                token,
                TaskQueuePanel.TaskListView,
                TaskQueuePanel.DiagnosticListView);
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

        // ── 顶部操作栏事件协调 ──────────────────────────────────

        private void TopBar_HelpRequested() => ToggleTutorial();

        private void TopBar_SettingsRequested()
        {
            if (App.MainWindow is MainWindow mainWindow)
                mainWindow.NavigateToSettings("Merge");
        }

        private void TopBar_AddFilesRequested(object? sender, Button btn)
        {
            _ = PickAndAddFilesAsync(btn);
        }

        // "添加文件"：多选图片+视频文件 → 按当前配对方式验证 → 追加到队列
        // 自动设置输出目录为第一个文件所在目录下的子文件夹（与拖拽行为一致）
        private async Task PickAndAddFilesAsync(Button btn)
        {
            btn.IsEnabled = false;
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                picker.FileTypeFilter.Add(".jpg");
                picker.FileTypeFilter.Add(".jpeg");
                picker.FileTypeFilter.Add(".heic");
                picker.FileTypeFilter.Add(".heif");
                picker.FileTypeFilter.Add(".mp4");
                picker.FileTypeFilter.Add(".mov");
                var files = await picker.PickMultipleFilesAsync();
                if (files.Count > 0)
                {
                    var paths = files.Select(f => f.Path).ToList();
                    var wasEmpty = ViewModel.Tasks.Count == 0;
                    await ViewModel.AddFilesToQueueAsync(paths);

                    // 队列从空变为有内容时，自动设置输出目录为第一个文件所在目录下的子文件夹
                    if (wasEmpty && ViewModel.Tasks.Count > 0)
                    {
                        var firstFileDir = Path.GetDirectoryName(paths[0]);
                        if (!string.IsNullOrEmpty(firstFileDir))
                        {
                            ViewModel.OutputDirectory = Path.Combine(
                                firstFileDir,
                                ResourceService.GetString("OutputDir_LivePhotos"));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Merge($"AddFiles failed: {ex.Message}", LogLevel.Error, ex);
                ViewModel.ReportImportFailure(ex);
            }
            finally { btn.IsEnabled = ViewModel.CanEditInputConfiguration; }
        }

        // ── 右侧队列面板事件协调 ──────────────────────────────────

        private void TaskQueuePanel_MinimumSurfaceWidthChanged(object? sender, double requiredRightWidth)
        {
            if (ContentGrid.ColumnDefinitions.Count <= 2) return;

            ContentGrid.ColumnDefinitions[2].MinWidth = Math.Ceiling(Math.Max(
                _DesiredRightWidth,
                requiredRightWidth));

            // 内容最小值变大时，只在必要时把左栏收回到新的合法范围，不重放保存比例。
            if (!_isSplitterDragging && ConfigPanel.ActualWidth > MaxLeftWidthFor(ContentGrid))
                ContentGrid.ColumnDefinitions[0].Width = new GridLength(MaxLeftWidthFor(ContentGrid));
        }

        private void TaskQueuePanel_PreviewImagePathRequested(object? sender, string path)
        {
            PreviewByImagePath(path);
        }

        private void TaskQueuePanel_StatusDetailRequested(object? sender, MergeStatusDetailRequestedEventArgs e)
        {
            ErrorDetailTip.Title = ResourceService.GetString("ProductOutcome_ResultTitle");
            ErrorDetailText.Text = e.Summary;
            ErrorDetailTip.ToggleAt(e.Target, e.IsDiagnostic);
        }

        private void TaskQueuePanel_DismissErrorDetailRequested()
        {
            ErrorDetailTip.Dismiss();
        }

        // ── 全屏预览 ──────────────────────────────────

        private void PreviewTask(MergeTask task)
        {
            if (string.IsNullOrWhiteSpace(task.ImagePath)) return;
            PreviewByImagePath(task.ImagePath);
        }

        private void PreviewByImagePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var items = LightboxItemSource.FromMergeTasks(ViewModel.Tasks);
            var paths = items.Select(i => i.ImagePath).ToList();
            int idx = paths.IndexOf(path);
            if (idx < 0) return;
            _ = ((MainWindow)App.MainWindow!).Lightbox.ShowAsync(items, idx);
        }

        // ── 快捷键协调 ──────────────────────────────────

        private void AttachMergeShortcuts()
        {
            if (_mergeShortcutHost != null || App.MainWindow?.Content is not UIElement host)
                return;

            host.PreviewKeyDown += MergeShortcutHost_PreviewKeyDown;
            _mergeShortcutHost = host;
            RegisterMergeKeyboardAccelerators(host);
        }

        private void RegisterMergeKeyboardAccelerators(UIElement host)
        {
            RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift, () =>
                {
                    if (!ViewModel.CanEditInputConfiguration) return false;
                    ConfigPanel.TriggerBrowseInput();
                    return true;
                });

            RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    if (!ViewModel.CanEditInputConfiguration) return false;
                    _ = PickAndAddFilesAsync(TopBar.AddFilesActionButton);
                    return true;
                });

            RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Menu, () =>
                {
                    if (!ViewModel.CanEditOutputConfiguration) return false;
                    ConfigPanel.TriggerBrowseOutput();
                    return true;
                });

            RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey.I,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift,
                () => TryExecuteMergeCommand(ViewModel.OpenMergeInputFolderCommand));

            RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey.E,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift,
                () => TryExecuteMergeCommand(ViewModel.OpenMergeOutputFolderCommand));

            RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey.Enter,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    if (ViewModel.IsScanning || ViewModel.IsProcessing) return false;
                    return TryExecuteMergeCommand(ViewModel.ToggleProcessCommand);
                });

            RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey.F,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    TaskQueuePanel.FocusSearchBox();
                    return true;
                });
        }

        private void RegisterMergeKeyboardAccelerator(Windows.System.VirtualKey key,
            Windows.System.VirtualKeyModifiers modifiers, Func<bool> execute)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) => args.Handled = execute();
            _mergeShortcutHost!.KeyboardAccelerators.Add(accelerator);
            _mergeKeyboardAccelerators.Add(accelerator);
        }

        private static bool TryExecuteMergeCommand(System.Windows.Input.ICommand command)
        {
            if (!command.CanExecute(null)) return false;
            command.Execute(null);
            return true;
        }

        private void DetachMergeShortcuts()
        {
            if (_mergeShortcutHost == null)
                return;

            _mergeShortcutHost.PreviewKeyDown -= MergeShortcutHost_PreviewKeyDown;
            foreach (var accelerator in _mergeKeyboardAccelerators)
                _mergeShortcutHost.KeyboardAccelerators.Remove(accelerator);
            _mergeKeyboardAccelerators.Clear();
            _mergeShortcutHost = null;
        }

        private void MergeShortcutHost_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (App.MainWindow is MainWindow { Lightbox.IsOpen: true })
                return;

            bool controlDown = IsMergeModifierDown(Windows.System.VirtualKey.Control);
            bool shiftDown = IsMergeModifierDown(Windows.System.VirtualKey.Shift);
            bool altDown = IsMergeModifierDown(Windows.System.VirtualKey.Menu);

            bool isGlobalShortcut = e.Key is Windows.System.VirtualKey.F1
                    or Windows.System.VirtualKey.F5
                    or Windows.System.VirtualKey.Escape
                || (controlDown && e.Key is Windows.System.VirtualKey.O
                    or Windows.System.VirtualKey.I
                    or Windows.System.VirtualKey.E
                    or Windows.System.VirtualKey.F
                    or Windows.System.VirtualKey.Enter)
                || (altDown && e.Key == Windows.System.VirtualKey.O);

            DependencyObject? focused = _mergeShortcutHost?.XamlRoot != null
                ? FocusManager.GetFocusedElement(_mergeShortcutHost.XamlRoot) as DependencyObject
                : null;
            if (ShouldPreserveMergeShortcut(focused) && !isGlobalShortcut)
                return;

            bool noModifiers = !controlDown && !shiftDown && !altDown;
            bool onlyControl = controlDown && !shiftDown && !altDown;
            bool controlShift = controlDown && shiftDown && !altDown;
            bool focusQueue = false;
            var taskListView = TaskQueuePanel.TaskListView;

            if (onlyControl && e.Key == Windows.System.VirtualKey.O && ViewModel.CanEditInputConfiguration)
            {
                _ = PickAndAddFilesAsync(TopBar.AddFilesActionButton);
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
                && ViewModel.OpenMergeInputFolderCommand.CanExecute(null))
            {
                ViewModel.OpenMergeInputFolderCommand.Execute(null);
                e.Handled = true;
            }
            else if (controlShift && e.Key == Windows.System.VirtualKey.E
                && ViewModel.OpenMergeOutputFolderCommand.CanExecute(null))
            {
                ViewModel.OpenMergeOutputFolderCommand.Execute(null);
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
                ToggleTutorial();
                e.Handled = true;
            }
            else if (noModifiers && e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
            {
                e.Handled = TryNavigateMergeTask(e.Key);
                focusQueue = e.Handled;
            }
            else if (noModifiers && e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space
                && taskListView.SelectedItem is MergeTask previewTask)
            {
                PreviewTask(previewTask);
                e.Handled = true;
                focusQueue = true;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.Delete
                && !ViewModel.IsScanning && !ViewModel.IsProcessing
                && taskListView.SelectedItem is MergeTask deleteTask)
            {
                ViewModel.RemoveTask(deleteTask);
                e.Handled = true;
                focusQueue = true;
            }
            if (focusQueue)
                taskListView.Focus(FocusState.Programmatic);
        }

        private bool TryNavigateMergeTask(Windows.System.VirtualKey key)
        {
            if (ViewModel.DisplayTasks.Count == 0)
                return false;

            var taskListView = TaskQueuePanel.TaskListView;
            int currentIndex = taskListView.SelectedIndex;
            int nextIndex = currentIndex < 0
                ? 0
                : key == Windows.System.VirtualKey.Up
                    ? Math.Max(0, currentIndex - 1)
                    : Math.Min(ViewModel.DisplayTasks.Count - 1, currentIndex + 1);

            taskListView.SelectedIndex = nextIndex;
            taskListView.ScrollIntoView(ViewModel.DisplayTasks[nextIndex]);
            return true;
        }

        private static bool IsMergeModifierDown(Windows.System.VirtualKey key)
        {
            if (IsMergeKeyDown(key)) return true;
            return key switch
            {
                Windows.System.VirtualKey.Control =>
                    IsMergeKeyDown(Windows.System.VirtualKey.LeftControl)
                    || IsMergeKeyDown(Windows.System.VirtualKey.RightControl),
                Windows.System.VirtualKey.Shift =>
                    IsMergeKeyDown(Windows.System.VirtualKey.LeftShift)
                    || IsMergeKeyDown(Windows.System.VirtualKey.RightShift),
                Windows.System.VirtualKey.Menu =>
                    IsMergeKeyDown(Windows.System.VirtualKey.LeftMenu)
                    || IsMergeKeyDown(Windows.System.VirtualKey.RightMenu),
                _ => false
            };
        }

        private static bool IsMergeKeyDown(Windows.System.VirtualKey key) =>
            (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        private static bool ShouldPreserveMergeShortcut(DependencyObject? source)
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

        // ── 合成引导教程 ──────────────────────────────────

        private struct TutorialStep
        {
            public string? TargetName;
            public string? TitleKey;
            public string? ContentKey;
            public TeachingTipPlacementMode Placement;
            public bool IsLast;
            public bool UseTip2;
        }

        private int _tutorialIndex = -1;
        private int _tutorialPendingIndex = -1;
        private readonly List<TutorialStep> _tutorialSteps = new();

        private void ToggleTutorial()
        {
            if (TutorialTip.IsOpen) { TutorialTip.IsOpen = false; return; }
            ShowTutorialStep(0);
        }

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

            TutorialTip.Target = ResolveTarget(step.TargetName);

            int total = _tutorialSteps.Count;
            TutorialTip.Title = step.TitleKey != null
                ? $"{ResourceService.GetString(step.TitleKey)}（{index + 1}/{total}）"
                : "";

            var content = step.ContentKey != null ? ResourceService.GetString(step.ContentKey) : "";
            BuildTutorialContent(TutorialContentPanel, content);

            TutorialTip.PreferredPlacement = step.Placement;
            TutorialTip.ActionButtonContent = step.IsLast ? null : ResourceService.GetString("MergeTutorial_Btn_Next");
            TutorialTip.CloseButtonContent = ResourceService.GetString(step.IsLast ? "MergeTutorial_Btn_Done" : "MergeTutorial_Btn_Close");

            TutorialTip.IsOpen = true;
        }

        private void ShowTutorialStep2()
        {
            _tutorialIndex = 1;

            int total = _tutorialSteps.Count;
            TutorialTip2.Title = $"{ResourceService.GetString("MergeTutorial_Step02_Title")}（2/{total}）";
            BuildTutorialContent(TutorialContentPanel2, ResourceService.GetString("MergeTutorial_Step02_Content"));

            TutorialTip2.ActionButtonContent = ResourceService.GetString("MergeTutorial_Btn_Next");
            TutorialTip2.CloseButtonContent = ResourceService.GetString("MergeTutorial_Btn_Close");

            TutorialTip2.Target = TutorialTip2Anchor;
            TutorialTip2.PreferredPlacement = TeachingTipPlacementMode.Bottom;

            TutorialTip2.IsOpen = true;
        }

        private FrameworkElement? ResolveTarget(string? name) => name switch
        {
            "InputOutputSection" => ConfigPanel.InputOutputTarget,
            "PairingMethodComboBox" => ConfigPanel.PairingMethodTarget,
            "ProtocolComboBox" => ConfigPanel.ProtocolTarget,
            "OutputFormatComboBox" => ConfigPanel.OutputFormatTarget,
            "CustomNamingSection" => ConfigPanel.CustomNamingTarget,
            "StartMergeButton" => TopBar.StartMergeTarget,
            _ => string.IsNullOrEmpty(name) ? null : FindName(name) as FrameworkElement
        };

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

        private static void AppendBoldSegments(TextBlock tb, string para)
        {
            int idx = 0;
            while (idx < para.Length)
            {
                int boldStart = para.IndexOf("**", idx, StringComparison.Ordinal);
                if (boldStart < 0)
                {
                    tb.Inlines.Add(new Run { Text = para[idx..] });
                    return;
                }

                if (boldStart > idx)
                    tb.Inlines.Add(new Run { Text = para[idx..boldStart] });

                int boldEnd = para.IndexOf("**", boldStart + 2, StringComparison.Ordinal);
                if (boldEnd < 0)
                {
                    tb.Inlines.Add(new Run { Text = para[boldStart..] });
                    return;
                }

                tb.Inlines.Add(new Run { Text = para[(boldStart + 2)..boldEnd], FontWeight = FontWeights.SemiBold });
                idx = boldEnd + 2;
            }
        }

        private void BuildTutorialSteps()
        {
            _tutorialSteps.Clear();

            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "InputOutputSection",
                TitleKey = "MergeTutorial_Step01_Title",
                ContentKey = "MergeTutorial_Step01_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            _tutorialSteps.Add(new TutorialStep
            {
                TitleKey = "MergeTutorial_Step02_Title",
                ContentKey = "MergeTutorial_Step02_Content",
                Placement = TeachingTipPlacementMode.Auto,
                UseTip2 = true,
            });

            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "PairingMethodComboBox",
                TitleKey = "MergeTutorial_Step03_Title",
                ContentKey = "MergeTutorial_Step03_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "ProtocolComboBox",
                TitleKey = "MergeTutorial_Step04_Title",
                ContentKey = "MergeTutorial_Step04_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "OutputFormatComboBox",
                TitleKey = "MergeTutorial_Step05_Title",
                ContentKey = "MergeTutorial_Step05_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "CustomNamingSection",
                TitleKey = "MergeTutorial_Step06_Title",
                ContentKey = "MergeTutorial_Step06_Content",
                Placement = TeachingTipPlacementMode.Right,
            });

            _tutorialSteps.Add(new TutorialStep
            {
                TargetName = "StartMergeButton",
                TitleKey = "MergeTutorial_Step07_Title",
                ContentKey = "MergeTutorial_Step07_Content",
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

        // ── 拖拽分隔条（GridSplitter） ──

        private const double _MinLeftWidth = 260;
        private const double _MaxLeftWidth = 520;
        private const double _DesiredRightWidth = 440;
        private const double _MaxLeftWidthFullscreen = 960;
        private const string _RatioKeyWindow = "MergePage_LeftPanelRatio_Window";
        private const string _RatioKeyFullscreen = "MergePage_LeftPanelRatio_Fullscreen";

        private bool _isMaximized;
        private bool _isSplitterDragging;
        private double _splitterAnchorX;
        private double _splitterAnchorWidth;

        private string CurrentRatioKey => _isMaximized ? _RatioKeyFullscreen : _RatioKeyWindow;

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

        private void Splitter_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // 拖动开始前只测量一次真实内容；PointerMoved 中仅做比例数值计算。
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

        private void Splitter_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            _splitterCursor ??= Microsoft.UI.Input.InputSystemCursor.Create(
                Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);
            if (!ReferenceEquals(this.ProtectedCursor, _splitterCursor))
                this.ProtectedCursor = _splitterCursor;
        }

        private void Splitter_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            this.ProtectedCursor = null;
        }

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

        private void RestoreLeftPanelWidth()
        {
            if (ConfigPanel.Parent is not Grid parentGrid) return;
            UpdateMaximizedState();
            ApplyCurrentRatio(parentGrid);
        }

        private void ApplyCurrentRatio(Grid parentGrid)
        {
            UpdateMaximizedState();
            double ratio = AppSettingsService.GetValue(CurrentRatioKey, DefaultRatioFor());
            ApplyLeftRatio(parentGrid, ratio);
            TaskQueuePanel.ScheduleFinalLayoutRefresh();
        }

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
    }
}
