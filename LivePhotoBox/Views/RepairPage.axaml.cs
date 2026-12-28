using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using LivePhotoBox.Controls.Batch;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Views;

public partial class RepairPage : UserControl
{
    public RepairViewModel ViewModel { get; }

    public event Func<IReadOnlyList<LightboxItem>, int, Task>? RequestOpenLightbox;
    public event EventHandler<string>? RequestNavigateToTag;

    public RepairPage()
    {
        InitializeComponent();
        ViewModel = new RepairViewModel();
        DataContext = ViewModel;

        ViewModel.RequestNavigateToTag += (_, tag) => RequestNavigateToTag?.Invoke(this, tag);
        ViewModel.ConfirmRepairOptionsAsync = ShowRepairOptionsDialogAsync;
        ViewModel.TaskStartedForScroll += (_, task) => RepairListBox.ScrollIntoView(task);
        ViewModel.ProcessingCompletedForScroll += (_, _) =>
        {
            if (!ViewModel.WasStoppedByUser && ViewModel.FilteredTasks.Count > 0)
                RepairListBox.ScrollIntoView(ViewModel.FilteredTasks[0]);
        };

        RepairQueueSurface.AddHandler(DragDrop.DragEnterEvent, OnQueueDragOver);
        RepairQueueSurface.AddHandler(DragDrop.DragOverEvent, OnQueueDragOver);
        RepairQueueSurface.AddHandler(DragDrop.DragLeaveEvent, OnQueueDragLeave);
        RepairQueueSurface.AddHandler(DragDrop.DropEvent, OnQueueDrop);

        DirPanelToggle.IsCheckedChanged += (_, _) => UpdateDirPanelToggleVisual();
        UpdateDirPanelToggleVisual();

        AttachedToVisualTree += OnPageAttached;
        DetachedFromVisualTree += OnPageDetached;

        QueueScrollToTopHelper.Attach(RepairListBox, ScrollToTopButton);
    }

    private void OnPageAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        LocalizationService.Instance.LanguageChanged += OnPageLanguageChanged;
        UpdateDirPanelToggleVisual();
    }

    private void OnPageDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        LocalizationService.Instance.LanguageChanged -= OnPageLanguageChanged;
    }

    private void OnPageLanguageChanged(object? sender, string _) =>
        UiDispatcher.Instance.Post(UpdateDirPanelToggleVisual);

    public void ImportDroppedFolder(string folderPath)
    {
        if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath) && ViewModel.CanChangeInputDirectory)
            ViewModel.InputDirectory = folderPath;
    }

    private void UpdateDirPanelToggleVisual()
    {
        bool open = DirPanelToggle.IsChecked == true;
        DirPanelToggleIcon.Symbol = open ? Symbol.ChevronUp : Symbol.ChevronDown;
        DirPanelToggleText.Text = open
            ? ResourceService.GetString("ScanDiagnostic_Collapse")
            : ResourceService.GetString("ScanDiagnostic_Expand");
    }

    // ── Header Actions ────────────────────────────────────────────

    private void OnGoToSettingsClicked(object? sender, RoutedEventArgs e) =>
        RequestNavigateToTag?.Invoke(this, "Settings");

    private async void OnHelpClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            string body =
                ResourceService.GetString("RepairPage_EmptyQueueDesc.Text") + Environment.NewLine + Environment.NewLine +
                ResourceService.GetString("RepairPage_HelpBullet1") + Environment.NewLine +
                ResourceService.GetString("RepairPage_HelpBullet2") + Environment.NewLine +
                ResourceService.GetString("RepairPage_HelpBullet3");

            await DialogService.Instance.ShowInfoAsync(
                ResourceService.GetString("RepairPage_ConfigHeader.Text"),
                body,
                ResourceService.GetString("Msg_GotIt"));
        }
        catch (Exception ex)
        {
            LogService.Warn($"Repair Help dialog failed: {ex.Message}", source: LogSource.UI);
        }
    }

    // ── Repair Options Confirmation Dialog ────────────────────────

    private async Task<bool> ShowRepairOptionsDialogAsync(RepairOptionsPromptCounts counts)
    {
        string countFmt = ResourceService.GetString("RepairOptions_CountFormat");
        if (string.IsNullOrWhiteSpace(countFmt) || countFmt == "RepairOptions_CountFormat")
            countFmt = "（{0}项）";

        var cbRotation = CreateOptionCheckBox(
            Resolve("RepairOptions_FixImageRotation_Title", "JPEG 画面转正（无损）"),
            Resolve("RepairOptions_FixImageRotation_Desc", "无损物理旋转底层像素，解决在 Windows 上横躺或倒立问题。"),
            string.Format(countFmt, counts.JpegRotationCount),
            ViewModel.RepairOptions.FixImageRotation);

        var cbHeic = CreateOptionCheckBox(
            Resolve("RepairOptions_FixHeicOrientation_Title", "HEIC 方向对齐（元数据）"),
            Resolve("RepairOptions_FixHeicOrientation_Desc", "对齐 EXIF 与容器旋转标记，解决跨设备显示角度冲突错位。"),
            string.Format(countFmt, counts.HeicOrientationCount),
            ViewModel.RepairOptions.FixHeicOrientation);

        var cbThumb = CreateOptionCheckBox(
            Resolve("RepairOptions_StripImageThumbnail_Title", "内嵌缩略图瘦身清理"),
            Resolve("RepairOptions_StripImageThumbnail_Desc", "清理相机内嵌的冗余缩略图，精简文件体积，不影响画质。"),
            string.Format(countFmt, counts.ThumbnailCount),
            ViewModel.RepairOptions.StripImageThumbnail);

        var cbVideo = CreateOptionCheckBox(
            Resolve("RepairOptions_FixVideoRotation_Title", "实况视频画面转正"),
            Resolve("RepairOptions_FixVideoRotation_Desc", "将旋转角度应用到实际画面并去除旋转标签，解决横屏播放。"),
            string.Format(countFmt, counts.VideoRotationCount),
            ViewModel.RepairOptions.FixVideoRotation);

        var panel = new StackPanel
        {
            Spacing = 6,
            MaxWidth = 460,
            Children =
            {
                new TextBlock
                {
                    Text = Resolve("RepairOptions_ImageSection", "图片修复"),
                    Classes = { "lpb-body" }
                },
                cbRotation,
                cbHeic,
                cbThumb,
                new TextBlock
                {
                    Text = Resolve("RepairOptions_VideoSection", "视频修复"),
                    Classes = { "lpb-body" },
                    Margin = new Thickness(0, 6, 0, 0)
                },
                cbVideo
            }
        };

        var dialog = new FAContentDialog
        {
            Title = Resolve("RepairOptions_Title", "选择修复内容"),
            Content = panel,
            PrimaryButtonText = ResourceService.GetString("Btn_StartRepair"),
            CloseButtonText = ResourceService.GetString("Msg_Cancel"),
            DefaultButton = FAContentDialogButton.Primary
        };

        FAContentDialogResult result = await DialogService.Instance.ShowCustomAsync(dialog);
        if (result != FAContentDialogResult.Primary)
            return false;

        ViewModel.RepairOptions.FixImageRotation = cbRotation.IsChecked == true;
        ViewModel.RepairOptions.FixHeicOrientation = cbHeic.IsChecked == true;
        ViewModel.RepairOptions.StripImageThumbnail = cbThumb.IsChecked == true;
        ViewModel.RepairOptions.FixVideoRotation = cbVideo.IsChecked == true;

        if (!ViewModel.RepairOptions.FixImageRotation &&
            !ViewModel.RepairOptions.FixHeicOrientation &&
            !ViewModel.RepairOptions.StripImageThumbnail &&
            !ViewModel.RepairOptions.FixVideoRotation)
        {
            await DialogService.Instance.ShowInfoAsync(
                ResourceService.GetString("Msg_Warning"),
                Resolve("RepairOptions_NoneSelected", "请至少选择一项要执行的修复操作。"),
                ResourceService.GetString("Msg_GotIt"));
            return false;
        }

        return true;
    }

    private static CheckBox CreateOptionCheckBox(string title, string description, string countText, bool isChecked)
    {
        var content = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new StackPanel
                {
                    Orientation = global::Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock { Text = title, Classes = { "lpb-body-compact" } },
                        new TextBlock { Text = countText, Classes = { "lpb-caption" }, Opacity = 0.65, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center }
                    }
                },
                new TextBlock { Text = description, Classes = { "lpb-body-compact" }, Opacity = 0.78, TextWrapping = TextWrapping.Wrap }
            }
        };

        return new CheckBox
        {
            Content = content,
            IsChecked = isChecked,
            HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch
        };
    }

    private static string Resolve(string key, string fallback)
    {
        string value = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(value) || value == key ? fallback : value;
    }

    // ── Queue Row Actions ─────────────────────────────────────────

    private void OnRevealPathClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && !string.IsNullOrWhiteSpace(path))
            FilePickerService.Instance.RevealFileInExplorer(path);
    }

    private void OnPreviewTaskClicked(object? sender, RoutedEventArgs e)
    {
        RepairTaskItem? task = sender switch
        {
            Button { Tag: RepairTaskItem t } => t,
            MenuItem { Tag: RepairTaskItem t } => t,
            _ => null
        };
        if (task == null || string.IsNullOrWhiteSpace(task.PreviewMediaPath)) return;

        var list = ViewModel.FilteredTasks.ToList();
        int idx = list.IndexOf(task);
        if (idx < 0) return;

        var items = list.Select(t => new LightboxItem
        {
            ImagePath = t.PreviewMediaPath,
            VideoPath = t.PreviewVideoPath,
            IsLivePhoto = t.IsConfirmedLivePhoto,
            DisplayLabel = t.IsPaired ? $"{t.File1Name} + {t.File2Name}" : t.File1Name
        }).ToList();

        _ = RequestOpenLightbox?.Invoke(items, idx);
    }

    private void OnFile1DetailClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RepairTaskItem { File1Entry: { } entry } } btn)
            ShowEntryDetail(btn, entry);
    }

    private void OnFile2DetailClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RepairTaskItem { File2Entry: { } entry } } btn)
            ShowEntryDetail(btn, entry);
    }

    private static void ShowEntryDetail(Control anchor, RepairFileEntryItem entry)
    {
        var lines = new List<string>
        {
            entry.FileName,
            entry.IssueDescription,
            entry.Details,
            entry.FilePath
        };
        if (entry.AnalysisResult != null && !string.IsNullOrWhiteSpace(entry.AnalysisResult.IssueDescription))
            lines.Add(entry.AnalysisResult.IssueDescription);
        if (entry.PublishedOutputs.Length > 0)
        {
            string outputPrefix = LocalizationService.Instance.IsChineseUi ? "输出" : "Output";
            lines.AddRange(entry.PublishedOutputs.Select(o => $"{outputPrefix} ({o.Kind}): {o.Path}"));
        }

        string summary = string.Join(Environment.NewLine, lines.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct());
        string related = entry.PublishedOutputs.FirstOrDefault()?.Path is { } p && File.Exists(p) ? p : entry.FilePath;
        string statusLabel = entry.DisplayStatus switch
        {
            ProcessStatus.Success => Resolve("Task_Success", "成功"),
            ProcessStatus.Failed => Resolve("Task_Failed", "失败"),
            ProcessStatus.Warning => Resolve("RepairPage_Status_Warning", "受限"),
            ProcessStatus.Processing => Resolve("Task_Processing", "处理中"),
            ProcessStatus.Cancelled => Resolve("Task_Cancelled", "已取消"),
            _ => Resolve("Task_Pending", "待处理")
        };
        BatchDiagnosticDialog.ShowAnchored(new BatchInspectorRequest(
            Anchor: anchor,
            Title: ResourceService.GetString("ProductOutcome_ResultTitle"),
            DetailText: summary,
            Subject: entry.FileName,
            StatusLabel: statusLabel,
            Status: entry.DisplayStatus,
            RelatedPath: related));
    }

    private void OnFile1OpenOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepairTaskItem { File1Entry: { } entry } })
            RevealOutputOrOpenFolder(entry);
    }

    private void OnFile2OpenOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepairTaskItem { File2Entry: { } entry } })
            RevealOutputOrOpenFolder(entry);
    }

    private void RevealOutputOrOpenFolder(RepairFileEntryItem entry)
    {
        string? outPath = entry.PublishedOutputs.FirstOrDefault()?.Path;
        if (!string.IsNullOrWhiteSpace(outPath) && File.Exists(outPath))
        {
            FilePickerService.Instance.RevealFileInExplorer(outPath);
            return;
        }
        if (ViewModel.OpenRepairOutputFolderCommand.CanExecute(null))
            ViewModel.OpenRepairOutputFolderCommand.Execute(null);
    }

    private void OnFile1RevealSourceClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepairTaskItem task } && !string.IsNullOrWhiteSpace(task.File1Path))
            FilePickerService.Instance.RevealFileInExplorer(task.File1Path);
    }

    private void OnFile2RevealSourceClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepairTaskItem task } && !string.IsNullOrWhiteSpace(task.File2Path))
            FilePickerService.Instance.RevealFileInExplorer(task.File2Path);
    }

    private void OnFile1DeleteSlotClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepairTaskItem task })
            ViewModel.RemoveTaskSlot(task, 1);
    }

    private void OnFile2DeleteSlotClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RepairTaskItem task })
            ViewModel.RemoveTaskSlot(task, 2);
    }

    // ── Drag & Drop Folder ────────────────────────────────────────

    private void OnQueueDragOver(object? sender, DragEventArgs e)
    {
        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        bool hasFolder = items is { Length: > 0 } && items.Any(i => i is IStorageFolder);
        if (hasFolder && ViewModel.CanChangeInputDirectory)
        {
            e.DragEffects = DragDropEffects.Copy;
            RepairDragOverlay.Text = ResourceService.GetString("RepairPage_EmptyQueueDragHint.Text");
            RepairDragOverlay.IsVisible = true;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            RepairDragOverlay.IsVisible = false;
        }
    }

    private void OnQueueDragLeave(object? sender, DragEventArgs e) => RepairDragOverlay.IsVisible = false;

    private void OnQueueDrop(object? sender, DragEventArgs e)
    {
        RepairDragOverlay.IsVisible = false;
        string? folder = ExtractFirstFolder(e);
        if (!string.IsNullOrWhiteSpace(folder) && ViewModel.CanChangeInputDirectory)
        {
            ViewModel.InputDirectory = folder;
            e.Handled = true;
        }
    }

    private static string? ExtractFirstFolder(DragEventArgs e)
    {
        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        if (items == null || items.Length == 0) return null;
        return items
            .Select(i => i.TryGetLocalPath())
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p));
    }
}
