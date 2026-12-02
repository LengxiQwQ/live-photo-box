/*
 * MergeTaskQueuePanel.xaml.cs
 *
 * 实况照片合成页右侧任务队列与扫描诊断面板。
 * 负责队列搜索/排序/筛选、自适应列宽测量与比例分配、拖拽追加导入、行操作菜单及诊断列表展开。
 */

using LivePhotoBox.Collections;
using LivePhotoBox.Helpers;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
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

namespace LivePhotoBox.Controls.Merge
{
    public sealed class MergeStatusDetailRequestedEventArgs : EventArgs
    {
        public MergeStatusDetailRequestedEventArgs(FrameworkElement target, string summary, bool isDiagnostic)
        {
            Target = target;
            Summary = summary;
            IsDiagnostic = isDiagnostic;
        }

        public FrameworkElement Target { get; }
        public string Summary { get; }
        public bool IsDiagnostic { get; }
    }

    public sealed partial class MergeTaskQueuePanel : UserControl
    {
        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(MergeViewModel),
                typeof(MergeTaskQueuePanel),
                new PropertyMetadata(null, OnViewModelChanged));

        public MergeViewModel? ViewModel
        {
            get => (MergeViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        // 队列列宽的内容测量缓存。数据变化时重新测量，拖动时只做数值分配。
        private readonly Dictionary<(string Text, double Size, bool Bold), double> _queueTextWidths = [];
        private readonly HashSet<MergeTask> _observedQueueTasks = [];
        private MergeViewModel? _observedViewModel;
        private bool _taskQueueMinimumRefreshPending;
        private int _taskQueueMeasurementVersion;
        private bool _taskQueueAllowMinimumShrink;
        private bool _taskQueueFinalLayoutRefreshPending;
        private double _taskQueueSizeMinimum = 76;
        private double _taskQueueStatusMinimum = 92;
        private double _taskQueueActionsMinimum = 72;

        // 拖拽状态
        private bool _dragEventsAttached;
        private bool _isDropAllFolders;
        private bool _dropHasFiles;

        // 供父页面协调滚动、布局等待与快捷键的公开引用
        public ListView TaskListView => MergeTaskListView;
        public ListView DiagnosticListView => MergeDiagnosticListView;
        public Button ScrollToTopActionButton => ScrollToTopButton;
        public Grid EmptyQueueHintElement => EmptyQueueHint;

        public event EventHandler<double>? MinimumSurfaceWidthChanged;
        public event EventHandler<string>? PreviewImagePathRequested;
        public event EventHandler<MergeStatusDetailRequestedEventArgs>? StatusDetailRequested;
        public event Action? DismissErrorDetailRequested;

        public MergeTaskQueuePanel()
        {
            InitializeComponent();
            Loaded += MergeTaskQueuePanel_Loaded;
            Unloaded += MergeTaskQueuePanel_Unloaded;
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MergeTaskQueuePanel control)
            {
                control.OnViewModelChanged(e.NewValue as MergeViewModel);
                control.Bindings?.Update();
            }
        }

        private void OnViewModelChanged(MergeViewModel? newVm)
        {
            if (!IsLoaded) return;
            if (ReferenceEquals(_observedViewModel, newVm)) return;
            DetachTaskQueueMeasurements();
            AttachTaskQueueMeasurements(newVm);
        }

        public void FocusSearchBox()
        {
            QueueSearchBox.Focus(FocusState.Programmatic);
        }

        public void ScheduleColumnMinimumRefresh(bool allowShrink)
        {
            ScheduleTaskQueueMinimumRefresh(allowShrink);
        }

        public void ScheduleFinalLayoutRefresh()
        {
            ScheduleFinalTaskQueueLayoutRefresh();
        }

        public void InvalidateMeasurementVersion()
        {
            _taskQueueMeasurementVersion++;
        }

        public Task RefreshColumnMinimumsAsync(bool allowShrink, CancellationToken token)
        {
            return RefreshTaskQueueMinimumsAsync(allowShrink, token);
        }

        private void MergeTaskQueuePanel_Loaded(object sender, RoutedEventArgs e)
        {
            AttachDragEvents();
            AttachTaskQueueMeasurements(ViewModel);
        }

        private void MergeTaskQueuePanel_Unloaded(object sender, RoutedEventArgs e)
        {
            DetachDragEvents();
            DetachTaskQueueMeasurements();
        }

        // ── 自适应列宽测量与分配 ──────────────────────────────────

        // 队列表面变化时统一更新表头和所有虚拟化行的比例列宽。
        private void TaskListSurface_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateTaskQueueColumnsForSurfaceWidth(e.NewSize.Width);
            ScheduleFinalTaskQueueLayoutRefresh();
        }

        private void UpdateTaskQueueColumnsForSurfaceWidth(double surfaceWidth)
        {
            if (Resources["TaskQueueColumns"] is TaskQueueColumnLayout layout)
            {
                double borderWidth = MergeTaskListSurface.BorderThickness.Left
                    + MergeTaskListSurface.BorderThickness.Right;
                layout.UpdateProportional(
                    Math.Max(0, surfaceWidth - borderWidth),
                    _taskQueueSizeMinimum,
                    _taskQueueStatusMinimum,
                    _taskQueueActionsMinimum);
            }
        }

        // 等当前布局周期结束后，以最终宽度刷新可见文件名；启动、最大化和还原都走这里。
        private void ScheduleFinalTaskQueueLayoutRefresh()
        {
            if (_taskQueueFinalLayoutRefreshPending || !IsLoaded) return;
            _taskQueueFinalLayoutRefreshPending = true;
            MergeTaskListSurface.LayoutUpdated += TaskListSurface_FinalLayoutUpdated;
        }

        private void TaskListSurface_FinalLayoutUpdated(object? sender, object e)
        {
            MergeTaskListSurface.LayoutUpdated -= TaskListSurface_FinalLayoutUpdated;
            _taskQueueFinalLayoutRefreshPending = false;
            if (!IsLoaded) return;

            UpdateTaskQueueColumnsForSurfaceWidth(MergeTaskListSurface.ActualWidth);
            AdaptiveFileName.RefreshDescendants(MergeTaskListView);
            AdaptiveFileName.RefreshDescendants(MergeDiagnosticListView);
        }

        // 订阅当前队列项的内容变化；只在数据变化时重新测量，绝不在分隔条逐像素移动时测量。
        private void AttachTaskQueueMeasurements(MergeViewModel? vm)
        {
            if (vm is null || ReferenceEquals(_observedViewModel, vm)) return;
            _observedViewModel = vm;
            vm.Tasks.CollectionChanged += OnTaskQueueCollectionChanged;
            foreach (MergeTask task in vm.Tasks)
                ObserveTaskQueueItem(task);
            ScheduleTaskQueueMinimumRefresh(allowShrink: true);
        }

        private void DetachTaskQueueMeasurements()
        {
            if (_observedViewModel != null)
            {
                _observedViewModel.Tasks.CollectionChanged -= OnTaskQueueCollectionChanged;
                _observedViewModel = null;
            }

            foreach (MergeTask task in _observedQueueTasks)
                task.PropertyChanged -= OnTaskQueueItemPropertyChanged;
            _observedQueueTasks.Clear();
            _taskQueueMinimumRefreshPending = false;
            _taskQueueAllowMinimumShrink = false;
            if (_taskQueueFinalLayoutRefreshPending)
            {
                MergeTaskListSurface.LayoutUpdated -= TaskListSurface_FinalLayoutUpdated;
                _taskQueueFinalLayoutRefreshPending = false;
            }
        }

        private void OnTaskQueueCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (ViewModel is not { } vm) return;

            if (e.OldItems != null)
            {
                foreach (MergeTask task in e.OldItems.OfType<MergeTask>())
                    StopObservingTaskQueueItem(task);
            }

            if (e.NewItems != null)
            {
                foreach (MergeTask task in e.NewItems.OfType<MergeTask>())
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

            ScheduleTaskQueueMinimumRefresh(allowShrink: removed && !vm.IsScanning);
        }

        private void ObserveTaskQueueItem(MergeTask task)
        {
            if (_observedQueueTasks.Add(task))
                task.PropertyChanged += OnTaskQueueItemPropertyChanged;
        }

        private void StopObservingTaskQueueItem(MergeTask task)
        {
            if (_observedQueueTasks.Remove(task))
                task.PropertyChanged -= OnTaskQueueItemPropertyChanged;
        }

        private void OnTaskQueueItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(MergeTask.ImageSize)
                or nameof(MergeTask.VideoSize)
                or nameof(MergeTask.Status)
                or nameof(MergeTask.Details)
                or nameof(MergeTask.DisplayStatusText))
            {
                // 状态进度文案可能频繁变化，只允许最小宽度增长；删除/重置时才允许缩回。
                ScheduleTaskQueueMinimumRefresh(allowShrink: false);
            }
        }

        private void ScheduleTaskQueueMinimumRefresh(bool allowShrink)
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
                if (!IsLoaded || ViewModel is null || ViewModel.IsScanning) return;
                _ = RefreshTaskQueueMinimumsSafelyAsync(canShrink);
            }))
            {
                _taskQueueMinimumRefreshPending = false;
                _taskQueueAllowMinimumShrink = false;
            }
        }

        private async Task RefreshTaskQueueMinimumsSafelyAsync(bool allowShrink)
        {
            try { await RefreshTaskQueueMinimumsAsync(allowShrink, default); }
            catch (OperationCanceledException) { }
            catch (Exception error) { LogService.Merge($"Column measurement failed: {error}", LogLevel.Warning, error); }
        }

        private async Task RefreshTaskQueueMinimumsAsync(bool allowShrink, CancellationToken token)
        {
            if (!IsLoaded || ViewModel is not { } vm) return;
            if (Resources["TaskQueueColumns"] is not TaskQueueColumnLayout layout) return;
            int version = ++_taskQueueMeasurementVersion;
            const double textSafety = 4;
            double sizeMinimum = MeasureText(QueueSizeHeader) + textSafety;
            double statusMinimum = MeasureText(QueueStatusHeader) + textSafety;
            var sizeTexts = vm.Tasks.SelectMany(task => new[] { task.ImageSize, task.VideoSize })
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

            double borderWidth = MergeTaskListSurface.BorderThickness.Left
                + MergeTaskListSurface.BorderThickness.Right;
            UpdateTaskQueueColumnsForSurfaceWidth(MergeTaskListSurface.ActualWidth);
            MinimumSurfaceWidthChanged?.Invoke(this, layout.MinimumSurfaceWidth + borderWidth);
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

        // ════════════════════════════════════════════════════════════
        //  右侧队列拖拽（文件夹→追加扫描，文件→追加配对）
        // ════════════════════════════════════════════════════════════

        private void AttachDragEvents()
        {
            if (_dragEventsAttached) return;
            MergeTaskListSurface.DragEnter += TaskList_DragEnter;
            MergeTaskListSurface.DragOver += TaskList_DragOver;
            MergeTaskListSurface.DragLeave += TaskList_DragLeave;
            MergeTaskListSurface.Drop += TaskList_Drop;
            _dragEventsAttached = true;
        }

        private void DetachDragEvents()
        {
            if (!_dragEventsAttached) return;
            MergeTaskListSurface.DragEnter -= TaskList_DragEnter;
            MergeTaskListSurface.DragOver -= TaskList_DragOver;
            MergeTaskListSurface.DragLeave -= TaskList_DragLeave;
            MergeTaskListSurface.Drop -= TaskList_Drop;
            _dragEventsAttached = false;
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
                    ? ResourceService.GetString("MergePage_DropFolderToAppend")
                    : ResourceService.GetString("MergePage_DropFileToAppend");
            }

            e.Handled = true;
        }

        private void TaskList_DragLeave(object sender, DragEventArgs e)
        {
            DragOverlay.Visibility = Visibility.Collapsed;
            EmptyQueueHint.ClearValue(UIElement.VisibilityProperty);
            Bindings?.Update();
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
                Bindings?.Update();

                if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                    return;

                var items = await e.DataView.GetStorageItemsAsync();
                if (items.Count == 0) return;

                // 分离文件夹和文件
                var folders = items.OfType<StorageFolder>().ToList();
                var files = items.OfType<StorageFile>().ToList();
                bool wasEmpty = vm.Tasks.Count == 0;

                await vm.ImportStorageItemsAsync(
                    folders.Select(f => f.Path).ToArray(), files.Select(f => f.Path).ToArray());

                // 队列从空变为有内容时，文件夹和文件使用同一套默认输出目录规则。
                if (wasEmpty && vm.Tasks.Count > 0)
                {
                    string? sourceDirectory = folders.FirstOrDefault()?.Path;
                    if (string.IsNullOrEmpty(sourceDirectory) && files.Count > 0)
                        sourceDirectory = Path.GetDirectoryName(files[0].Path);
                    if (!string.IsNullOrEmpty(sourceDirectory))
                    {
                        vm.OutputDirectory = Path.Combine(
                            sourceDirectory,
                            ResourceService.GetString("OutputDir_LivePhotos"));
                    }
                }
            }
            catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
            {
                vm.ReportImportFailure(ex);
            }
        }

        // ── 队列头部：排序与筛选 ──────────────────────────────────

        // 排序下拉框：自适应宽度
        private void QueueSortCombo_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is ComboBox comboBox)
            {
                comboBox.Loaded -= QueueSortCombo_Loaded;
                ComboBoxHelper.AutoFitWidth(comboBox);
                ScheduleTaskQueueMinimumRefresh(allowShrink: true);
            }
        }

        // 队列筛选菜单：点击设置过滤状态
        private void QueueFilter_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm) return;
            if (sender is not MenuFlyoutItem { Tag: string tag }) return;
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
            if (ViewModel is not { } vm) return;
            if (sender is not MenuFlyout flyout) return;

            // 测量所有文本计算统一最小宽度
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

        // ── 列表项交互 ──────────────────────────────────

        // 文件组操作按钮点击：在资源管理器中打开文件组路径
        private void FileGroupButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;
            try { FilePickerService.RevealInExplorer(path); }
            catch (Exception ex) { LogService.Debug($"MergePage reveal in explorer failed: {ex.Message}", LogSource.UI); }
        }

        // 删除按钮：从队列移除当前任务
        private void DeleteTask_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm) return;
            if (sender is Button { Tag: MergeTask task })
            {
                vm.RemoveTask(task);
                return;
            }
            // "⋮" 菜单里的删除项：菜单继承所在行任务的数据上下文
            if (sender is MenuFlyoutItem { DataContext: MergeTask menuTask })
                vm.RemoveTask(menuTask);
        }

        // Flyout: 打开输出文件夹（仅任务成功完成后可用，等待/处理中/失败为灰色不可点）
        private void Flyout_OpenOutputFolder_Click(object sender, RoutedEventArgs e)
        {
            if (ViewModel is not { } vm) return;
            if (sender is not MenuFlyoutItem { DataContext: MergeTask task }) return;
            if (task.Status is not (ProcessStatus.Success or ProcessStatus.Warning)) return;
            if (!string.IsNullOrWhiteSpace(task.OutputPath) && File.Exists(task.OutputPath))
            {
                FilePickerService.RevealInExplorer(task.OutputPath);
                return;
            }
            if (vm.OpenMergeOutputFolderCommand.CanExecute(null))
                vm.OpenMergeOutputFolderCommand.Execute(null);
        }

        // Flyout: 定位输入图片（图片 + 视频成对时优先选择图片）。
        private void Flyout_OpenInputFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuFlyoutItem { DataContext: MergeTask task }
                && !string.IsNullOrWhiteSpace(task.ImagePath)
                && File.Exists(task.ImagePath))
            {
                FilePickerService.RevealInExplorer(task.ImagePath);
                return;
            }
            if (ViewModel?.OpenMergeInputFolderCommand.CanExecute(null) == true)
                ViewModel.OpenMergeInputFolderCommand.Execute(null);
        }

        // Flyout: 全屏预览
        private void Flyout_Preview_Click(object sender, RoutedEventArgs e)
        {
            var task = (sender as MenuFlyoutItem)?.DataContext as MergeTask;
            string? path = task?.ImagePath;
            if (string.IsNullOrWhiteSpace(path)) return;
            PreviewImagePathRequested?.Invoke(this, path);
        }

        // 缩略图按钮点击：全屏预览
        private void ThumbnailButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;
            PreviewImagePathRequested?.Invoke(this, path);
        }

        // 诊断区展开/折叠
        private void DiagnosticToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (MergeDiagnosticListView is null || DiagnosticToggleIcon is null) return;
            DismissErrorDetailRequested?.Invoke();
            bool expanded = DiagnosticToggleButton.IsChecked == true;
            MergeDiagnosticListView.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            DiagnosticToggleIcon.Glyph = expanded ? "\uE70E" : "\uE70D";
            DiagnosticToggleText.Text = ResourceService.GetString(expanded ? "ScanDiagnostic_Collapse" : "ScanDiagnostic_Expand");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DiagnosticToggleButton, DiagnosticToggleText.Text);
            AdaptiveFileName.RefreshDescendants(MergeDiagnosticListView);
        }

        private async void DiagnosticRow_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: ScanDiagnosticDisplayItem item })
                await item.LoadThumbnailAsync(DispatcherQueue);
        }

        // 点击状态文本请求显示错误详情 TeachingTip
        private void StatusTextBlock_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element) return;
            string summary;
            if (element.DataContext is ScanDiagnosticDisplayItem diagnostic)
                summary = diagnostic.OutcomeSummary;
            else if (element.DataContext is MergeTask task)
            {
                if (string.IsNullOrWhiteSpace(task.OutcomeSummary) &&
                    (task.Status != ProcessStatus.Failed || string.IsNullOrWhiteSpace(task.Details))) return;
                summary = string.IsNullOrWhiteSpace(task.OutcomeSummary) ? task.Details : task.OutcomeSummary;
            }
            else return;

            e.Handled = true;
            StatusDetailRequested?.Invoke(
                this,
                new MergeStatusDetailRequestedEventArgs(element, summary, element.DataContext is ScanDiagnosticDisplayItem));
        }
    }
}
