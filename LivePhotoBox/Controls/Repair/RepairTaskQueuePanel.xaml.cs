/*
 * RepairTaskQueuePanel.xaml.cs
 *
 * 实况照片修复页任务列表面板的代码后置。
 * 封装固定表头、配对/单独任务 ListView、空队列占位提示、回顶悬浮按钮与拖拽文件夹覆盖层。
 */

using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace LivePhotoBox.Controls.Repair
{
    public sealed class RepairTaskSlotEventArgs : EventArgs
    {
        public RepairTaskSlotEventArgs(RepairTask task, int slot)
        {
            Task = task;
            Slot = slot;
        }

        public RepairTask Task { get; }
        public int Slot { get; }
    }

    public sealed class RepairTaskTipEventArgs : EventArgs
    {
        public RepairTaskTipEventArgs(FrameworkElement targetElement, RepairTask task, bool isFile2)
        {
            TargetElement = targetElement;
            Task = task;
            IsFile2 = isFile2;
        }

        public FrameworkElement TargetElement { get; }
        public RepairTask Task { get; }
        public bool IsFile2 { get; }
    }

    public sealed partial class RepairTaskQueuePanel : UserControl
    {
        private bool _dragEventsHooked;
        private bool _isDropAllFolders;
        private long _lastContainerChangeTick;

        public static readonly DependencyProperty ViewModelProperty =
            DependencyProperty.Register(
                nameof(ViewModel),
                typeof(RepairViewModel),
                typeof(RepairTaskQueuePanel),
                new PropertyMetadata(null, OnViewModelChanged));

        public RepairViewModel? ViewModel
        {
            get => (RepairViewModel?)GetValue(ViewModelProperty);
            set => SetValue(ViewModelProperty, value);
        }

        public ListView TaskListView => RepairTaskListView;
        public Button ScrollToTopActionButton => ScrollToTopButton;
        public RepairTask? SelectedTask => RepairTaskListView.SelectedItem as RepairTask;
        public long LastContainerChangeTick => Volatile.Read(ref _lastContainerChangeTick);

        public event EventHandler<RepairTask>? PreviewRequested;
        public event EventHandler<string>? RevealPathRequested;
        public event EventHandler<RepairTaskSlotEventArgs>? ShowInFolderRequested;
        public event EventHandler? OpenOutputFolderRequested;
        public event EventHandler<RepairTaskSlotEventArgs>? ShowSourceInFolderRequested;
        public event EventHandler<RepairTaskSlotEventArgs>? DeleteTaskSlotRequested;
        public event EventHandler<RepairTaskTipEventArgs>? IssueDescriptionTapped;
        public event EventHandler<RepairTaskTipEventArgs>? StatusTapped;
        public event EventHandler<string>? FolderDropped;

        public RepairTaskQueuePanel()
        {
            InitializeComponent();

            if (string.IsNullOrEmpty(DragOverlay.Text))
            {
                DragOverlay.Text = ResourceService.GetString("RepairPage_DropToBrowse.Text");
            }

            Loaded += RepairTaskQueuePanel_Loaded;
            Unloaded += RepairTaskQueuePanel_Unloaded;
        }

        private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is RepairTaskQueuePanel control)
            {
                control.Bindings?.Update();
            }
        }

        private void RepairTaskQueuePanel_Loaded(object sender, RoutedEventArgs e)
        {
            AttachDragEvents();
        }

        private void RepairTaskQueuePanel_Unloaded(object sender, RoutedEventArgs e)
        {
            DetachDragEvents();
        }

        public void FocusQueue() => RepairTaskListView.Focus(FocusState.Programmatic);

        /// <summary>响应上下方向键切换任务列表选中项并滚动到可视区域</summary>
        public bool TryNavigateTask(Windows.System.VirtualKey key)
        {
            if (ViewModel is not { } vm || vm.FilteredTasks.Count == 0)
                return false;

            int currentIndex = RepairTaskListView.SelectedIndex;
            int nextIndex = currentIndex < 0
                ? 0
                : key == Windows.System.VirtualKey.Up
                    ? Math.Max(0, currentIndex - 1)
                    : Math.Min(vm.FilteredTasks.Count - 1, currentIndex + 1);

            RepairTaskListView.SelectedIndex = nextIndex;
            RepairTaskListView.ScrollIntoView(vm.FilteredTasks[nextIndex]);
            return true;
        }

        /// <summary>根据当前滚动位置更新 ViewModel.CurrentViewGroup</summary>
        public void UpdateCurrentViewGroup()
        {
            if (ViewModel is not { } vm) return;
            if (vm.FilteredTasks.Count == 0)
            {
                vm.CurrentViewGroup = string.Empty;
                return;
            }

            var panel = RepairTaskListView.ItemsPanelRoot as ItemsStackPanel;
            int first = Math.Max(0, panel?.FirstVisibleIndex ?? 0);
            int end = Math.Min(vm.FilteredTasks.Count, panel is { LastVisibleIndex: >= 0 } ? panel.LastVisibleIndex + 1 : first + 32);
            for (int i = first; i < end; i++)
            {
                var container = RepairTaskListView.ContainerFromIndex(i);
                if (container is not FrameworkElement element) continue;
                var transform = element.TransformToVisual(RepairTaskListView);
                double y = transform.TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                if (y + element.ActualHeight < 0) continue;
                vm.CurrentViewGroup = RepairViewModel.GetTaskGroupName(vm.FilteredTasks[i]);
                return;
            }
        }

        /// <summary>从当前视口中找到尚未加载缩略图的 RepairTask，分批异步加载</summary>
        public void LoadVisibleThumbnails(int maxPerBatch = 4, int staggerMs = 0)
        {
            if (!ThumbnailService.IsLoadingEnabled || ViewModel is not { } vm) return;
            int count = vm.FilteredTasks.Count;
            if (count == 0) return;

            var toLoad = new List<RepairFileEntry?>();
            for (int i = 0; i < count && toLoad.Count < maxPerBatch; i++)
            {
                if (RepairTaskListView.ContainerFromIndex(i) != null &&
                    vm.FilteredTasks[i] is RepairTask task && task.Thumbnail == null)
                {
                    toLoad.Add(task.File1Entry);
                }
            }

            if (toLoad.Count == 0) return;

            _ = Task.Run(async () =>
            {
                foreach (var entry in toLoad)
                {
                    if (entry != null) { _ = entry.EnsureThumbnailAsync(); }
                    if (staggerMs > 0) await Task.Delay(staggerMs);
                }
            });
        }

        // ListView 容器内容变更时记录时间戳，并根据任务类型设置容器高度
        private void RepairTaskListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue && args.Item is RepairTask oldTask)
            {
                ThumbnailService.CancelPendingVideoLoad(oldTask.File1Entry?.FilePath ?? "");
                return;
            }

            if (args.Item is RepairTask task)
            {
                if (args.ItemContainer is ListViewItem container)
                    container.Height = task.IsPaired ? 136 : 68;
                Interlocked.Exchange(ref _lastContainerChangeTick, Environment.TickCount64);
            }
        }

        // ── 行交互转发 ──────────────────────────────────

        private void ThumbnailButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { DataContext: RepairTask task }) return;
            PreviewRequested?.Invoke(this, task);
        }

        private void FileButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string path } || string.IsNullOrWhiteSpace(path)) return;
            RevealPathRequested?.Invoke(this, path);
        }

        private void IssueDescription_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not RepairTask task) return;
            bool isFile2 = element.Tag is string tag && tag == "2";
            IssueDescriptionTapped?.Invoke(this, new RepairTaskTipEventArgs(element, task, isFile2));
        }

        private void StatusTextBlock_Tapped(object sender, TappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not RepairTask task) return;
            bool isFile2 = element.Tag is string tag && tag == "2";
            StatusTapped?.Invoke(this, new RepairTaskTipEventArgs(element, task, isFile2));
        }

        private void ShowInFolder_File1_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: RepairTask task }) return;
            ShowInFolderRequested?.Invoke(this, new RepairTaskSlotEventArgs(task, 1));
        }

        private void ShowInFolder_File2_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: RepairTask task }) return;
            ShowInFolderRequested?.Invoke(this, new RepairTaskSlotEventArgs(task, 2));
        }

        private void Flyout_OpenOutputFolder_File1_Click(object sender, RoutedEventArgs e)
        {
            OpenOutputFolderRequested?.Invoke(this, EventArgs.Empty);
        }

        private void Flyout_OpenOutputFolder_File2_Click(object sender, RoutedEventArgs e)
        {
            OpenOutputFolderRequested?.Invoke(this, EventArgs.Empty);
        }

        private void Flyout_ShowSourceInFolder_File1_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: RepairTask task }) return;
            ShowSourceInFolderRequested?.Invoke(this, new RepairTaskSlotEventArgs(task, 1));
        }

        private void Flyout_ShowSourceInFolder_File2_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: RepairTask task }) return;
            ShowSourceInFolderRequested?.Invoke(this, new RepairTaskSlotEventArgs(task, 2));
        }

        private void Flyout_Preview_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: RepairTask task }) return;
            PreviewRequested?.Invoke(this, task);
        }

        private void Flyout_DeleteTask_File1_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: RepairTask task }) return;
            DeleteTaskSlotRequested?.Invoke(this, new RepairTaskSlotEventArgs(task, 1));
        }

        private void Flyout_DeleteTask_File2_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: RepairTask task }) return;
            DeleteTaskSlotRequested?.Invoke(this, new RepairTaskSlotEventArgs(task, 2));
        }

        // ════════════════════════════════════════════════════════════
        //  拖拽文件夹导入（Drag & Drop）
        // ════════════════════════════════════════════════════════════

        private void AttachDragEvents()
        {
            if (_dragEventsHooked) return;
            RepairTaskListSurface.DragEnter += TaskList_DragEnter;
            RepairTaskListSurface.DragOver += TaskList_DragOver;
            RepairTaskListSurface.DragLeave += TaskList_DragLeave;
            RepairTaskListSurface.Drop += TaskList_Drop;
            _dragEventsHooked = true;
        }

        private void DetachDragEvents()
        {
            if (!_dragEventsHooked) return;
            RepairTaskListSurface.DragEnter -= TaskList_DragEnter;
            RepairTaskListSurface.DragOver -= TaskList_DragOver;
            RepairTaskListSurface.DragLeave -= TaskList_DragLeave;
            RepairTaskListSurface.Drop -= TaskList_Drop;
            _dragEventsHooked = false;
        }

        /// <summary>拖入时异步检测内容是否全是文件夹</summary>
        private async void TaskList_DragEnter(object sender, DragEventArgs e)
        {
            _isDropAllFolders = false;
            if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                var deferral = e.GetDeferral();
                try
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    _isDropAllFolders = items.Count > 0
                        && items.All(i => i is StorageFolder);
                }
                catch { _isDropAllFolders = false; }
                finally { deferral.Complete(); }
            }
        }

        private void TaskList_DragOver(object sender, DragEventArgs e)
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;

            if (_isDropAllFolders)
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
                e.DragUIOverride.IsGlyphVisible = true;
                e.DragUIOverride.IsCaptionVisible = false;
                DragOverlay.Visibility = Visibility.Visible;
                EmptyQueueHint.Visibility = Visibility.Collapsed;
            }

            e.Handled = true;
        }

        private void TaskList_DragLeave(object sender, DragEventArgs e)
        {
            DragOverlay.Visibility = Visibility.Collapsed;
            EmptyQueueHint.ClearValue(UIElement.VisibilityProperty);
            _isDropAllFolders = false;
            e.Handled = true;
        }

        /// <summary>拖拽释放：提取文件夹路径并通知宿主页面触发自动扫描</summary>
        private async void TaskList_Drop(object sender, DragEventArgs e)
        {
            try
            {
                DragOverlay.Visibility = Visibility.Collapsed;
                EmptyQueueHint.ClearValue(UIElement.VisibilityProperty);

                if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
                    return;

                var items = await e.DataView.GetStorageItemsAsync();
                if (items.Count == 0) return;

                // 取第一个文件夹路径
                string? targetPath = null;
                foreach (var item in items)
                {
                    if (item is StorageFolder folder)
                    {
                        targetPath = folder.Path;
                        break;
                    }
                }

                if (string.IsNullOrEmpty(targetPath) || !Directory.Exists(targetPath))
                    return;

                FolderDropped?.Invoke(this, targetPath);
                e.Handled = true;
            }
            catch (Exception ex)
            {
                LogService.Repair($"Drop CRASH: {ex.GetType().Name}: {ex.Message}", LogLevel.Error, ex);
            }
        }
    }
}
