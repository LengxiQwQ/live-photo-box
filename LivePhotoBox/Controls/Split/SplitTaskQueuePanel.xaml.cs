using LivePhotoBox.Collections;
using LivePhotoBox.Controls;
using LivePhotoBox.Helpers;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace LivePhotoBox.Controls.Split
{
    /// <summary>
    /// 任务或诊断条目状态文本被点击时的详情请求参数。
    /// </summary>
    public sealed class SplitStatusDetailRequestedEventArgs : EventArgs
    {
        public SplitStatusDetailRequestedEventArgs(FrameworkElement target, string summary, bool isDiagnostic)
        {
            Target = target;
            Summary = summary;
            IsDiagnostic = isDiagnostic;
        }

        public FrameworkElement Target { get; }
        public string Summary { get; }
        public bool IsDiagnostic { get; }
    }

    /// <summary>
    /// 拆分页右侧任务队列面板：承载搜索、排序、筛选、动态列宽测量、任务/诊断列表、回到顶部悬浮按钮及拖拽追加导入。
    /// </summary>
    public sealed partial class SplitTaskQueuePanel : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(SplitViewModel),
                typeof(SplitTaskQueuePanel),
                new PropertyMetadata(null, OnViewModelChanged));

        public SplitViewModel? ViewModel
        {
            get => (SplitViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        /// <summary>点击任务或诊断行状态文本时触发，由父页面弹出 ErrorDetailTeachingTip。</summary>
        public event EventHandler<SplitStatusDetailRequestedEventArgs>? StatusDetailRequested;

        /// <summary>折叠/展开诊断面板时请求父页面收起当前打开的错误详情提示。</summary>
        public event EventHandler? DismissStatusDetailRequested;

        /// <summary>点击缩略图或右键预览菜单时触发，由父页面协调 Lightbox 全屏预览。</summary>
        public event EventHandler<SplitTask>? TaskPreviewRequested;

        /// <summary>列宽最小内容测量更新后触发，通知父页面更新右侧分栏 MinWidth。</summary>
        public event EventHandler<double>? MinimumSurfaceWidthChanged;

        /// <summary>供父页面 TaskListAutoScroller 与 ScanResultsPresenter 挂载的任务列表控件。</summary>
        public ListView TaskListView => SplitTaskListView;

        /// <summary>供父页面 ScanResultsPresenter 等待布局完成的诊断列表控件。</summary>
        public ListView DiagnosticListView => SplitDiagnosticListView;

        /// <summary>回到顶部悬浮按钮控件引用。</summary>
        public Button ScrollToTopButtonControl => ScrollToTopButton;

        /// <summary>当前在任务队列中选中的任务。</summary>
        public SplitTask? SelectedTask => SplitTaskListView.SelectedItem as SplitTask;

        private ScrollToTopButtonHelper? _scrollToTopHelper;
        private SplitViewModel? _attachedViewModel;
        private bool _dragEventsHooked;

        // 队列列宽的内容测量缓存。数据变化时重新测量，拖动时只做数值分配。
        private readonly Dictionary<(string Text, double Size, bool Bold), double> _queueTextWidths = [];
        private readonly HashSet<SplitTask> _observedQueueTasks = [];
        private bool _taskQueueMinimumRefreshPending;
        private int _taskQueueMeasurementVersion;
        private bool _taskQueueAllowMinimumShrink;
        private bool _taskQueueFinalLayoutRefreshPending;
        private double _taskQueueSizeMinimum = 76;
        private double _taskQueueStatusMinimum = 92;
        private double _taskQueueActionsMinimum = 72;

        // ── 拖拽状态 ──
        private bool _isDropAllFolders;
        private bool _dropHasFiles;

        public SplitTaskQueuePanel()
        {
            InitializeComponent();
            Loaded += SplitTaskQueuePanel_Loaded;
            Unloaded += SplitTaskQueuePanel_Unloaded;
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is SplitTaskQueuePanel control)
            {
                control.Bindings.Update();
                control.SyncMeasurementSubscription();
            }
        }

        public void FocusSearchBox() => QueueSearchBox.Focus(FocusState.Programmatic);

        public void FocusTaskList() => SplitTaskListView.Focus(FocusState.Programmatic);

        public bool TryNavigateTask(Windows.System.VirtualKey key)
        {
            if (ViewModel is not { } vm || vm.DisplayTasks.Count == 0)
                return false;

            int currentIndex = SplitTaskListView.SelectedIndex;
            int nextIndex = currentIndex < 0
                ? 0
                : key == Windows.System.VirtualKey.Up
                    ? Math.Max(0, currentIndex - 1)
                    : Math.Min(vm.DisplayTasks.Count - 1, currentIndex + 1);

            SplitTaskListView.SelectedIndex = nextIndex;
            SplitTaskListView.ScrollIntoView(vm.DisplayTasks[nextIndex]);
            return true;
        }

        public void InvalidateColumnMeasurements()
        {
            _taskQueueMeasurementVersion++;
        }

        private void SplitTaskQueuePanel_Loaded(object sender, RoutedEventArgs e)
        {
            _scrollToTopHelper ??= new ScrollToTopButtonHelper(SplitTaskListView, ScrollToTopButton);
            _scrollToTopHelper.Attach();

            AttachDragEvents();
            SyncMeasurementSubscription();
        }

        private void SplitTaskQueuePanel_Unloaded(object sender, RoutedEventArgs e)
        {
            _scrollToTopHelper?.Detach();
            DetachDragEvents();
            DetachTaskQueueMeasurements();
        }

        // ── 动态列宽测量与布局刷新 ──────────────────────────────────

        // 队列表面变化时统一更新表头和所有虚拟化行的比例列宽。
        private void TaskListSurface_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateTaskQueueColumnsForSurfaceWidth(e.NewSize.Width);
            ScheduleFinalLayoutRefresh();
        }

        private void UpdateTaskQueueColumnsForSurfaceWidth(double surfaceWidth)
        {
            if (Resources["TaskQueueColumns"] is TaskQueueColumnLayout layout)
            {
                double borderWidth = SplitTaskListSurface.BorderThickness.Left
                    + SplitTaskListSurface.BorderThickness.Right;
                layout.UpdateProportional(
                    Math.Max(0, surfaceWidth - borderWidth),
                    _taskQueueSizeMinimum,
                    _taskQueueStatusMinimum,
                    _taskQueueActionsMinimum);
            }
        }

        // 等当前布局周期结束后，以最终宽度刷新可见文件名；启动、最大化和还原都走这里。
        public void ScheduleFinalLayoutRefresh()
        {
            if (_taskQueueFinalLayoutRefreshPending || !IsLoaded) return;
            _taskQueueFinalLayoutRefreshPending = true;
            SplitTaskListSurface.LayoutUpdated += TaskListSurface_FinalLayoutUpdated;
        }

        private void TaskListSurface_FinalLayoutUpdated(object? sender, object e)
        {
            SplitTaskListSurface.LayoutUpdated -= TaskListSurface_FinalLayoutUpdated;
            _taskQueueFinalLayoutRefreshPending = false;
            if (!IsLoaded) return;

            UpdateTaskQueueColumnsForSurfaceWidth(SplitTaskListSurface.ActualWidth);
            AdaptiveFileName.RefreshDescendants(SplitTaskListView);
            AdaptiveFileName.RefreshDescendants(SplitDiagnosticListView);
        }

        private void SyncMeasurementSubscription()
        {
            if (!IsLoaded || ViewModel is not { } vm)
            {
                DetachTaskQueueMeasurements();
                return;
            }

            if (ReferenceEquals(_attachedViewModel, vm))
                return;

            DetachTaskQueueMeasurements();
            _attachedViewModel = vm;
            vm.Tasks.CollectionChanged += OnTaskQueueCollectionChanged;
            foreach (SplitTask task in vm.Tasks)
                ObserveTaskQueueItem(task);
            ScheduleColumnMinimumRefresh(allowShrink: true);
        }

        private void DetachTaskQueueMeasurements()
        {
            if (_attachedViewModel != null)
            {
                _attachedViewModel.Tasks.CollectionChanged -= OnTaskQueueCollectionChanged;
                _attachedViewModel = null;
            }

            foreach (SplitTask task in _observedQueueTasks)
                task.PropertyChanged -= OnTaskQueueItemPropertyChanged;
            _observedQueueTasks.Clear();
            _taskQueueMinimumRefreshPending = false;
            _taskQueueAllowMinimumShrink = false;
            if (_taskQueueFinalLayoutRefreshPending)
            {
                SplitTaskListSurface.LayoutUpdated -= TaskListSurface_FinalLayoutUpdated;
                _taskQueueFinalLayoutRefreshPending = false;
            }
        }

        private void OnTaskQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (ViewModel is not { } vm) return;

            if (e.OldItems != null)
            {
                foreach (SplitTask task in e.OldItems.OfType<SplitTask>())
                    StopObservingTaskQueueItem(task);
            }

            if (e.NewItems != null)
            {
                foreach (SplitTask task in e.NewItems.OfType<SplitTask>())
                    ObserveTaskQueueItem(task);
            }

            bool removed = e.OldItems?.Count > 0;
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                var current = vm.Tasks.ToHashSet();
                foreach (var task in _observedQueueTasks.Where(t => !current.Contains(t)).ToArray())
                {
                    StopObservingTaskQueueItem(task);
                    removed = true;
                }
                foreach (var task in current) ObserveTaskQueueItem(task);
            }

            ScheduleColumnMinimumRefresh(allowShrink: removed && !vm.IsScanning);
        }

        private void ObserveTaskQueueItem(SplitTask task)
        {
            if (_observedQueueTasks.Add(task))
                task.PropertyChanged += OnTaskQueueItemPropertyChanged;
        }

        private void StopObservingTaskQueueItem(SplitTask task)
        {
            if (_observedQueueTasks.Remove(task))
                task.PropertyChanged -= OnTaskQueueItemPropertyChanged;
        }

        private void OnTaskQueueItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(SplitTask.FileSize)
                or nameof(SplitTask.ProgressText)
                or nameof(SplitTask.Status)
                or nameof(SplitTask.Details)
                or nameof(SplitTask.DisplayStatusText))
            {
                ScheduleColumnMinimumRefresh(allowShrink: false);
            }
        }

        public void ScheduleColumnMinimumRefresh(bool allowShrink)
        {
            _taskQueueAllowMinimumShrink |= allowShrink;
            if (ViewModel is not { } vm || vm.IsScanning) return;
            if (_taskQueueMinimumRefreshPending) return;

            _taskQueueMinimumRefreshPending = true;
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                bool canShrink = _taskQueueAllowMinimumShrink;
                _taskQueueMinimumRefreshPending = false;
                _taskQueueAllowMinimumShrink = false;
                if (!IsLoaded || ViewModel is not { } currentVm || currentVm.IsScanning) return;
                _ = RefreshColumnMinimumsSafelyAsync(canShrink);
            }))
            {
                _taskQueueMinimumRefreshPending = false;
                _taskQueueAllowMinimumShrink = false;
            }
        }

        private async Task RefreshColumnMinimumsSafelyAsync(bool allowShrink)
        {
            try { await RefreshColumnMinimumsAsync(allowShrink, default); }
            catch (OperationCanceledException) { }
            catch (Exception error) { LogService.Split($"Column measurement failed: {error}", LogLevel.Warning, error); }
        }

        public async Task RefreshColumnMinimumsAsync(bool allowShrink, CancellationToken token)
        {
            if (!IsLoaded || ViewModel is not { } vm) return;
            if (Resources["TaskQueueColumns"] is not TaskQueueColumnLayout layout) return;
            int version = ++_taskQueueMeasurementVersion;
            const double textSafety = 4;
            double sizeMinimum = MeasureText(QueueSizeHeader) + textSafety;
            double statusMinimum = MeasureText(QueueStatusHeader) + textSafety;
            var sizeTexts = vm.Tasks.Select(task => task.FileSize)
                .Concat(vm.ScanDiagnostics.Select(row => row.DisplayFileSize)).Distinct(StringComparer.Ordinal);
            var statusTexts = vm.Tasks.Select(task => task.DisplayStatusText)
                .Concat(vm.ScanDiagnostics.Select(row => row.DisplayStatusText)).Distinct(StringComparer.Ordinal);
            var measures = sizeTexts.Select(text => (Text: text, Status: false))
                .Concat(statusTexts.Select(text => (Text: text, Status: true))).ToArray();
            await UiBatchProcessor.RunAsync(measures.Length, index =>
            {
                if (!IsLoaded || version != _taskQueueMeasurementVersion) throw new OperationCanceledException();
                var measure = measures[index];
                double width = MeasureQueueText(measure.Text, 11, measure.Status) + textSafety;
                if (measure.Status) statusMinimum = Math.Max(statusMinimum, 8 + 6 + width);
                else sizeMinimum = Math.Max(sizeMinimum, width);
            }, action => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => action()), token);
            if (!IsLoaded || version != _taskQueueMeasurementVersion) return;
            double actionsMinimum = Math.Max(72, MeasureText(QueueActionsHeader) + textSafety);
            if (allowShrink)
            {
                _taskQueueSizeMinimum = sizeMinimum;
                _taskQueueStatusMinimum = statusMinimum;
                _taskQueueActionsMinimum = actionsMinimum;
            }
            else
            {
                _taskQueueSizeMinimum = Math.Max(_taskQueueSizeMinimum, sizeMinimum);
                _taskQueueStatusMinimum = Math.Max(_taskQueueStatusMinimum, statusMinimum);
                _taskQueueActionsMinimum = Math.Max(_taskQueueActionsMinimum, actionsMinimum);
            }

            double borderWidth = SplitTaskListSurface.BorderThickness.Left
                + SplitTaskListSurface.BorderThickness.Right;
            UpdateTaskQueueColumnsForSurfaceWidth(SplitTaskListSurface.ActualWidth);

            MinimumSurfaceWidthChanged?.Invoke(this, Math.Ceiling(layout.MinimumSurfaceWidth + borderWidth));
        }

        private double MeasureQueueText(string text, double fontSize, bool semiBold)
        {
            var key = (text, fontSize, semiBold);
            if (_queueTextWidths.TryGetValue(key, out double width)) return width;
            width = MeasureText(text, fontSize, semiBold);
            if (_queueTextWidths.Count < 8192) _queueTextWidths[key] = width;
            return width;
        }

        private static double MeasureText(TextBlock textBlock)
        {
            if (string.IsNullOrEmpty(textBlock.Text)) return 0;
            var probe = new TextBlock
            {
                Text = textBlock.Text,
                FontSize = textBlock.FontSize > 0 && double.IsFinite(textBlock.FontSize)
                    ? textBlock.FontSize
                    : 14,
                FontWeight = textBlock.FontWeight,
                FontFamily = textBlock.FontFamily,
                TextWrapping = TextWrapping.NoWrap
            };
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width;
        }

        private static double MeasureText(string? text, double fontSize, bool semiBold)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            var probe = new TextBlock
            {
                Text = text,
                FontSize = fontSize > 0 && double.IsFinite(fontSize) ? fontSize : 14,
                FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal,
                TextWrapping = TextWrapping.NoWrap
            };
            probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            return probe.DesiredSize.Width;
        }

        // ── 排序与筛选 ──────────────────────────────────

        // 排序下拉框：自适应宽度
        private void QueueSortCombo_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is ComboBox comboBox)
            {
                comboBox.Loaded -= QueueSortCombo_Loaded;
                ComboBoxHelper.AutoFitWidth(comboBox);
                ScheduleColumnMinimumRefresh(allowShrink: true);
            }
        }

        // 队列筛选菜单：点击设置过滤状态
        private void QueueFilter_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuFlyoutItem { Tag: string tag } || ViewModel is not { } vm) return;
            if (tag == "Issues")
            {
                vm.ViewProblematicItems();
                return;
            }
            vm.FilterIssuesOnly = false;
            vm.FilterStatus = tag switch
            {
                "Pending" => ProcessStatus.Pending,
                "Success" => ProcessStatus.Success,
                "Warning" => ProcessStatus.Warning,
                "Failed" => ProcessStatus.Failed,
                _ => null
            };
        }

        private static FontIcon CreateCheckIcon() => new() { Glyph = "\uE915", FontSize = 6 };

        // 展开筛选菜单时：同步选中状态（✓ 图标）+ 统一宽度边距
        private void QueueFilterFlyout_Opening(object sender, object e)
        {
            if (sender is not MenuFlyout flyout || ViewModel is not { } vm) return;

            double maxTextWidth = 0;
            var measureTb = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.NoWrap };
            foreach (var item in flyout.Items)
            {
                if (item is not MenuFlyoutItem mi) continue;
                measureTb.Text = mi.Text;
                measureTb.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                maxTextWidth = Math.Max(maxTextWidth, measureTb.DesiredSize.Width);
            }

            var currentStatus = vm.FilterStatus;
            foreach (var item in flyout.Items)
            {
                if (item is not MenuFlyoutItem mi || mi.Tag is not string tag) continue;
                mi.MinWidth = maxTextWidth + 76;
                mi.Padding = new Thickness(14, 10, 14, 10);
                mi.MinHeight = 40;

                if (tag == "Issues")
                {
                    mi.Icon = vm.FilterIssuesOnly ? CreateCheckIcon() : null;
                }
                else
                {
                    var itemStatus = tag switch
                    {
                        "Pending" => (ProcessStatus?)ProcessStatus.Pending,
                        "Success" => (ProcessStatus?)ProcessStatus.Success,
                        "Warning" => (ProcessStatus?)ProcessStatus.Warning,
                        "Failed" => (ProcessStatus?)ProcessStatus.Failed,
                        _ => null
                    };
                    mi.Icon = !vm.FilterIssuesOnly && itemStatus == currentStatus ? CreateCheckIcon() : null;
                }
            }
        }

        // ── 任务项交互与诊断面板 ──────────────────────────────────

        // 文件操作按钮点击：在资源管理器中打开文件所在位置
        private void FileGroupButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;
            try { FilePickerService.RevealInExplorer(path); }
            catch (Exception ex) { LogService.Debug($"SplitPage reveal in explorer failed: {ex.Message}", LogSource.UI); }
        }

        // 删除按钮：从队列移除当前任务
        private void DeleteTask_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm) return;
            if (sender is Button { Tag: SplitTask task })
            {
                vm.RemoveTask(task);
                return;
            }
            // "⋮" 菜单里的删除项：菜单继承所在行任务的数据上下文
            if (sender is MenuFlyoutItem { DataContext: SplitTask menuTask })
                vm.RemoveTask(menuTask);
        }

        // Flyout: 打开输出文件夹（仅任务成功完成后可用，等待/处理中/失败为灰色不可点）
        private void Flyout_OpenOutputFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuFlyoutItem { DataContext: SplitTask task } || ViewModel is not { } vm) return;
            if (task.Status is not (ProcessStatus.Success or ProcessStatus.Warning)) return;
            if (!string.IsNullOrWhiteSpace(task.OutputImagePath) && File.Exists(task.OutputImagePath))
            {
                FilePickerService.RevealInExplorer(task.OutputImagePath);
                return;
            }
            if (vm.OpenSplitOutputFolderCommand.CanExecute(null))
                vm.OpenSplitOutputFolderCommand.Execute(null);
        }

        // Flyout: 定位当前输入文件。
        private void Flyout_OpenInputFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem { DataContext: SplitTask task }
                && !string.IsNullOrWhiteSpace(task.SourcePath)
                && File.Exists(task.SourcePath))
            {
                FilePickerService.RevealInExplorer(task.SourcePath);
                return;
            }
            if (ViewModel is { } vm && vm.OpenSplitInputFolderCommand.CanExecute(null))
                vm.OpenSplitInputFolderCommand.Execute(null);
        }

        // Flyout: 全屏预览
        private void Flyout_Preview_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as MenuFlyoutItem)?.DataContext is not SplitTask task) return;
            TaskPreviewRequested?.Invoke(this, task);
        }

        // 缩略图按钮点击：在 Lightbox 中全屏预览文件
        private void ThumbnailButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: SplitTask task }) return;
            TaskPreviewRequested?.Invoke(this, task);
        }

        private void DiagnosticToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (SplitDiagnosticListView is null || DiagnosticToggleIcon is null) return;
            DismissStatusDetailRequested?.Invoke(this, EventArgs.Empty);
            bool expanded = DiagnosticToggleButton.IsChecked == true;
            SplitDiagnosticListView.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            DiagnosticToggleIcon.Glyph = expanded ? "\uE70E" : "\uE70D";
            DiagnosticToggleText.Text = ResourceService.GetString(expanded ? "ScanDiagnostic_Collapse" : "ScanDiagnostic_Expand");
            AutomationProperties.SetName(DiagnosticToggleButton, DiagnosticToggleText.Text);
            AdaptiveFileName.RefreshDescendants(SplitDiagnosticListView);
        }

        private async void DiagnosticRow_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: ScanDiagnosticDisplayItem item })
                await item.LoadThumbnailAsync(DispatcherQueue);
        }

        // 点击状态文本显示错误详情 TeachingTip
        private void StatusTextBlock_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element) return;
            string summary;
            if (element.DataContext is ScanDiagnosticDisplayItem diagnostic)
                summary = diagnostic.OutcomeSummary;
            else if (element.DataContext is SplitTask task)
            {
                if (string.IsNullOrWhiteSpace(task.OutcomeSummary) &&
                    (task.Status != ProcessStatus.Failed || string.IsNullOrWhiteSpace(task.Details))) return;
                summary = string.IsNullOrWhiteSpace(task.OutcomeSummary) ? task.Details : task.OutcomeSummary;
            }
            else return;

            e.Handled = true;
            StatusDetailRequested?.Invoke(
                this,
                new SplitStatusDetailRequestedEventArgs(element, summary, element.DataContext is ScanDiagnosticDisplayItem));
        }

        // ── 右侧任务队列拖拽（文件夹→追加扫描，文件→追加导入） ──

        private void AttachDragEvents()
        {
            if (_dragEventsHooked) return;
            SplitTaskListSurface.DragEnter += TaskList_DragEnter;
            SplitTaskListSurface.DragOver += TaskList_DragOver;
            SplitTaskListSurface.DragLeave += TaskList_DragLeave;
            SplitTaskListSurface.Drop += TaskList_Drop;
            _dragEventsHooked = true;
        }

        private void DetachDragEvents()
        {
            if (!_dragEventsHooked) return;
            SplitTaskListSurface.DragEnter -= TaskList_DragEnter;
            SplitTaskListSurface.DragOver -= TaskList_DragOver;
            SplitTaskListSurface.DragLeave -= TaskList_DragLeave;
            SplitTaskListSurface.Drop -= TaskList_Drop;
            _dragEventsHooked = false;
        }

        /// <summary>拖入时异步检测内容类型</summary>
        private async void TaskList_DragEnter(object sender, DragEventArgs e)
        {
            _isDropAllFolders = false;
            _dropHasFiles = false;
            if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                var deferral = e.GetDeferral();
                try
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    _isDropAllFolders = items.Count > 0
                        && items.All(i => i is StorageFolder);
                    _dropHasFiles = items.Any(i => i is StorageFile);
                }
                catch { _isDropAllFolders = false; _dropHasFiles = false; }
                finally { deferral.Complete(); }
            }
        }

        private void TaskList_DragOver(object sender, DragEventArgs e)
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;

            if (_isDropAllFolders || _dropHasFiles)
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
                e.DragUIOverride.IsGlyphVisible = true;
                e.DragUIOverride.IsCaptionVisible = false;
                DragOverlay.Visibility = Visibility.Visible;
                EmptyQueueHint.Visibility = Visibility.Collapsed;
                DragOverlay.Text = _isDropAllFolders && !_dropHasFiles
                    ? ResourceService.GetString("SplitPage_DropFolderToAppend")
                    : ResourceService.GetString("SplitPage_DropFileToAppend");
            }

            e.Handled = true;
        }

        private void TaskList_DragLeave(object sender, DragEventArgs e)
        {
            DragOverlay.Visibility = Visibility.Collapsed;
            EmptyQueueHint.ClearValue(UIElement.VisibilityProperty);
            Bindings.Update();
            _isDropAllFolders = false;
            _dropHasFiles = false;
            e.Handled = true;
        }

        /// <summary>拖拽释放：文件夹→追加扫描，文件→追加配对</summary>
        private async void TaskList_Drop(object sender, DragEventArgs e)
        {
            if (ViewModel is not { } vm) return;
            try
            {
                DragOverlay.Visibility = Visibility.Collapsed;
                EmptyQueueHint.ClearValue(UIElement.VisibilityProperty);
                Bindings.Update();

                if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                    return;

                var items = await e.DataView.GetStorageItemsAsync();
                if (items.Count == 0) return;

                var folders = items.OfType<StorageFolder>().ToList();
                var files = items.OfType<StorageFile>().ToList();
                bool wasEmpty = vm.Tasks.Count == 0;

                await vm.ImportStorageItemsAsync(
                    folders.Select(f => f.Path).ToArray(), files.Select(f => f.Path).ToArray());

                if (wasEmpty && vm.Tasks.Count > 0)
                {
                    string? sourceDirectory = folders.FirstOrDefault()?.Path;
                    if (string.IsNullOrEmpty(sourceDirectory) && files.Count > 0)
                        sourceDirectory = Path.GetDirectoryName(files[0].Path);
                    if (!string.IsNullOrEmpty(sourceDirectory))
                    {
                        vm.OutputDirectory = Path.Combine(
                            sourceDirectory,
                            ResourceService.GetString("OutputDir_SplitPhotos"));
                    }
                }
            }
            catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
            {
                vm.ReportImportFailure(ex);
            }
        }
    }
}
