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

public partial class SplitPage : UserControl
{
    private long _lastStopEscapeTick;
    private readonly BatchTutorialCoach _tutorialCoach;
    private readonly DualModeSplitterPersistence _splitterPersistence;

    public SplitViewModel ViewModel { get; }

    public event Func<IReadOnlyList<LightboxItem>, int, Task>? RequestOpenLightbox;
    public event EventHandler<string>? RequestNavigateToTag;

    public SplitPage()
    {
        InitializeComponent();
        ViewModel = new SplitViewModel();
        DataContext = ViewModel;

        ViewModel.RequestNavigateToTag += (_, tag) => RequestNavigateToTag?.Invoke(this, tag);
        ViewModel.TaskStartedForScroll += OnTaskStartedForScroll;
        ViewModel.ProcessingCompletedForScroll += OnProcessingCompletedForScroll;

        // Wire local drag-drop on left (replace folder) and right (append files/folders)
        LeftConfigSurface.AddHandler(DragDrop.DragEnterEvent, OnLeftDragOver);
        LeftConfigSurface.AddHandler(DragDrop.DragOverEvent, OnLeftDragOver);
        LeftConfigSurface.AddHandler(DragDrop.DragLeaveEvent, OnLeftDragLeave);
        LeftConfigSurface.AddHandler(DragDrop.DropEvent, OnLeftDrop);

        RightQueueSurface.AddHandler(DragDrop.DragEnterEvent, OnRightDragOver);
        RightQueueSurface.AddHandler(DragDrop.DragOverEvent, OnRightDragOver);
        RightQueueSurface.AddHandler(DragDrop.DragLeaveEvent, OnRightDragLeave);
        RightQueueSurface.AddHandler(DragDrop.DropEvent, OnRightDrop);

        DiagnosticsToggle.IsCheckedChanged += (_, _) => UpdateDiagnosticsToggleVisual();
        UpdateDiagnosticsToggleVisual();

        _splitterPersistence = new DualModeSplitterPersistence(
            grid: ContentGrid,
            splitter: ColumnSplitter,
            targetColumnIndex: 0,
            windowRatioKey: WindowLayoutMemoryService.SplitRatioWindowKey,
            fullscreenRatioKey: WindowLayoutMemoryService.SplitRatioFullscreenKey,
            legacyPixelKey: WindowLayoutMemoryService.LegacySplitBetaLeftWidthKey,
            defaultWindowRatio: 0.295,
            defaultFullscreenRatio: 0.24,
            minPanelWidth: 250,
            maxWindowPanelWidth: 520,
            maxFullscreenPanelWidth: 880,
            minOppositeStarWidth: 440);

        ContentGrid.SizeChanged += OnContentGridSizeChanged;
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;

        NamingSegmentDragReorder.Attach(
            NamingSegmentsControl,
            () => ViewModel.CanEditSelectedMode,
            ViewModel.MoveNamingSegmentTo);
        QueueScrollToTopHelper.Attach(TaskListBox, ScrollToTopButton);

        _tutorialCoach = new BatchTutorialCoach(
            this,
            new BatchTutorialStep[]
            {
                new(() => InputOutputSection, "SplitTutorial_Step01_Title", "SplitTutorial_Step01_Content", OverlayPlacement.Right),
                new(() => RightQueueSurface, "SplitTutorial_Step02_Title", "SplitTutorial_Step02_Content", OverlayPlacement.Left, HighlightPadding: 4),
                new(() => MatchProtocolComboBox, "SplitTutorial_Step03_Title", "SplitTutorial_Step03_Content", OverlayPlacement.Right),
                new(() => ProtocolComboBox, "SplitTutorial_Step04_Title", "SplitTutorial_Step04_Content", OverlayPlacement.Right),
                new(() => OutputFormatComboBox, "SplitTutorial_Step05_Title", "SplitTutorial_Step05_Content", OverlayPlacement.Right),
                new(() => CustomNamingSection, "SplitTutorial_Step06_Title", "SplitTutorial_Step06_Content", OverlayPlacement.Right),
                new(() => StartSplitButton, "SplitTutorial_Step07_Title", "SplitTutorial_Step07_Content", OverlayPlacement.Bottom)
            },
            "SplitTutorial_Btn_Next",
            "SplitTutorial_Btn_Close",
            "SplitTutorial_Btn_Done");
    }

    private void OnContentGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (ContentGrid.ColumnDefinitions.Count < 3) return;
        double available = e.NewSize.Width;
        if (available <= 0) return;

        // Adapt search box width smoothly when queue pane is compact
        double leftW = ContentGrid.ColumnDefinitions[0].Width.IsAbsolute
            ? ContentGrid.ColumnDefinitions[0].Width.Value
            : 295;
        double rightWidth = available - leftW - 6;
        QueueSearchBox.Width = rightWidth < 540 ? 104 : 144;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        AddHandler(KeyDownEvent, OnPageKeyDown, RoutingStrategies.Tunnel);
        LocalizationService.Instance.LanguageChanged += OnPageLanguageChanged;
        UpdateDiagnosticsToggleVisual();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        RemoveHandler(KeyDownEvent, OnPageKeyDown);
        LocalizationService.Instance.LanguageChanged -= OnPageLanguageChanged;
    }

    private void OnPageLanguageChanged(object? sender, string _) =>
        UiDispatcher.Instance.Post(UpdateDiagnosticsToggleVisual);

    /// <summary>
    /// Allows MainWindow to forward external file/folder drops directly into SplitPage when SplitPage is active.
    /// </summary>
    public async Task ImportDroppedPathsAsync(string[] paths)
    {
        if (paths.Length == 0 || !ViewModel.CanEditInputConfiguration) return;

        string[] folders = paths.Where(Directory.Exists).ToArray();
        string[] files = paths.Where(File.Exists).ToArray();
        if (folders.Length == 0 && files.Length == 0) return;

        bool wasEmpty = ViewModel.Tasks.Count == 0;
        await ViewModel.ImportStorageItemsAsync(folders, files, replace: false);
        AutoFillOutputIfEmpty(wasEmpty, folders, files);
    }

    // ── Top Bar & Directory Actions ───────────────────────────────

    private async void OnAddFilesClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditInputConfiguration) return;
        try
        {
            var types = new[]
            {
                new FilePickerFileType("Live Photo")
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif"]
                }
            };

            IReadOnlyList<string> files = await FilePickerService.Instance.PickFilesAsync(
                ResourceService.GetString("SplitPage_AddFilesBtn_Text.Text"),
                types);
            if (files.Count == 0) return;

            bool wasEmpty = ViewModel.Tasks.Count == 0;
            await ViewModel.ImportStorageItemsAsync(Array.Empty<string>(), files, replace: false);
            AutoFillOutputIfEmpty(wasEmpty, Array.Empty<string>(), files);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Split AddFiles failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private async void OnBrowseInputClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanChangeInputDirectory) return;
        try
        {
            string? folder = await FilePickerService.Instance.PickFolderAsync(
                ResourceService.GetString("SplitPage_InputLabel.Text"));
            if (!string.IsNullOrWhiteSpace(folder))
                ViewModel.InputDirectory = folder;
        }
        catch (Exception ex)
        {
            LogService.Warn($"Split BrowseInput failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private async void OnBrowseOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditOutputConfiguration) return;
        try
        {
            string? folder = await FilePickerService.Instance.PickFolderAsync(
                ResourceService.GetString("SplitPage_OutputLabel.Text"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                ViewModel.OutputDirectory = folder;
                ViewModel.AutoFillOriginalDirectory();
            }
        }
        catch (Exception ex)
        {
            LogService.Warn($"Split BrowseOutput failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private async void OnBrowseOriginalDirClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditSelectedMode) return;
        try
        {
            string? folder = await FilePickerService.Instance.PickFolderAsync(
                ResourceService.GetString("SplitPage_OriginalDirHeader.Text"));
            if (!string.IsNullOrWhiteSpace(folder))
            {
                ViewModel.MarkOriginalDirectoryUserSet();
                ViewModel.OriginalDirectory = folder;
            }
        }
        catch (Exception ex)
        {
            LogService.Warn($"Split BrowseOriginalDir failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private void OnHelpClicked(object? sender, RoutedEventArgs e) => _tutorialCoach.Toggle();

    // ── Naming Template Actions ───────────────────────────────────

    private void OnNamingClearClicked(object? sender, RoutedEventArgs e) => ViewModel.ClearNamingSegments();
    private void OnNamingResetClicked(object? sender, RoutedEventArgs e) => ViewModel.ResetNamingSegments();

    private void OnNamingPresetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string key })
            ViewModel.ApplyNamingPreset(key);
    }

    private void OnNamingMoveUpClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NamingSegment seg })
            ViewModel.MoveNamingSegment(seg, -1);
    }

    private void OnNamingMoveDownClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NamingSegment seg })
            ViewModel.MoveNamingSegment(seg, +1);
    }

    private void OnNamingDeleteSegmentClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: NamingSegment seg })
            ViewModel.RemoveNamingSegment(seg);
    }

    private async void OnNamingAddSegmentClicked(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanEditSelectedMode || sender is not MenuItem { Tag: string tag }) return;
        try
        {
            NamingSegmentType type = tag switch
            {
                "OriginalName" => NamingSegmentType.OriginalName,
                "Date" => NamingSegmentType.Date,
                "Time" => NamingSegmentType.Time,
                "ExifDate" => NamingSegmentType.ExifDate,
                "ExifTime" => NamingSegmentType.ExifTime,
                "Counter" => NamingSegmentType.Counter,
                "Literal" => NamingSegmentType.Literal,
                _ => NamingSegmentType.OriginalName
            };

            string format = type switch
            {
                NamingSegmentType.Date => "yyyyMMdd",
                NamingSegmentType.Time => "HHmmss",
                NamingSegmentType.ExifDate => "yyyyMMdd",
                NamingSegmentType.ExifTime => "HHmmss",
                NamingSegmentType.Counter => "D3",
                NamingSegmentType.Literal => await PromptForLiteralAsync(),
                _ => string.Empty
            };

            if (type == NamingSegmentType.Literal && string.IsNullOrWhiteSpace(format))
                return;

            ViewModel.AddNamingSegment(type, format);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Split AddNamingSegment failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private static async Task<string> PromptForLiteralAsync()
    {
        var input = new TextBox
        {
            PlaceholderText = ResourceService.GetString("SplitPage_NamingTemplate_AddLiteral_Placeholder"),
            MinHeight = 32
        };

        var help = new TextBlock
        {
            Text = ResourceService.GetString("SplitPage_NamingTemplate_HelpText"),
            Classes = { "lpb-caption" },
            Opacity = 0.72,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 420
        };

        var dialog = new FAContentDialog
        {
            Title = ResourceService.GetString("SplitPage_NamingTemplate_AddLiteral_Title"),
            Content = new StackPanel { Spacing = 8, Children = { input, help } },
            PrimaryButtonText = ResourceService.GetString("Msg_Confirm"),
            CloseButtonText = ResourceService.GetString("Msg_Cancel"),
            DefaultButton = FAContentDialogButton.Primary
        };

        FAContentDialogResult result = await DialogService.Instance.ShowCustomAsync(dialog);
        return result == FAContentDialogResult.Primary ? (input.Text?.Trim() ?? string.Empty) : string.Empty;
    }

    // ── Queue Actions (Filter / Preview / Reveal / Status / Delete) ─

    private void OnQueueFilterClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string tag }) return;
        ViewModel.FilterStatus = tag switch
        {
            "Pending" => ProcessStatus.Pending,
            "Success" => ProcessStatus.Success,
            "Failed" => ProcessStatus.Failed,
            _ => null
        };
    }

    private void OnRevealSourceFileClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && !string.IsNullOrWhiteSpace(path))
            FilePickerService.Instance.RevealFileInExplorer(path);
    }

    private void OnDeleteTaskClicked(object? sender, RoutedEventArgs e)
    {
        SplitTaskItem? task = sender switch
        {
            Button { Tag: SplitTaskItem t } => t,
            MenuItem { Tag: SplitTaskItem t } => t,
            _ => null
        };
        if (task != null)
            ViewModel.RemoveTask(task);
    }

    private void OnMenuOpenOutputClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: SplitTaskItem task }) return;
        if (task.Status != ProcessStatus.Success) return;

        if (!string.IsNullOrWhiteSpace(task.OutputImagePath) && File.Exists(task.OutputImagePath))
        {
            FilePickerService.Instance.RevealFileInExplorer(task.OutputImagePath);
            return;
        }
        if (ViewModel.OpenSplitOutputFolderCommand.CanExecute(null))
            ViewModel.OpenSplitOutputFolderCommand.Execute(null);
    }

    private void OnMenuRevealInputClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: SplitTaskItem task } &&
            !string.IsNullOrWhiteSpace(task.SourcePath) &&
            File.Exists(task.SourcePath))
        {
            FilePickerService.Instance.RevealFileInExplorer(task.SourcePath);
            return;
        }
        if (ViewModel.OpenSplitInputFolderCommand.CanExecute(null))
            ViewModel.OpenSplitInputFolderCommand.Execute(null);
    }

    private void OnPreviewTaskClicked(object? sender, RoutedEventArgs e)
    {
        SplitTaskItem? task = sender switch
        {
            Button { Tag: SplitTaskItem t } => t,
            MenuItem { Tag: SplitTaskItem t } => t,
            _ => null
        };
        if (task != null)
            OpenTaskInLightbox(task);
    }

    private void OpenTaskInLightbox(SplitTaskItem task)
    {
        if (string.IsNullOrWhiteSpace(task.SourcePath)) return;

        var list = ViewModel.DisplayTasks.Count > 0 ? ViewModel.DisplayTasks.ToList() : ViewModel.Tasks.ToList();
        int idx = list.FindIndex(item => string.Equals(item.SourcePath, task.SourcePath, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return;

        var items = list.Select(t => new LightboxItem
        {
            ImagePath = t.SourcePath,
            VideoPath = t.SecondaryPath,
            AppendedVideoLength = t.AppendedVideoLength,
            IsLivePhoto = true,
            DisplayLabel = t.SourceFileName
        }).ToList();

        _ = RequestOpenLightbox?.Invoke(items, idx);
    }

    private void OnTaskStatusClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SplitTaskItem task } btn) return;
        string summary = !string.IsNullOrWhiteSpace(task.OutcomeSummary)
            ? task.OutcomeSummary
            : $"{task.SourceFileName}{Environment.NewLine}{task.DisplayStatusText}{Environment.NewLine}{task.SourcePath}";
        string related = !string.IsNullOrWhiteSpace(task.OutputImagePath) && File.Exists(task.OutputImagePath)
            ? task.OutputImagePath
            : task.SourcePath;
        BatchDiagnosticDialog.ShowAnchored(new BatchInspectorRequest(
            Anchor: btn,
            Title: ResourceService.GetString("ProductOutcome_ResultTitle"),
            DetailText: summary,
            Subject: task.SourceFileName,
            StatusLabel: task.DisplayStatusText,
            Status: task.Status,
            RelatedPath: related));
    }

    private void OnDiagnosticStatusClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ScanDiagnosticItem item } btn) return;
        BatchDiagnosticDialog.ShowAnchored(new BatchInspectorRequest(
            Anchor: btn,
            Title: ResourceService.GetString("ScanDiagnostic_Header.Text"),
            DetailText: item.OutcomeSummary,
            Subject: item.DisplayFileName,
            StatusLabel: item.DisplayStatusText,
            Status: item.Status,
            RelatedPath: item.PrimaryPath));
    }

    private void UpdateDiagnosticsToggleVisual()
    {
        bool expanded = DiagnosticsToggle.IsChecked == true;
        DiagnosticsToggleIcon.Symbol = expanded ? Symbol.ChevronUp : Symbol.ChevronDown;
        string key = expanded ? "ScanDiagnostic_Collapse" : "ScanDiagnostic_Expand";
        string text = ResourceService.GetString(key);
        if (!string.IsNullOrWhiteSpace(text) && text != key)
            DiagnosticsToggleLabel.Text = text;
    }

    // ── Auto-Scroll ───────────────────────────────────────────────

    private void OnTaskStartedForScroll(object? sender, SplitTaskItem task)
    {
        TaskListBox.ScrollIntoView(task);
    }

    private void OnProcessingCompletedForScroll(object? sender, EventArgs e)
    {
        if (!ViewModel.WasStoppedByUser && ViewModel.DisplayTasks.Count > 0)
            TaskListBox.ScrollIntoView(ViewModel.DisplayTasks[0]);
    }

    // ── Drag & Drop (Left Replace Folder / Right Append Files & Folders) ──

    private void OnLeftDragOver(object? sender, DragEventArgs e)
    {
        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        bool allFolders = items is { Length: > 0 } && items.All(i => i is IStorageFolder);
        if (allFolders && ViewModel.CanChangeInputDirectory)
        {
            e.DragEffects = DragDropEffects.Copy;
            LeftDragOverlay.Text = ResourceService.GetString("SplitPage_DropFolderToReplace");
            LeftDragOverlay.IsVisible = true;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            LeftDragOverlay.IsVisible = false;
        }
    }

    private void OnLeftDragLeave(object? sender, DragEventArgs e)
    {
        LeftDragOverlay.IsVisible = false;
    }

    private void OnLeftDrop(object? sender, DragEventArgs e)
    {
        LeftDragOverlay.IsVisible = false;
        string[] paths = ExtractDropPaths(e);
        string? folder = paths.FirstOrDefault(Directory.Exists);
        if (!string.IsNullOrWhiteSpace(folder) && ViewModel.CanChangeInputDirectory)
        {
            ViewModel.InputDirectory = folder;
            e.Handled = true;
        }
    }

    private void OnRightDragOver(object? sender, DragEventArgs e)
    {
        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        if (items is { Length: > 0 } && ViewModel.CanEditInputConfiguration)
        {
            bool allFolders = items.All(i => i is IStorageFolder);
            e.DragEffects = DragDropEffects.Copy;
            RightDragOverlay.Text = allFolders
                ? ResourceService.GetString("SplitPage_DropFolderToAppend")
                : ResourceService.GetString("SplitPage_DropFileToAppend");
            RightDragOverlay.IsVisible = true;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            RightDragOverlay.IsVisible = false;
        }
    }

    private void OnRightDragLeave(object? sender, DragEventArgs e)
    {
        RightDragOverlay.IsVisible = false;
    }

    private async void OnRightDrop(object? sender, DragEventArgs e)
    {
        RightDragOverlay.IsVisible = false;
        try
        {
            string[] paths = ExtractDropPaths(e);
            if (paths.Length == 0 || !ViewModel.CanEditInputConfiguration) return;

            e.Handled = true;
            await ImportDroppedPathsAsync(paths);
        }
        catch (Exception ex)
        {
            LogService.Warn($"Split drop import failed: {ex.Message}", source: LogSource.UI);
        }
    }

    private static string[] ExtractDropPaths(DragEventArgs e)
    {
        IStorageItem[]? items = e.DataTransfer.TryGetFiles();
        if (items == null || items.Length == 0) return Array.Empty<string>();
        return items
            .Select(i => i.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .Cast<string>()
            .ToArray();
    }

    private void AutoFillOutputIfEmpty(bool wasEmpty, IReadOnlyList<string> folders, IReadOnlyList<string> files)
    {
        if (!wasEmpty || ViewModel.Tasks.Count == 0 || !string.IsNullOrWhiteSpace(ViewModel.OutputDirectory))
            return;

        string? sourceDir = folders.FirstOrDefault();
        if (string.IsNullOrEmpty(sourceDir) && files.Count > 0)
            sourceDir = Path.GetDirectoryName(files[0]);

        if (!string.IsNullOrEmpty(sourceDir))
        {
            ViewModel.OutputDirectory = Path.Combine(sourceDir, ResourceService.GetString("OutputDir_SplitPhotos"));
            ViewModel.AutoFillOriginalDirectory();
        }
    }

    // ── Keyboard Shortcuts ────────────────────────────────────────

    private void OnPageKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        if (ctrl && !shift && !alt && e.Key == Key.F)
        {
            QueueSearchBox.Focus();
            e.Handled = true;
            return;
        }
        if (ctrl && !shift && !alt && e.Key == Key.O && ViewModel.CanEditInputConfiguration)
        {
            OnAddFilesClicked(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (ctrl && shift && !alt && e.Key == Key.O && ViewModel.CanChangeInputDirectory)
        {
            OnBrowseInputClicked(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (!ctrl && !shift && alt && e.Key == Key.O && ViewModel.CanEditOutputConfiguration)
        {
            OnBrowseOutputClicked(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (ctrl && !shift && !alt && e.Key == Key.Enter && !ViewModel.IsScanning && !ViewModel.IsProcessing)
        {
            if (ViewModel.ToggleProcessCommand.CanExecute(null))
                ViewModel.ToggleProcessCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (!ctrl && !shift && !alt && e.Key == Key.F5 && !ViewModel.IsScanning && !ViewModel.IsProcessing)
        {
            if (ViewModel.ScanDirectoryCommand.CanExecute(null))
                ViewModel.ScanDirectoryCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (!ctrl && !shift && !alt && e.Key == Key.F1)
        {
            OnHelpClicked(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (!ctrl && !shift && !alt && e.Key == Key.Escape && _tutorialCoach.HandleEscapeKey())
        {
            e.Handled = true;
            return;
        }
        if (!ctrl && !shift && !alt && e.Key == Key.Escape && (ViewModel.IsScanning || ViewModel.IsProcessing))
        {
            long now = Environment.TickCount64;
            bool confirmed = now - _lastStopEscapeTick <= 1000;
            _lastStopEscapeTick = confirmed ? 0 : now;
            if (confirmed)
            {
                if (ViewModel.IsScanning && ViewModel.ScanDirectoryCommand.CanExecute(null))
                    ViewModel.ScanDirectoryCommand.Execute(null);
                else if (ViewModel.IsProcessing && ViewModel.ToggleProcessCommand.CanExecute(null))
                    ViewModel.ToggleProcessCommand.Execute(null);
            }
            e.Handled = true;
            return;
        }

        // Preserve text editing keys inside TextBoxes / ComboBoxes
        if (e.Source is TextBox or ComboBox) return;

        if (!ctrl && !shift && !alt && e.Key == Key.Delete && !ViewModel.IsScanning && !ViewModel.IsProcessing)
        {
            if (TaskListBox.SelectedItem is SplitTaskItem selected)
            {
                ViewModel.RemoveTask(selected);
                e.Handled = true;
            }
        }
        else if (!ctrl && !shift && !alt && e.Key is Key.Space or Key.Enter)
        {
            if (TaskListBox.SelectedItem is SplitTaskItem selected)
            {
                OpenTaskInLightbox(selected);
                e.Handled = true;
            }
        }
    }
}
