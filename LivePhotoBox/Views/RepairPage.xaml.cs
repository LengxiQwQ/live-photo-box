/*
 * RepairPage.xaml.cs
 *
 * 实况照片修复页面的代码后置。
 * 负责页面生命周期、快捷键协调、自动滚动与缩略图定时器调度、Lightbox 全屏预览及诊断/状态详情 TeachingTip。
 * 顶部配置/筛选栏与任务列表已解耦至 Controls/Repair/ 下的独立 UserControl。
 *
 * 对应 ViewModel：RepairViewModel
 */

using LivePhotoBox.Controls.Repair;
using LivePhotoBox.Helpers;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Views
{
    public sealed partial class RepairPage : Page
    {
        // 任务列表自动滚动器，在处理/扫描过程中保持当前任务可见
        private readonly TaskListAutoScroller _scroller;

        // 回到顶部悬浮按钮辅助类
        private ScrollToTopButtonHelper? _scrollToTopHelper;

        // 是否已绑定 ViewModel 事件
        private bool _eventsHooked;

        // 页面激活期间接管窗口级快捷键，避免外层 NavigationView 抢占队列方向键。
        private UIElement? _repairShortcutHost;
        private readonly List<KeyboardAccelerator> _repairKeyboardAccelerators = [];

        // 停止不可恢复，必须在一秒内连续按两次 Esc。
        private long _lastStopEscapeTick;

        // 是否已挂载 ScrollViewer.ViewChanged 事件
        private bool _scrollViewerHooked;

        // 缩略图加载：由独立定时器在滚动稳定后检查视口并按批加载
        private DispatcherQueueTimer? _thumbnailCheckTimer;
        private const int ScrollSettleMs = 100;
        private const int ThumbnailCheckIntervalMs = 200;

        // 关联的 RepairViewModel
        public RepairViewModel ViewModel => AppViewModel.Instance.Repair;

        public RepairPage()
        {
            InitializeComponent();

            _scroller = new TaskListAutoScroller(
                "Repair",
                isActive: () => ViewModel.IsProcessing || ViewModel.IsScanning,
                getTaskCount: () => ViewModel.FilteredTasks.Count,
                getTaskAt: idx => ViewModel.FilteredTasks[idx]);

            Loaded += RepairPage_Loaded;
            Unloaded += RepairPage_Unloaded;
        }

        // ── 页面生命周期与滚动协调 ──────────────────────────

        private void RepairPage_Loaded(object sender, RoutedEventArgs e)
        {
            AttachRepairShortcuts();
            _scroller.Attach(TaskQueuePanel.TaskListView);

            // 回到顶部悬浮按钮
            _scrollToTopHelper ??= new ScrollToTopButtonHelper(
                TaskQueuePanel.TaskListView,
                TaskQueuePanel.ScrollToTopActionButton);
            _scrollToTopHelper.Attach();

            // 查找 ListView 内部的 ScrollViewer 并注册 ViewChanged 事件
            if (!_scrollViewerHooked)
            {
                var sv = FindFirstDescendant<ScrollViewer>(TaskQueuePanel.TaskListView);
                if (sv != null)
                {
                    sv.ViewChanged += OnScrollViewChanged;
                    _scrollViewerHooked = true;
                }
            }

            // 创建缩略图检查定时器（独立于滚动事件，避免频繁触发）
            if (ThumbnailService.IsLoadingEnabled && _thumbnailCheckTimer == null)
            {
                var disp = App.MainWindow?.DispatcherQueue;
                if (disp != null)
                {
                    _thumbnailCheckTimer = disp.CreateTimer();
                    _thumbnailCheckTimer.Interval = TimeSpan.FromMilliseconds(ThumbnailCheckIntervalMs);
                    _thumbnailCheckTimer.Tick += ThumbnailCheckTimer_Tick;
                    _thumbnailCheckTimer.Start();
                }
            }

            if (_eventsHooked) return;

            ViewModel.TaskStartedForScroll += OnTaskStarted;
            ViewModel.ProcessingCompletedForScroll += OnAllCompleted;
            ViewModel.ScanItemsFlushed += OnItemsFlushed;
            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.ScanPresentationRequested += PrepareScanPresentationAsync;
            ViewModel.ScanSessionStarting += OnScanSessionStarting;
            ViewModel.ScanResultsFinalizing += OnScanResultsFinalizing;
            _eventsHooked = true;
        }

        private void RepairPage_Unloaded(object sender, RoutedEventArgs e)
        {
            ErrorDetailTip.Dismiss();
            DetachRepairShortcuts();
            _scrollToTopHelper?.Detach();

            _scroller.NotifyPageUnloading();
            _scroller.Detach();

            var sv = FindFirstDescendant<ScrollViewer>(TaskQueuePanel.TaskListView);
            if (sv != null)
            {
                sv.ViewChanged -= OnScrollViewChanged;
                _scrollViewerHooked = false;
            }

            if (_thumbnailCheckTimer != null)
            {
                _thumbnailCheckTimer.Stop();
                _thumbnailCheckTimer.Tick -= ThumbnailCheckTimer_Tick;
                _thumbnailCheckTimer = null;
            }

            if (!_eventsHooked) return;

            ViewModel.TaskStartedForScroll -= OnTaskStarted;
            ViewModel.ProcessingCompletedForScroll -= OnAllCompleted;
            ViewModel.ScanItemsFlushed -= OnItemsFlushed;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.ScanPresentationRequested -= PrepareScanPresentationAsync;
            ViewModel.ScanSessionStarting -= OnScanSessionStarting;
            ViewModel.ScanResultsFinalizing -= OnScanResultsFinalizing;
            _eventsHooked = false;
        }

        private static T? FindFirstDescendant<T>(DependencyObject parent) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match) return match;
                var descendant = FindFirstDescendant<T>(child);
                if (descendant != null) return descendant;
            }
            return null;
        }

        private void OnScrollViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) =>
            TaskQueuePanel.UpdateCurrentViewGroup();

        private void OnTaskStarted(object? sender, RepairTask task) =>
            _scroller.NotifyTaskStarted(ViewModel.FilteredTasks.IndexOf(task));

        private void OnAllCompleted(object? sender, EventArgs e) =>
            _scroller.NotifyAllCompleted(wasCancelled: ViewModel.WasStoppedByUser);

        private void OnItemsFlushed(object? sender, EventArgs e)
        {
            _scroller.NotifyItemsFlushed();
            TaskQueuePanel.UpdateCurrentViewGroup();
        }

        private void OnScanResultsFinalizing(object? sender, EventArgs args) =>
            _scroller.NotifyScanFinished();

        private void OnScanSessionStarting(object? sender, EventArgs e) =>
            _scroller.NotifyScanStarting();

        private Task PrepareScanPresentationAsync(CancellationToken token) =>
            ScanResultsPresenter.WaitForLayoutAsync(this, token, TaskQueuePanel.TaskListView);

        private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(ViewModel.IsScanning))
            {
                if (!ViewModel.IsScanning)
                {
                    _scroller.NotifyScanFinished();
                    TaskQueuePanel.LoadVisibleThumbnails(maxPerBatch: 6, staggerMs: 50);
                    TaskQueuePanel.UpdateCurrentViewGroup();
                }
            }
            else if (e.PropertyName == nameof(ViewModel.FilterMode))
                TaskQueuePanel.UpdateCurrentViewGroup();
            else if (e.PropertyName == nameof(ViewModel.IsProcessing) && ViewModel.IsProcessing)
                _scroller.NotifyProcessingStarting();
            else if (e.PropertyName == nameof(ViewModel.IsPaused) && !ViewModel.IsPaused)
                _scroller.NotifyProcessingResumed();
        }

        private void ThumbnailCheckTimer_Tick(DispatcherQueueTimer sender, object args)
        {
            if (!ThumbnailService.IsLoadingEnabled) return;
            if (Environment.TickCount64 - TaskQueuePanel.LastContainerChangeTick >= ScrollSettleMs)
                TaskQueuePanel.LoadVisibleThumbnails(maxPerBatch: 4, staggerMs: 50);
        }

        // ── 子控件事件协调 ──────────────────────────────────

        private void HeaderPanel_SettingsRequested(object? sender, EventArgs e) =>
            NavigateToRepairSettings();

        private void NavigateToRepairSettings()
        {
            if (App.MainWindow is MainWindow mainWindow)
                mainWindow.NavigateToSettings("Repair");
        }

        private void TaskQueuePanel_PreviewRequested(object? sender, RepairTask task) =>
            PreviewTask(task);

        private void TaskQueuePanel_RevealPathRequested(object? sender, string path)
        {
            try { FilePickerService.RevealInExplorer(path); }
            catch (Exception ex) { LogService.Debug($"RepairPage reveal in explorer failed: {ex.Message}", LogSource.UI); }
        }

        private void TaskQueuePanel_ShowInFolderRequested(object? sender, RepairTaskSlotEventArgs e)
        {
            string? fallbackPath = e.Slot == 2 ? e.Task.File2Path : e.Task.File1Path;
            RepairFileEntry? entry = e.Slot == 2 ? e.Task.File2Entry : e.Task.File1Entry;
            string? targetPath = entry?.PublishedOutputs.FirstOrDefault()?.Path ?? fallbackPath;

            if (string.IsNullOrWhiteSpace(targetPath)) return;

            if (File.Exists(targetPath) || Directory.Exists(targetPath))
            {
                FilePickerService.RevealInExplorer(targetPath);
            }
            else if (!string.IsNullOrWhiteSpace(fallbackPath) && File.Exists(fallbackPath))
            {
                FilePickerService.RevealInExplorer(fallbackPath);
            }
        }

        private void TaskQueuePanel_OpenOutputFolderRequested(object? sender, EventArgs e) =>
            OpenTargetOutputFolder();

        private void TaskQueuePanel_ShowSourceInFolderRequested(object? sender, RepairTaskSlotEventArgs e)
        {
            string? sourcePath = e.Slot == 2 ? e.Task.File2Path : e.Task.File1Path;
            if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                FilePickerService.RevealInExplorer(sourcePath);
            }
        }

        private void TaskQueuePanel_DeleteTaskSlotRequested(object? sender, RepairTaskSlotEventArgs e) =>
            ViewModel.RemoveTaskSlot(e.Task, e.Slot);

        private void TaskQueuePanel_IssueDescriptionTapped(object? sender, RepairTaskTipEventArgs e)
        {
            var entry = e.IsFile2 ? e.Task.File2Entry : e.Task.File1Entry;
            ProcessStatus status = e.IsFile2 ? e.Task.File2Status : e.Task.File1Status;
            string details = e.IsFile2 ? e.Task.File2Details : e.Task.File1Details;
            string tipText = FormatDiagnosisTip(entry, status, details);
            if (string.IsNullOrWhiteSpace(tipText)) return;
            SetErrorDetailContent(tipText);
            ErrorDetailTip.ToggleAt(e.TargetElement);
        }

        private void TaskQueuePanel_StatusTapped(object? sender, RepairTaskTipEventArgs e)
        {
            var entry = e.IsFile2 ? e.Task.File2Entry : e.Task.File1Entry;
            ProcessStatus status = e.IsFile2 ? e.Task.File2Status : e.Task.File1Status;
            string details = e.IsFile2 ? e.Task.File2Details : e.Task.File1Details;
            string tipText = FormatStatusTip(entry, status, details);
            if (string.IsNullOrWhiteSpace(tipText)) return;
            SetErrorDetailContent(tipText);
            ErrorDetailTip.ToggleAt(e.TargetElement);
        }

        private void TaskQueuePanel_FolderDropped(object? sender, string targetPath)
        {
            LogService.Repair($"Drop folder: {targetPath}");
            ViewModel.InputDirectory = targetPath;
        }

        private void OpenTargetOutputFolder()
        {
            try
            {
                string targetDir = ViewModel.GetEffectiveOutputDirectory();
                if (string.IsNullOrWhiteSpace(targetDir)) return;

                if (!Directory.Exists(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                FilePickerService.OpenFolderInExplorer(targetDir);
            }
            catch (Exception ex)
            {
                LogService.Repair($"OpenTargetOutputFolder error: {ex.Message}", LogLevel.Error, ex);
            }
        }

        // ── 全屏预览 ────────────────────────────────────────

        // 在 Lightbox 中全屏预览文件（复用扫描配对信息，零 I/O）
        private void PreviewTask(RepairTask task)
        {
            var previewTasks = ViewModel.FilteredTasks.Where(t => !t.IsGroupHeader).ToList();
            int idx = previewTasks.IndexOf(task);
            if (idx < 0) return;
            _ = ((MainWindow)App.MainWindow!).Lightbox.ShowInspectedAsync(
                () => LightboxItemSource.FromRepairTasks(previewTasks), idx);
        }

        // ── 页面级快捷键 ────────────────────────────────────

        private void AttachRepairShortcuts()
        {
            if (_repairShortcutHost != null || App.MainWindow?.Content is not UIElement host)
                return;

            host.PreviewKeyDown += RepairShortcutHost_PreviewKeyDown;
            _repairShortcutHost = host;
            RegisterRepairKeyboardAccelerators();
        }

        private void RegisterRepairKeyboardAccelerators()
        {
            RegisterRepairKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Control,
                () => TryExecuteRepairCommand(ViewModel.PickInputDirectoryCommand));

            RegisterRepairKeyboardAccelerator(Windows.System.VirtualKey.O,
                Windows.System.VirtualKeyModifiers.Menu,
                () => TryExecuteRepairCommand(ViewModel.PickOutputDirectoryCommand));

            RegisterRepairKeyboardAccelerator(Windows.System.VirtualKey.I,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift,
                () => TryExecuteRepairCommand(ViewModel.OpenRepairInputFolderCommand));

            RegisterRepairKeyboardAccelerator(Windows.System.VirtualKey.E,
                Windows.System.VirtualKeyModifiers.Control | Windows.System.VirtualKeyModifiers.Shift,
                () => TryExecuteRepairCommand(ViewModel.OpenRepairOutputFolderCommand));

            RegisterRepairKeyboardAccelerator(Windows.System.VirtualKey.Enter,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    if (ViewModel.IsScanning || ViewModel.IsProcessing) return false;
                    return TryExecuteRepairCommand(ViewModel.ToggleProcessCommand);
                });

            RegisterRepairKeyboardAccelerator(Windows.System.VirtualKey.F,
                Windows.System.VirtualKeyModifiers.Control, () => HeaderPanel.OpenFilterMenu());

            RegisterRepairKeyboardAccelerator((Windows.System.VirtualKey)188,
                Windows.System.VirtualKeyModifiers.Control, () =>
                {
                    NavigateToRepairSettings();
                    return true;
                });
        }

        private void RegisterRepairKeyboardAccelerator(Windows.System.VirtualKey key,
            Windows.System.VirtualKeyModifiers modifiers, Func<bool> execute)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) => args.Handled = execute();
            _repairShortcutHost!.KeyboardAccelerators.Add(accelerator);
            _repairKeyboardAccelerators.Add(accelerator);
        }

        private static bool TryExecuteRepairCommand(System.Windows.Input.ICommand command, object? parameter = null)
        {
            if (!command.CanExecute(parameter)) return false;
            command.Execute(parameter);
            return true;
        }

        private void DetachRepairShortcuts()
        {
            if (_repairShortcutHost == null)
                return;

            _repairShortcutHost.PreviewKeyDown -= RepairShortcutHost_PreviewKeyDown;
            foreach (var accelerator in _repairKeyboardAccelerators)
                _repairShortcutHost.KeyboardAccelerators.Remove(accelerator);
            _repairKeyboardAccelerators.Clear();
            _repairShortcutHost = null;
        }

        private void RepairShortcutHost_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (App.MainWindow is MainWindow { Lightbox.IsOpen: true })
                return;

            const Windows.System.VirtualKey oemComma = (Windows.System.VirtualKey)188;
            const ushort commaScanCode = 0x33;
            bool controlDown = IsRepairModifierDown(Windows.System.VirtualKey.Control);
            bool shiftDown = IsRepairModifierDown(Windows.System.VirtualKey.Shift);
            bool altDown = IsRepairModifierDown(Windows.System.VirtualKey.Menu);
            bool isCommaKey = e.Key == oemComma
                || e.OriginalKey == oemComma
                || e.KeyStatus.ScanCode == commaScanCode;

            bool isGlobalShortcut = e.Key is Windows.System.VirtualKey.F1
                    or Windows.System.VirtualKey.F5
                    or Windows.System.VirtualKey.Escape
                || (controlDown && e.Key is Windows.System.VirtualKey.O
                    or Windows.System.VirtualKey.I
                    or Windows.System.VirtualKey.E
                    or Windows.System.VirtualKey.F
                    or Windows.System.VirtualKey.Enter)
                || (altDown && e.Key == Windows.System.VirtualKey.O)
                || (controlDown && isCommaKey);

            DependencyObject? focused = _repairShortcutHost?.XamlRoot != null
                ? FocusManager.GetFocusedElement(_repairShortcutHost.XamlRoot) as DependencyObject
                : null;
            if (ShouldPreserveRepairShortcut(focused) && !isGlobalShortcut)
                return;

            bool noModifiers = !controlDown && !shiftDown && !altDown;
            bool onlyControl = controlDown && !shiftDown && !altDown;
            bool controlShift = controlDown && shiftDown && !altDown;
            bool focusQueue = false;

            if (onlyControl && e.Key == Windows.System.VirtualKey.O
                && ViewModel.PickInputDirectoryCommand.CanExecute(null))
            {
                ViewModel.PickInputDirectoryCommand.Execute(null);
                e.Handled = true;
            }
            else if (altDown && !controlDown && !shiftDown
                && e.Key == Windows.System.VirtualKey.O
                && ViewModel.PickOutputDirectoryCommand.CanExecute(null))
            {
                ViewModel.PickOutputDirectoryCommand.Execute(null);
                e.Handled = true;
            }
            else if (controlShift && e.Key == Windows.System.VirtualKey.I
                && ViewModel.OpenRepairInputFolderCommand.CanExecute(null))
            {
                ViewModel.OpenRepairInputFolderCommand.Execute(null);
                e.Handled = true;
            }
            else if (controlShift && e.Key == Windows.System.VirtualKey.E
                && ViewModel.OpenRepairOutputFolderCommand.CanExecute(null))
            {
                ViewModel.OpenRepairOutputFolderCommand.Execute(null);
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
                e.Handled = HeaderPanel.OpenFilterMenu();
                return;
            }
            else if (noModifiers && e.Key == Windows.System.VirtualKey.F1)
            {
                e.Handled = TryExecuteRepairCommand(ViewModel.GoToTutorialCommand, "Repair");
            }
            else if (onlyControl && isCommaKey)
            {
                NavigateToRepairSettings();
                e.Handled = true;
            }
            else if (noModifiers && e.Key is Windows.System.VirtualKey.Up or Windows.System.VirtualKey.Down)
            {
                e.Handled = TaskQueuePanel.TryNavigateTask(e.Key);
                focusQueue = e.Handled;
            }
            else if (noModifiers && e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space
                && TaskQueuePanel.SelectedTask is RepairTask previewTask)
            {
                PreviewTask(previewTask);
                e.Handled = true;
                focusQueue = true;
            }

            if (focusQueue)
                TaskQueuePanel.FocusQueue();
        }

        private static bool IsRepairModifierDown(Windows.System.VirtualKey key)
        {
            if (IsRepairKeyDown(key)) return true;
            return key switch
            {
                Windows.System.VirtualKey.Control =>
                    IsRepairKeyDown(Windows.System.VirtualKey.LeftControl)
                    || IsRepairKeyDown(Windows.System.VirtualKey.RightControl),
                Windows.System.VirtualKey.Shift =>
                    IsRepairKeyDown(Windows.System.VirtualKey.LeftShift)
                    || IsRepairKeyDown(Windows.System.VirtualKey.RightShift),
                Windows.System.VirtualKey.Menu =>
                    IsRepairKeyDown(Windows.System.VirtualKey.LeftMenu)
                    || IsRepairKeyDown(Windows.System.VirtualKey.RightMenu),
                _ => false
            };
        }

        private static bool IsRepairKeyDown(Windows.System.VirtualKey key) =>
            (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
                & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

        private static bool ShouldPreserveRepairShortcut(DependencyObject? source)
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

        // ── 诊断与状态详情提示（严格分离，各司其职） ─────────────────

        // 提取非阻塞兼容备注（如有）
        private static string ExtractNoticeReason(RepairFileEntry? entry, string? details)
        {
            if (!string.IsNullOrWhiteSpace(details))
            {
                var lines = details.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                foreach (var rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (line.Contains("未完成／待确认原因：") || line.Contains("未完成/待确认原因："))
                    {
                        int colonIdx = line.IndexOf('：');
                        if (colonIdx >= 0 && colonIdx + 1 < line.Length)
                        {
                            string reason = line[(colonIdx + 1)..].Trim();
                            if (!string.IsNullOrEmpty(reason)) return reason;
                        }
                    }
                }
            }

            return ResourceService.GetString("RepairTip_CompletedDesc")
                ?? "已按修复规则成功修复并导出，原文件保持不变。";
        }

        // 专属于“诊断结果”列的提示框：仅展示文件诊断发现了什么问题
        private static string FormatDiagnosisTip(RepairFileEntry? entry, ProcessStatus status, string rawDetails)
        {
            if (entry == null) return string.Empty;

            string prefixDiag = ResourceService.GetString("RepairTip_DiagnosisPrefix") ?? "诊断：";
            string reasonPrefix = ResourceService.GetString("RepairTip_ReasonPrefix") ?? "原因：";

            var ar = entry.AnalysisResult;
            if (ar != null)
            {
                if (ar.IssueType == RepairIssueType.Perfect)
                {
                    return prefixDiag + (ResourceService.GetString("RepairTip_Perfect") ?? "检查正常，文件无需修复。");
                }
                if (ar.IssueType is RepairIssueType.NonApple or RepairIssueType.OtherDevice)
                {
                    return prefixDiag + (ResourceService.GetString("RepairTip_NonApple") ?? "非苹果或三星动态照片，跳过修复。");
                }
                if (ar.IssueType == RepairIssueType.Error || entry.IsDiagnosisError)
                {
                    return reasonPrefix + LocalizeErrorMessage(!string.IsNullOrWhiteSpace(rawDetails) ? rawDetails : ar.IssueDescription);
                }

                var reasons = new List<string>();
                if (ar.NeedsImageOrientationRepair && ar.RotationAngle != 0)
                    reasons.Add(string.Format(ResourceService.GetString("RepairTip_Rotation") ?? "照片方向包含 {0}° 旋转", ar.RotationAngle));
                if (ar.HasThumbnail)
                    reasons.Add(ResourceService.GetString("RepairTip_Thumbnail") ?? "包含多余内嵌缩略图，可精简体积");
                if (ar.HasHeicOrientationConflict)
                    reasons.Add(ResourceService.GetString("RepairTip_Conflict") ?? "HEIF 方向信息存在冲突");
                if (ar.VideoRotationAngle != 0)
                    reasons.Add(string.Format(ResourceService.GetString("RepairTip_VideoRotation") ?? "实况视频包含 {0}° 旋转", ar.VideoRotationAngle));
                if (ar.VideoTrackTransform == "flip_vertical")
                    reasons.Add(ResourceService.GetString("Tag_FlipVertical") ?? "视频上下翻转");
                else if (ar.VideoTrackTransform == "flip_horizontal")
                    reasons.Add(ResourceService.GetString("Tag_FlipHorizontal") ?? "视频左右翻转");
                else if (ar.NeedsEmbeddedVideoTransform && ar.VideoRotationAngle == 0)
                    reasons.Add(ResourceService.GetString("Tag_VideoOrientationMirror") ?? "视频镜像标签");

                if (reasons.Count > 0)
                {
                    string separator = prefixDiag.EndsWith(' ') ? "; " : "；";
                    string endPeriod = prefixDiag.EndsWith(' ') ? "." : "。";
                    return prefixDiag + string.Join(separator, reasons) + endPeriod;
                }

                return prefixDiag + (ResourceService.GetString("RepairTip_Perfect") ?? "检查正常，文件无需修复。");
            }

            if (entry.IsDiagnosisError || status == ProcessStatus.Failed)
            {
                return reasonPrefix + LocalizeErrorMessage(rawDetails);
            }

            return prefixDiag + (ResourceService.GetString("RepairTip_Perfect") ?? "检查正常，文件无需修复。");
        }

        // 专属于“状态”列的提示框：仅展示当前状态与执行结果（为什么隔离/为什么失败/处理结果等）
        private static string FormatStatusTip(RepairFileEntry? entry, ProcessStatus status, string rawDetails)
        {
            if (entry == null) return string.Empty;

            var lines = new List<string>();
            string statusPrefix = ResourceService.GetString("RepairTip_StatusPrefix") ?? "状态：";
            string reasonPrefix = ResourceService.GetString("RepairTip_ReasonPrefix") ?? "原因：";
            string outcomePrefix = ResourceService.GetString("RepairTip_OutcomePrefix") ?? "结果：";

            // 1. 已取消
            if (entry.IsCancelled)
            {
                lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_Cancelled") ?? "已取消。"));
                lines.Add(reasonPrefix + (ResourceService.GetString("RepairTip_CancelledDesc") ?? "用户已手动停止或取消修复任务。"));
                return string.Join(Environment.NewLine, lines);
            }

            // 2. 正在修复中
            if (status == ProcessStatus.Processing)
            {
                lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_Processing") ?? "正在修复中..."));
                return string.Join(Environment.NewLine, lines);
            }

            // 3. 修复完成（含兼容说明）
            if (status == ProcessStatus.Warning || entry.ExecutionStatus is "warning")
            {
                lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_Completed") ?? "修复完成。"));
                lines.Add(outcomePrefix + ExtractNoticeReason(entry, rawDetails));
                return string.Join(Environment.NewLine, lines);
            }

            // 4. 修复失败（明确指出为什么失败）
            if (status == ProcessStatus.Failed || entry.ExecutionStatus == "failed" || entry.IsDiagnosisError)
            {
                lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_Failed") ?? "修复失败。"));
                string errorMsg = LocalizeErrorMessage(rawDetails);
                lines.Add(reasonPrefix + errorMsg);
                return string.Join(Environment.NewLine, lines);
            }

            // 5. 修复完成
            if (entry.ExecutionStatus == "success" || (status == ProcessStatus.Success && entry.NeedsRepair))
            {
                lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_Completed") ?? "修复完成。"));
                lines.Add(outcomePrefix + (ResourceService.GetString("RepairTip_CompletedDesc") ?? "已按修复规则成功修复并导出，原文件保持不变。"));
                return string.Join(Environment.NewLine, lines);
            }

            // 6. 无需修复
            if (entry.ExecutionStatus is "healthy" or "not_needed" || !entry.NeedsRepair || entry.AnalysisResult?.IssueType == RepairIssueType.Perfect)
            {
                lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_NoRepairNeeded") ?? "无需修复。"));
                lines.Add(outcomePrefix + (ResourceService.GetString("RepairTip_NoRepairNeededDesc") ?? "文件检查正常，不需要执行修复。"));
                return string.Join(Environment.NewLine, lines);
            }

            // 7. 已跳过
            if (entry.ExecutionStatus == "skipped")
            {
                lines.Add(statusPrefix + (ResourceService.GetString("RepairTip_Status_Skipped") ?? "已跳过，原文件保持不变。"));
                return string.Join(Environment.NewLine, lines);
            }

            // 8. 等待修复
            if (entry.NeedsRepair && status == ProcessStatus.Pending)
            {
                lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_Waiting") ?? "等待修复。"));
                lines.Add(outcomePrefix + (ResourceService.GetString("RepairTip_WaitingDesc") ?? "点击“开始修复”后将按设定的规则进行修复。"));
                return string.Join(Environment.NewLine, lines);
            }

            // 默认回退
            lines.Add(statusPrefix + (ResourceService.GetString("Repair_Status_Waiting") ?? "等待修复。"));
            return string.Join(Environment.NewLine, lines);
        }

        private static string LocalizeErrorMessage(string? error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return ResourceService.GetString("RepairTip_Error") ?? "文件读取或结构校验失败，无法安全修复。";

            if (error.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Sharing violation", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("占用", StringComparison.OrdinalIgnoreCase))
            {
                return ResourceService.GetString("RepairTip_FileInUse") ?? "文件正被其他程序占用，请关闭相关程序后重试。";
            }
            if (error.Contains("Access to the path", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("拒绝访问", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("权限", StringComparison.OrdinalIgnoreCase))
            {
                return ResourceService.GetString("RepairTip_AccessDenied") ?? "访问被拒绝，请检查文件读写权限。";
            }
            if (error.Contains("space on the disk", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("空间不足", StringComparison.OrdinalIgnoreCase))
            {
                return ResourceService.GetString("RepairTip_DiskFull") ?? "磁盘空间不足，无法保存修复后的文件。";
            }
            if (error.Contains("FileNotFound", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("Could not find file", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("未找到", StringComparison.OrdinalIgnoreCase))
            {
                return ResourceService.GetString("RepairTip_FileNotFound") ?? "未找到源文件，请确认文件是否存在。";
            }

            return ResourceService.GetString("RepairTip_Error") ?? "文件读取或结构校验失败，无法安全修复。";
        }

        private static (string? prefix, string content) SplitLabelAndContent(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return (null, line);

            // 优先匹配中文全角冒号 "："
            int zhIndex = line.IndexOf('：');
            if (zhIndex > 0 && zhIndex <= 10)
            {
                return (line.Substring(0, zhIndex + 1), line.Substring(zhIndex + 1).TrimStart());
            }

            // 匹配英文冒号加空格 ": "
            int enIndex = line.IndexOf(": ", StringComparison.Ordinal);
            if (enIndex > 0 && enIndex <= 15)
            {
                return (line.Substring(0, enIndex + 2), line.Substring(enIndex + 2).TrimStart());
            }

            return (null, line);
        }

        private void SetErrorDetailContent(string tipText)
        {
            ErrorDetailPanel.Children.Clear();
            if (string.IsNullOrWhiteSpace(tipText)) return;

            var lines = tipText.Split(["\r\n", "\r", "\n"], StringSplitOptions.RemoveEmptyEntries);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int rowIndex = 0;
            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line)) continue;

                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var (prefix, content) = SplitLabelAndContent(line);

                if (!string.IsNullOrEmpty(prefix))
                {
                    var lbl = new TextBlock
                    {
                        Text = prefix,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 2, 4, 2)
                    };
                    var val = new TextBlock
                    {
                        Text = content,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 2, 0, 2)
                    };
                    Grid.SetRow(lbl, rowIndex);
                    Grid.SetColumn(lbl, 0);
                    Grid.SetRow(val, rowIndex);
                    Grid.SetColumn(val, 1);
                    grid.Children.Add(lbl);
                    grid.Children.Add(val);
                }
                else
                {
                    var tb = new TextBlock
                    {
                        Text = line,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 2, 0, 2)
                    };
                    Grid.SetRow(tb, rowIndex);
                    Grid.SetColumn(tb, 0);
                    Grid.SetColumnSpan(tb, 2);
                    grid.Children.Add(tb);
                }

                rowIndex++;
            }

            ErrorDetailPanel.Children.Add(grid);
        }
    }
}
