using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentIcons.Common;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Collections;
using LivePhotoBox.Helpers;
using LivePhotoBox.Media.Models;
using LogLevel = LivePhotoBox.Models.LogLevel;

namespace LivePhotoBox.ViewModels;

/// <summary>
/// Zero-WinUI ViewModel for MergePage.
/// Pairs images & videos (by filename / Apple CID / vivo ID), supports target protocol selection
/// (including live experimental dual-file toggle sync from Settings), Samsung/Huawei sub-versions,
/// custom naming templates, concurrent merge runner, and safe post-completion source actions.
/// </summary>
public sealed partial class MergeViewModel : BatchWorkViewModelBase
{
    private static readonly string[] SeparatorChars = ["_", "-", " ", "+", ""];

    private static readonly Dictionary<string, string> PresetTemplates = new(StringComparer.Ordinal)
    {
        ["Default"] = "{name}",
        ["LivePhoto"] = "LivePhoto{date}{counter:D3}",
        ["Timestamp"] = "{date}_{time}_{counter:D3}",
        ["Full"] = "{name}_{protocol}_{date}_{time}",
    };

    private MergeScanOptions? _lastScanScope;
    private Stopwatch _stopwatch = new();
    private bool _mergeStoppedByUser;
    private bool _mergeDone;
    private bool _mergeOperationFailed;

    private int _mergeLocalScanTotal;
    private int _mergeLocalScanProcessed;
    private int _completedTasksCount;
    private int _lastUiProgressCompleted = -1;
    private int _lastReportedElapsedSecond = -1;
    private bool _originalDirectoryUserSet;

    private readonly DispatcherTimer _uiUpdateTimer;
    private CollectionViewUpdater<MergeTaskItem>? _displayUpdater;
    private CollectionViewUpdater<ScanDiagnosticItem>? _diagnosticsUpdater;

    private IAsyncRelayCommand? _openMergeInputFolderCommand;
    private IAsyncRelayCommand? _openMergeOutputFolderCommand;
    private IAsyncRelayCommand? _openMergeOriginalDirCommand;

    public MergeViewModel(
        IUiDispatcher? uiDispatcher = null,
        IDialogService? dialogService = null,
        INotificationService? notificationService = null,
        IFilePickerService? filePickerService = null)
        : base(uiDispatcher, dialogService, notificationService, filePickerService)
    {
        SetStatus("Status_Ready");
        RebuildOptionLists();
        RefreshAvailableOutputFormats(SelectedModeIndex);
        LoadSegmentsFromTemplate();

        _uiUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _uiUpdateTimer.Tick += UiUpdateTimer_Tick;

        ScanDiagnostics.CollectionChanged += OnScanDiagnosticsCollectionChanged;
        Tasks.CollectionChanged += OnTasksCollectionChanged;

        AppSettingsService.SettingsCleared += OnSettingsCleared;
        SettingsViewModel.Instance.PropertyChanged += OnSettingsPropertyChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public event EventHandler<MergeTaskItem>? TaskStartedForScroll;
    public event EventHandler? ProcessingCompletedForScroll;

    protected override string ProcessingStatusKey => "Status_Running";
    protected override string ProcessingStatusText => ResourceService.Format("Status_Running");

    // ── Collections ───────────────────────────────────────────────

    public BulkObservableCollection<MergeTaskItem> Tasks { get; } = [];
    public BulkObservableCollection<MergeTaskItem> DisplayTasks { get; } = [];
    public BulkObservableCollection<ScanDiagnosticItem> ScanDiagnostics { get; } = [];
    public BulkObservableCollection<NamingSegment> NamingSegments { get; } = [];

    public ObservableCollection<BatchSelectOption> PairingMethodOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> ProtocolOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> AvailableOutputFormats { get; } = [];
    public ObservableCollection<BatchSelectOption> SamsungVersionOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> HuaweiVersionOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> SeparatorOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> AfterCompletionOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> SortOptions { get; } = [];

    // ── Directories & Counts ──────────────────────────────────────

    [ObservableProperty]
    private string _inputDirectory = string.Empty;

    partial void OnInputDirectoryChanged(string value)
    {
        _openMergeInputFolderCommand?.NotifyCanExecuteChanged();
        OutputDirectory = string.Empty;

        if (!string.IsNullOrWhiteSpace(value) && !IsProcessing)
            _ = ScanChangedDirectoryAsync(value);
    }

    [ObservableProperty]
    private string _outputDirectory = string.Empty;

    partial void OnOutputDirectoryChanged(string value) =>
        _openMergeOutputFolderCommand?.NotifyCanExecuteChanged();

    [ObservableProperty]
    private int _totalPairsCount;

    [ObservableProperty]
    private int _standaloneImagesCount;

    [ObservableProperty]
    private int _standaloneVideosCount;

    [ObservableProperty]
    private double _mergeProgress;

    [ObservableProperty]
    private bool _isDiagnosticsExpanded;

    // ── Search / Sort / Filter ────────────────────────────────────

    [ObservableProperty]
    private string _searchFilterText = string.Empty;

    private DispatcherTimer? _searchDebounceTimer;

    partial void OnSearchFilterTextChanged(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            _searchDebounceTimer?.Stop();
            RefreshTaskView();
            return;
        }
        _searchDebounceTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _searchDebounceTimer.Tick -= OnSearchDebounceTick;
        _searchDebounceTimer.Tick += OnSearchDebounceTick;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnSearchDebounceTick(object? sender, EventArgs e)
    {
        _searchDebounceTimer?.Stop();
        RefreshTaskView();
    }

    [ObservableProperty]
    private int _sortIndex;

    partial void OnSortIndexChanged(int value)
    {
        if (value < 0) return;
        RefreshTaskView();
    }

    [ObservableProperty]
    private bool _sortDescending;

    partial void OnSortDescendingChanged(bool value)
    {
        OnPropertyChanged(nameof(SortDirectionSymbol));
        RefreshTaskView();
    }

    public Symbol SortDirectionSymbol => SortDescending ? Symbol.ArrowSortDown : Symbol.ArrowSortUp;

    [RelayCommand]
    private void ToggleSortDirection() => SortDescending = !SortDescending;

    [ObservableProperty]
    private ProcessStatus? _filterStatus;

    partial void OnFilterStatusChanged(ProcessStatus? value)
    {
        OnPropertyChanged(nameof(IsFilterActive));
        OnPropertyChanged(nameof(FilterBadgeText));
        RefreshTaskView();
    }

    public bool IsFilterActive => FilterStatus.HasValue;

    public string FilterBadgeText => FilterStatus switch
    {
        ProcessStatus.Pending => ResourceService.GetString("MergePage_Filter_Pending.Text"),
        ProcessStatus.Success => ResourceService.GetString("MergePage_Filter_Success.Text"),
        ProcessStatus.Failed => ResourceService.GetString("MergePage_Filter_Failed.Text"),
        _ => ResourceService.GetString("MergePage_Filter_All.Text")
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProblematicItemsAction))]
    private bool _hasProblematicItems;

    public bool ShowProblematicItemsAction => HasProblematicItems && !IsProcessing;

    [RelayCommand]
    public void ViewProblematicItems()
    {
        SearchFilterText = string.Empty;
        FilterStatus = ProcessStatus.Failed;
    }

    // ── Pairing & Protocol & Format ───────────────────────────────

    public int PairingMethodIndex
    {
        get => Math.Clamp(ScanSettingsMigration.MergeChoice(), 0, 2);
        set
        {
            if (value is < 0 or > 2) return;
            AppSettingsService.SetValue(nameof(PairingMethodIndex), value);
            OnPropertyChanged();
        }
    }

    public bool IsExperimentalDualFileEnabled =>
        AppSettingsService.GetValue(AppSettingsService.KeyEnableExperimentalMergeDualFile, false);

    public int SelectedModeIndex
    {
        get
        {
            int value = AppSettingsService.GetValue(nameof(SelectedModeIndex), 2);
            if (value == 0) return 2;
            if (!IsExperimentalDualFileEnabled && value is 7 or 8)
                return 2;
            return Math.Clamp(value, 1, IsExperimentalDualFileEnabled ? 8 : 6);
        }
        set
        {
            int clamped = Math.Clamp(value, 1, IsExperimentalDualFileEnabled ? 8 : 6);
            AppSettingsService.SetValue(nameof(SelectedModeIndex), clamped);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedProtocolOption));
            OnPropertyChanged(nameof(ShowSamsungVersion));
            OnPropertyChanged(nameof(ShowHuaweiVersion));
            RefreshAvailableOutputFormats(clamped);
            RefreshNamingPreview();
            LogService.Merge($"Merge protocol changed to index: {clamped}");
        }
    }

    public BatchSelectOption? SelectedProtocolOption
    {
        get => ProtocolOptions.FirstOrDefault(o => o.Id == SelectedModeIndex) ?? ProtocolOptions.FirstOrDefault();
        set
        {
            if (value != null && value.Id != SelectedModeIndex)
            {
                SelectedModeIndex = value.Id;
            }
        }
    }

    public bool ShowSamsungVersion => SelectedModeIndex == 5;
    public bool ShowHuaweiVersion => SelectedModeIndex == 6;

    public int SamsungVersionIndex
    {
        get => Math.Clamp(AppSettingsService.GetValue(nameof(SamsungVersionIndex), 1), 0, 1);
        set
        {
            if (value < 0) return; // ComboBox clears its selection while localized options are rebuilt.
            AppSettingsService.SetValue(nameof(SamsungVersionIndex), Math.Clamp(value, 0, 1));
            OnPropertyChanged();
        }
    }

    public int HuaweiVersionIndex
    {
        get => Math.Clamp(AppSettingsService.GetValue(nameof(HuaweiVersionIndex), 0), 0, 1);
        set
        {
            if (value < 0) return; // ComboBox clears its selection while localized options are rebuilt.
            AppSettingsService.SetValue(nameof(HuaweiVersionIndex), Math.Clamp(value, 0, 1));
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private BatchSelectOption? _selectedOutputFormat;

    partial void OnSelectedOutputFormatChanged(BatchSelectOption? value)
    {
        if (value != null && value.Id != OutputFormatIndex)
        {
            OutputFormatIndex = value.Id;
        }
    }

    public int OutputFormatIndex
    {
        get
        {
            int raw = AppSettingsService.GetValue(nameof(OutputFormatIndex), 0);
            return ProtocolFormatMatrix.IsAvailable(SelectedModeIndex, raw)
                ? raw
                : ProtocolFormatMatrix.GetDefaultFormat(SelectedModeIndex);
        }
        set
        {
            int effective = ProtocolFormatMatrix.IsAvailable(SelectedModeIndex, value)
                ? value
                : ProtocolFormatMatrix.GetDefaultFormat(SelectedModeIndex);
            AppSettingsService.SetValue(nameof(OutputFormatIndex), effective);
            if (SelectedOutputFormat?.Id != effective)
                SelectedOutputFormat = AvailableOutputFormats.FirstOrDefault(f => f.Id == effective);
            OnPropertyChanged();
        }
    }

    // ── Custom Naming Template ────────────────────────────────────

    public int NamingRuleIndex => 2;

    public string CustomNamingPattern
    {
        get => AppSettingsService.GetValue(nameof(CustomNamingPattern), "{name}");
        set
        {
            AppSettingsService.SetValue(nameof(CustomNamingPattern), value);
            OnPropertyChanged();
            RefreshNamingPreview();
        }
    }

    public int NamingSeparatorIndex
    {
        get => Math.Clamp(AppSettingsService.GetValue(nameof(NamingSeparatorIndex), 0), 0, SeparatorChars.Length - 1);
        set
        {
            if (value < 0) return; // ComboBox clears its selection while localized options are rebuilt.
            AppSettingsService.SetValue(nameof(NamingSeparatorIndex), Math.Clamp(value, 0, SeparatorChars.Length - 1));
            OnPropertyChanged();
            SyncSegmentsToTemplate();
        }
    }

    public string NamingSeparator => SeparatorChars[NamingSeparatorIndex];
    public bool IsNamingEmpty => NamingSegments.Count == 0;

    [ObservableProperty]
    private string _namingPreviewText = string.Empty;

    [ObservableProperty]
    private bool _hasInvalidNamingPreview;

    public void LoadSegmentsFromTemplate()
    {
        NamingSegments.Clear();
        if (string.IsNullOrWhiteSpace(CustomNamingPattern))
            CustomNamingPattern = "{name}";

        var segments = LivePhotoMergeService.ParseNamingPattern(CustomNamingPattern);
        var sepSet = new HashSet<char> { '_', '-', ' ', '+' };
        foreach (var seg in segments)
        {
            if (seg.Type == NamingSegmentType.Literal &&
                !string.IsNullOrEmpty(seg.Format) &&
                seg.Format.All(c => sepSet.Contains(c)))
            {
                continue;
            }
            NamingSegments.Add(seg);
        }
        SyncSegmentsToTemplate();
    }

    public void SyncSegmentsToTemplate()
    {
        var parts = NamingSegments
            .Select(s => s.ToTemplateString())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        string template = string.Join(NamingSeparator, parts);
        AppSettingsService.SetValue(nameof(CustomNamingPattern), template);
        OnPropertyChanged(nameof(CustomNamingPattern));
        OnPropertyChanged(nameof(IsNamingEmpty));
        RefreshNamingPreview();
    }

    public void RefreshNamingPreview()
    {
        try
        {
            HasInvalidNamingPreview = false;
            string sampleBaseName = Tasks.FirstOrDefault()?.BaseName ?? ResourceService.GetString("NamingPreview_PlaceholderName");
            NamingPreviewText = LivePhotoMergeService.RenderNamingTemplate(
                CustomNamingPattern, sampleBaseName, SelectedModeIndex, 1);
        }
        catch
        {
            HasInvalidNamingPreview = true;
            NamingPreviewText = ResourceService.GetString("NamingPreview_InvalidTemplate");
        }
    }

    public void AddNamingSegment(NamingSegmentType type, string format = "")
    {
        if (!CanEditSelectedMode) return;
        NamingSegments.Add(new NamingSegment(type, format));
        SyncSegmentsToTemplate();
    }

    public void RemoveNamingSegment(NamingSegment segment)
    {
        if (!CanEditSelectedMode) return;
        if (NamingSegments.Remove(segment))
            SyncSegmentsToTemplate();
    }

    public void MoveNamingSegment(NamingSegment segment, int delta)
    {
        if (!CanEditSelectedMode) return;
        int idx = NamingSegments.IndexOf(segment);
        int target = idx + delta;
        if (idx < 0 || target < 0 || target >= NamingSegments.Count) return;
        NamingSegments.Move(idx, target);
        SyncSegmentsToTemplate();
    }

    public void MoveNamingSegmentTo(int oldIndex, int newIndex)
    {
        if (!CanEditSelectedMode) return;
        if (oldIndex < 0 || oldIndex >= NamingSegments.Count ||
            newIndex < 0 || newIndex >= NamingSegments.Count ||
            oldIndex == newIndex)
            return;
        NamingSegments.Move(oldIndex, newIndex);
        SyncSegmentsToTemplate();
    }

    public void ApplyNamingPreset(string key)
    {
        if (!CanEditSelectedMode) return;
        if (!PresetTemplates.TryGetValue(key, out string? template)) return;
        CustomNamingPattern = template;
        LoadSegmentsFromTemplate();
    }

    public void ClearNamingSegments()
    {
        if (!CanEditSelectedMode) return;
        NamingSegments.Clear();
        SyncSegmentsToTemplate();
    }

    public void ResetNamingSegments()
    {
        if (!CanEditSelectedMode) return;
        CustomNamingPattern = "{name}";
        LoadSegmentsFromTemplate();
    }

    // ── Overwrite & Post-Completion ───────────────────────────────

    public bool OverwriteExisting
    {
        get => AppSettingsService.GetValue("MergeOverwriteExisting", false);
        set
        {
            AppSettingsService.SetValue("MergeOverwriteExisting", value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(OverwriteStatusText));
        }
    }

    public string OverwriteStatusText => OverwriteExisting
        ? ResourceService.GetString("MergePage_ToggleOn")
        : ResourceService.GetString("MergePage_ToggleOff");

    public int AfterCompletionActionIndex
    {
        get => Math.Clamp(AppSettingsService.GetValue("MergeAfterCompletionActionIndex", 0), 0, 2);
        set
        {
            if (value < 0) return; // ComboBox clears its selection while localized options are rebuilt.
            AppSettingsService.SetValue("MergeAfterCompletionActionIndex", Math.Clamp(value, 0, 2));
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOriginalDirSectionVisible));
        }
    }

    public bool IsOriginalDirSectionVisible => AfterCompletionActionIndex == 1;

    public string OriginalDirectory
    {
        get => AppSettingsService.GetValue("MergeOriginalDirectory", string.Empty);
        set
        {
            AppSettingsService.SetValue("MergeOriginalDirectory", value);
            OnPropertyChanged();
            _openMergeOriginalDirCommand?.NotifyCanExecuteChanged();
        }
    }

    public void MarkOriginalDirectoryUserSet() => _originalDirectoryUserSet = true;

    public void AutoFillOriginalDirectory()
    {
        if (_originalDirectoryUserSet) return;
        if (string.IsNullOrWhiteSpace(OutputDirectory)) return;
        OriginalDirectory = Path.Combine(OutputDirectory, ResourceService.GetString("OriginalDir_SubfolderName"));
    }

    // ── Computed Statistics & Footer Properties ───────────────────

    public int PendingCount => Tasks.Count(t => t.Status == ProcessStatus.Pending);
    public int ProcessingCount => Tasks.Count(t => t.Status == ProcessStatus.Processing);
    public int SuccessCount => Tasks.Count(t => t.Status == ProcessStatus.Success);
    public int FailedCount => Tasks.Count(t => t.Status == ProcessStatus.Failed);
    public int CancelledCount => Tasks.Count(t => t.Status == ProcessStatus.Cancelled || t.IsCancelled);
    public int ScanDiagnosticsCount => ScanDiagnostics.Count;
    public bool HasScanDiagnostics => ScanDiagnostics.Count > 0;

    public string ScanStatsText => Tasks.Count > 0 || ScanDiagnostics.Count > 0
        ? $"{ResourceService.Format("QueueStats_Tasks", Tasks.Count)}  |  {ResourceService.Format("QueueStats_Unselected", ScanDiagnostics.Count)}"
        : string.Empty;

    public string ElapsedTimeText
    {
        get
        {
            if (IsProcessing || _stopwatch.Elapsed.TotalSeconds > 0)
                return ResourceService.Format("MergePage_StatusElapsed", _stopwatch.Elapsed.ToString(@"mm\:ss"));
            if (IsScanning || ScanStopwatch.Elapsed.TotalSeconds > 0)
                return ResourceService.Format("MergePage_StatusScanElapsed", ScanStopwatch.Elapsed.ToString(@"mm\:ss"));
            return ResourceService.GetString("MergePage_StatusElapsedIdle");
        }
    }

    public double FooterProgressValue
    {
        get
        {
            if (IsScanning)
                return _mergeLocalScanTotal > 0 ? (_mergeLocalScanProcessed * 100.0 / _mergeLocalScanTotal) : 0;
            if (_mergeLocalScanTotal > 0 && !IsProcessing && !_mergeDone)
                return 100.0;
            return MergeProgress;
        }
    }

    public string FooterStatusText
    {
        get
        {
            if (IsScanning)
                return _scanCancelledByUser
                    ? ResourceService.GetString("Status_ScanCancelling")
                    : ScanProgressStatusText;

            if (IsProcessing)
            {
                if (_cancelledByUser) return ResourceService.GetString("Status_Stopping");
                if (IsPaused) return ResourceService.GetString("Status_Paused");
                if (_isPausing) return ResourceService.GetString("Status_Pausing");
                return ProcessingStatusText;
            }

            if (_mergeStoppedByUser) return ResourceService.GetString("Status_StoppedSimple");
            if (_mergeDone && Progress >= 100) return ResourceService.GetString("Status_DoneSimple");
            return Status;
        }
    }

    public bool ShowFooterTotal => TotalPairsCount > 0;
    public bool ShowFooterSuccess => SuccessCount > 0;
    public bool ShowFooterFailed => FailedCount > 0;
    public bool ShowFooterUnprocessed => !_mergeStoppedByUser && PendingCount > 0;
    public bool ShowFooterCancelled => _mergeStoppedByUser && CancelledCount > 0;

    public string ScanButtonText => IsScanning
        ? ResourceService.GetString("MergePage_DynamicCancelText")
        : ResourceService.GetString("MergePage_DynamicScanText");

    public override string ActionBtnText
    {
        get
        {
            if (IsProcessing)
                return _cancelledByUser
                    ? ResourceService.GetString("Btn_Stopping")
                    : ResourceService.GetString("Btn_Stop");
            return ResourceService.GetString("Btn_StartMerge");
        }
    }

    public Symbol ActionBtnSymbol => IsProcessing ? Symbol.Stop : Symbol.Play;
    public override bool IsProcessingAllowed => !IsScanning && Tasks.Count > 0;
    public bool CanEditSelectedMode => !IsProcessing;
    public override bool CanEditOutputConfiguration => !IsProcessing;

    public IAsyncRelayCommand OpenMergeInputFolderCommand =>
        _openMergeInputFolderCommand ??= new AsyncRelayCommand(OpenMergeInputFolderAsync, () => DirectoryHelper.CanOpenFolder(InputDirectory));

    public IAsyncRelayCommand OpenMergeOutputFolderCommand =>
        _openMergeOutputFolderCommand ??= new AsyncRelayCommand(OpenMergeOutputFolderAsync, () => !string.IsNullOrWhiteSpace(OutputDirectory));

    public IAsyncRelayCommand OpenMergeOriginalDirCommand =>
        _openMergeOriginalDirCommand ??= new AsyncRelayCommand(OpenMergeOriginalDirAsync, () => !string.IsNullOrWhiteSpace(OriginalDirectory));

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsProcessing))
        {
            OnPropertyChanged(nameof(CanEditSelectedMode));
            OnPropertyChanged(nameof(ActionBtnSymbol));
            OnPropertyChanged(nameof(ShowProblematicItemsAction));
        }
    }

    // ── Option Builders & Settings/Language Sync ──────────────────

    private void RebuildOptionLists()
    {
        PairingMethodOptions.Clear();
        (int Id, string NameKey, string HintKey)[] pairSpecs =
        [
            (0, "MergePage_Pairing_Filename.Content", "MergePage_Pairing_Filename_Hint"),
            (1, "MergePage_Pairing_Apple.Content", "MergePage_Pairing_Apple_Hint"),
            (2, "MergePage_Pairing_Vivo.Content", "MergePage_Pairing_Vivo_Hint"),
        ];
        foreach (var (id, nameKey, hintKey) in pairSpecs)
        {
            PairingMethodOptions.Add(new BatchSelectOption
            {
                Id = id,
                DisplayName = ResourceService.GetString(nameKey),
                Hint = ResolveHint(hintKey),
                HasWarning = nameKey == "MergePage_Pairing_Vivo.Content"
            });
        }

        RebuildProtocolOptions();

        SamsungVersionOptions.Clear();
        SamsungVersionOptions.Add(new BatchSelectOption { Id = 0, DisplayName = "mpv2" });
        SamsungVersionOptions.Add(new BatchSelectOption { Id = 1, DisplayName = "mpv3" });

        HuaweiVersionOptions.Clear();
        HuaweiVersionOptions.Add(new BatchSelectOption { Id = 0, DisplayName = "Huawei v6" });
        HuaweiVersionOptions.Add(new BatchSelectOption { Id = 1, DisplayName = "Honor v2" });

        SeparatorOptions.Clear();
        string[] sepKeys =
        [
            "MergePage_NamingTemplate_Separator_Underscore.Content",
            "MergePage_NamingTemplate_Separator_Dash.Content",
            "MergePage_NamingTemplate_Separator_Space.Content",
            "MergePage_NamingTemplate_Separator_Plus.Content",
            "MergePage_NamingTemplate_Separator_None.Content"
        ];
        for (int i = 0; i < sepKeys.Length; i++)
            SeparatorOptions.Add(new BatchSelectOption { Id = i, DisplayName = ResourceService.GetString(sepKeys[i]) });

        AfterCompletionOptions.Clear();
        string[] afterKeys =
        [
            "MergePage_AfterCompletion_NoAction.Content",
            "MergePage_AfterCompletion_MoveToDir.Content",
            "MergePage_AfterCompletion_RecycleBin.Content"
        ];
        for (int i = 0; i < afterKeys.Length; i++)
            AfterCompletionOptions.Add(new BatchSelectOption { Id = i, DisplayName = ResourceService.GetString(afterKeys[i]) });

        SortOptions.Clear();
        string[] sortKeys =
        [
            "MergePage_Sort_Name.Content",
            "MergePage_Sort_TotalSize.Content",
            "MergePage_Sort_ImageSize.Content",
            "MergePage_Sort_VideoSize.Content",
            "MergePage_Sort_Date.Content"
        ];
        for (int i = 0; i < sortKeys.Length; i++)
            SortOptions.Add(new BatchSelectOption { Id = i, DisplayName = ResourceService.GetString(sortKeys[i]) });
    }

    private void RebuildProtocolOptions()
    {
        ProtocolOptions.Clear();
        (int Id, string NameKey, string HintKey)[] baseSpecs =
        [
            (1, "MergePage_Protocol_V1.Content", "MergePage_Protocol_V1_Hint"),
            (2, "MergePage_Protocol_V2.Content", "MergePage_Protocol_V2_Hint"),
            (3, "MergePage_Protocol_Oppo.Content", "MergePage_Protocol_Oppo_Hint"),
            (4, "MergePage_Protocol_Vivo.Content", "MergePage_Protocol_Vivo_Hint"),
            (5, "MergePage_Protocol_Samsung.Content", "MergePage_Protocol_Samsung_Hint"),
            (6, "MergePage_Protocol_Huawei.Content", "MergePage_Protocol_Huawei_Hint"),
        ];
        foreach (var (id, nameKey, hintKey) in baseSpecs)
        {
            ProtocolOptions.Add(new BatchSelectOption
            {
                Id = id,
                DisplayName = ResourceService.GetString(nameKey),
                Hint = ResolveHint(hintKey)
            });
        }

        if (IsExperimentalDualFileEnabled)
        {
            ProtocolOptions.Add(new BatchSelectOption
            {
                Id = 7,
                DisplayName = ResourceService.GetString("MergePage_Protocol_Apple.Content"),
                Hint = ResolveHint("MergePage_Protocol_Apple_Hint")
            });
            ProtocolOptions.Add(new BatchSelectOption
            {
                Id = 8,
                DisplayName = ResourceService.GetString("MergePage_Protocol_VivoLegacy.Content"),
                Hint = ResolveHint("MergePage_Protocol_VivoLegacy_Hint")
            });
        }

        OnPropertyChanged(nameof(SelectedModeIndex));
        OnPropertyChanged(nameof(SelectedProtocolOption));
        OnPropertyChanged(nameof(ShowSamsungVersion));
        OnPropertyChanged(nameof(ShowHuaweiVersion));
    }

    public void RefreshAvailableOutputFormats(int protocolIndex)
    {
        int[] available = ProtocolFormatMatrix.GetAvailableFormats(protocolIndex);
        AvailableOutputFormats.Clear();
        foreach (int formatIndex in available)
            AvailableOutputFormats.Add(CreateMergeFormatOption(formatIndex, protocolIndex));

        int persistedFormat = AppSettingsService.GetValue(nameof(OutputFormatIndex), 0);
        int targetFormat = available.Contains(persistedFormat)
            ? persistedFormat
            : ProtocolFormatMatrix.GetDefaultFormat(protocolIndex);

        if (targetFormat != persistedFormat)
            OutputFormatIndex = targetFormat;
        else
            SelectedOutputFormat = AvailableOutputFormats.FirstOrDefault(f => f.Id == targetFormat);

        OnPropertyChanged(nameof(OutputFormatIndex));
    }

    private static BatchSelectOption CreateMergeFormatOption(int formatIndex, int protocolIndex)
    {
        bool isDualFile = protocolIndex is 7 or 8;
        string nameKey = isDualFile
            ? formatIndex switch
            {
                ProtocolFormatMatrix.FormatJpgMp4 => "SplitPage_OutputFormat_JpgMp4.Content",
                ProtocolFormatMatrix.FormatJpgMov => "SplitPage_OutputFormat_JpgMov.Content",
                ProtocolFormatMatrix.FormatHeicMov => "SplitPage_OutputFormat_HeicMov.Content",
                _ => string.Empty
            }
            : formatIndex switch
            {
                ProtocolFormatMatrix.FormatJpgMp4 => "MergePage_OutputFormat_JPEG_MP4.Content",
                ProtocolFormatMatrix.FormatJpgMov => "MergePage_OutputFormat_JPEG_MOV.Content",
                ProtocolFormatMatrix.FormatHeicMp4 => "MergePage_OutputFormat_HEIC_MP4.Content",
                ProtocolFormatMatrix.FormatHeicMov => "MergePage_OutputFormat_HEIC_MOV.Content",
                ProtocolFormatMatrix.FormatHeicMp4H265 => "MergePage_OutputFormat_HEIC_MP4_H265.Content",
                _ => string.Empty
            };

        string hintKey = isDualFile
            ? formatIndex switch
            {
                ProtocolFormatMatrix.FormatJpgMp4 => "SplitPage_FormatHint_JpgMp4",
                ProtocolFormatMatrix.FormatJpgMov => "SplitPage_FormatHint_JpgMov",
                ProtocolFormatMatrix.FormatHeicMov => "SplitPage_FormatHint_HeicMov",
                _ => string.Empty
            }
            : formatIndex switch
            {
                ProtocolFormatMatrix.FormatJpgMp4 => "MergePage_FormatHint_BestCompat",
                ProtocolFormatMatrix.FormatJpgMov => "MergePage_FormatHint_GoodCompat",
                ProtocolFormatMatrix.FormatHeicMp4 => "MergePage_FormatHint_Efficient",
                ProtocolFormatMatrix.FormatHeicMov => "SplitPage_FormatHint_HeicMov",
                ProtocolFormatMatrix.FormatHeicMp4H265 => "MergePage_FormatHint_HEVC",
                _ => string.Empty
            };

        string fallback = formatIndex >= 0 && formatIndex < ProtocolFormatMatrix.FormatNames.Length
            ? ProtocolFormatMatrix.FormatNames[formatIndex]
            : string.Empty;

        string name = ResourceService.GetString(nameKey);
        if (string.IsNullOrWhiteSpace(name) || name == nameKey)
            name = fallback;

        return new BatchSelectOption
        {
            Id = formatIndex,
            DisplayName = name,
            Hint = ResolveHint(hintKey),
            HasWarning = false
        };
    }

    private static string ResolveHint(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return string.Empty;
        string val = ResourceService.GetString(key);
        return val == key ? string.Empty : val;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsExperimentalMergeDualFileEnabled))
        {
            UiDispatcher.Post(() =>
            {
                RebuildProtocolOptions();
                RefreshAvailableOutputFormats(SelectedModeIndex);
            });
        }
    }

    private void OnLanguageChanged(object? sender, string _)
    {
        UiDispatcher.Post(() =>
        {
            // Re-select the same entries after replacing the localized items.
            int sortIndex = SortIndex;
            RebuildOptionLists();
            SortIndex = sortIndex;
            OnPropertyChanged(nameof(SortIndex));
            OnPropertyChanged(nameof(NamingSeparatorIndex));
            OnPropertyChanged(nameof(AfterCompletionActionIndex));
            OnPropertyChanged(nameof(SamsungVersionIndex));
            OnPropertyChanged(nameof(HuaweiVersionIndex));
            OnPropertyChanged(nameof(PairingMethodIndex));
            RefreshAvailableOutputFormats(SelectedModeIndex);
            if (NamingSegments.Count > 0)
                LoadSegmentsFromTemplate();
            RefreshNamingPreview();
            OnPropertyChanged(nameof(ScanButtonText));
            OnPropertyChanged(nameof(ActionBtnText));
            OnPropertyChanged(nameof(SecondaryBtnText));
            OnPropertyChanged(nameof(OverwriteStatusText));
            OnPropertyChanged(nameof(FilterBadgeText));
            NotifyStatsChanged();
        });
    }

    private void OnSettingsCleared()
    {
        UiDispatcher.Post(() =>
        {
            RebuildProtocolOptions();
            RefreshAvailableOutputFormats(SelectedModeIndex);
            OnPropertyChanged(nameof(PairingMethodIndex));
            OnPropertyChanged(nameof(SamsungVersionIndex));
            OnPropertyChanged(nameof(HuaweiVersionIndex));
            OnPropertyChanged(nameof(OverwriteExisting));
            OnPropertyChanged(nameof(OverwriteStatusText));
            OnPropertyChanged(nameof(AfterCompletionActionIndex));
            OnPropertyChanged(nameof(IsOriginalDirSectionVisible));
            OnPropertyChanged(nameof(OriginalDirectory));
            LoadSegmentsFromTemplate();
        });
    }

    // ── Collections & Projection ──────────────────────────────────

    private void OnScanDiagnosticsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        int first = Math.Max(0, change.NewStartingIndex >= 0 ? change.NewStartingIndex : change.OldStartingIndex);
        int end = change.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Replace
            ? Math.Min(ScanDiagnostics.Count, first + (change.NewItems?.Count ?? 0))
            : ScanDiagnostics.Count;
        for (int i = first; i < end; i++)
            ScanDiagnostics[i].Index = i + 1;

        OnPropertyChanged(nameof(HasScanDiagnostics));
        OnPropertyChanged(nameof(ScanDiagnosticsCount));
        OnPropertyChanged(nameof(ScanStatsText));
        UpdateIsQueueEmpty(Tasks.Count + ScanDiagnostics.Count);
    }

    private void OnTasksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs change)
    {
        OnPropertyChanged(nameof(ScanStatsText));
        if (!IsProcessing && !IsScanning && change.NewItems is not null &&
            change.NewItems.OfType<MergeTaskItem>().Any(t => t.Status == ProcessStatus.Pending))
        {
            _mergeDone = false;
            _mergeStoppedByUser = false;
            SetStatus("Status_Ready");
            OnPropertyChanged(nameof(ActionBtnText));
            NotifyStatsChanged();
        }
        RefreshTaskView();
        RefreshNamingPreview();
        UpdateIsQueueEmpty(Tasks.Count + ScanDiagnostics.Count);
    }

    private void ClearVisibleScanLists()
    {
        if (_displayUpdater != null) _displayUpdater.ClearImmediately();
        else DisplayTasks.Clear();
        if (_diagnosticsUpdater != null) _diagnosticsUpdater.ClearImmediately();
        else ScanDiagnostics.Clear();
    }

    private void UpdateScanDiagnostics(IEnumerable<ScanDiagnosticItem> items)
    {
        var existing = ScanDiagnostics.ToLookup(d => (d.PrimaryPath, d.DiagnosticCode, d.GroupKey));
        var snapshot = items.Select(row => existing[(row.PrimaryPath, row.DiagnosticCode, row.GroupKey)]
            .FirstOrDefault(old => old.HasSameContent(row)) ?? row).ToArray();
        _diagnosticsUpdater ??= new CollectionViewUpdater<ScanDiagnosticItem>(ScanDiagnostics, action =>
        {
            UiDispatcher.Post(action);
            return true;
        });
        _diagnosticsUpdater.Request(() => snapshot, publishAtomically: IsScanning);
    }

    private void RefreshTaskView(bool final = false)
    {
        _displayUpdater ??= new CollectionViewUpdater<MergeTaskItem>(DisplayTasks, action =>
        {
            UiDispatcher.Post(action);
            return true;
        });
        _displayUpdater.Request(() => BuildTaskView(sort: final || !IsScanning), publishAtomically: IsScanning);
    }

    private async Task AwaitDisplayRefreshAsync()
    {
        Task? current;
        Task? diagnostics;
        do
        {
            current = _displayUpdater?.Completion;
            diagnostics = _diagnosticsUpdater?.Completion;
            if (current != null) await current.ConfigureAwait(true);
            if (diagnostics != null) await diagnostics.ConfigureAwait(true);
        } while (current != _displayUpdater?.Completion || diagnostics != _diagnosticsUpdater?.Completion);
    }

    private IReadOnlyList<MergeTaskItem> BuildTaskView(bool sort)
    {
        var source = Tasks.ToList();
        IEnumerable<MergeTaskItem> query = source;

        if (!string.IsNullOrWhiteSpace(SearchFilterText))
        {
            string s = SearchFilterText.Trim();
            query = query.Where(t =>
                t.ImageFileName.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                t.VideoFileName.Contains(s, StringComparison.OrdinalIgnoreCase));
        }

        if (FilterStatus.HasValue)
            query = query.Where(t => t.Status == FilterStatus.Value);

        query = !sort ? query : SortIndex switch
        {
            0 => SortDescending
                ? query.OrderByDescending(t => t.ImageFileName, StringComparer.OrdinalIgnoreCase)
                : query.OrderBy(t => t.ImageFileName, StringComparer.OrdinalIgnoreCase),
            1 => SortDescending
                ? query.OrderByDescending(t => t.TotalSizeBytes)
                : query.OrderBy(t => t.TotalSizeBytes),
            2 => SortDescending
                ? query.OrderByDescending(t => t.ImageSizeBytes)
                : query.OrderBy(t => t.ImageSizeBytes),
            3 => SortDescending
                ? query.OrderByDescending(t => t.VideoSizeBytes)
                : query.OrderBy(t => t.VideoSizeBytes),
            4 => SortDescending
                ? query.OrderByDescending(t => t.DateTaken)
                : query.OrderBy(t => t.DateTaken),
            _ => query
        };

        return query.ToList();
    }

    private void NotifyStatsChanged()
    {
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(ProcessingCount));
        OnPropertyChanged(nameof(SuccessCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(CancelledCount));
        OnPropertyChanged(nameof(ElapsedTimeText));
        OnPropertyChanged(nameof(ScanStatsText));
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(ShowFooterTotal));
        OnPropertyChanged(nameof(ShowFooterSuccess));
        OnPropertyChanged(nameof(ShowFooterFailed));
        OnPropertyChanged(nameof(ShowFooterUnprocessed));
        OnPropertyChanged(nameof(ShowFooterCancelled));
        OnPropertyChanged(nameof(ShowProblematicItemsAction));
    }

    // ── Scan Pipeline ─────────────────────────────────────────────

    private async Task ScanChangedDirectoryAsync(string directory)
    {
        try
        {
            OutputDirectory = Path.Combine(directory, ResourceService.GetString("OutputDir_LivePhotos"));
            AutoFillOriginalDirectory();
            await ScanInputsAsync([directory], Array.Empty<string>(), replace: true, clearExisting: true);
        }
        catch (Exception error) when (LivePhotoScanSupport.CanReportOperationFailure(error))
        {
            ReportImportFailure(error, directory);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ScanDirectoryAsync()
    {
        if (!TryGuardScanClick() || IsProcessing) return;
        if (IsScanning)
        {
            CancelScanning();
            SetStatus("Status_ScanCancelling");
            return;
        }
        if (string.IsNullOrWhiteSpace(InputDirectory))
        {
            await ShowNoInputDirectoryDialogAsync("Merge");
            return;
        }
        if (!Directory.Exists(InputDirectory))
        {
            await ShowInvalidInputDirectoryDialogAsync();
            return;
        }
        if (string.IsNullOrWhiteSpace(OutputDirectory))
            OutputDirectory = Path.Combine(InputDirectory, ResourceService.GetString("OutputDir_LivePhotos"));
        AutoFillOriginalDirectory();
        await ScanInputsAsync([InputDirectory], Array.Empty<string>(), replace: true);
    }

    public Task ImportStorageItemsAsync(IReadOnlyList<string> folderPaths, IReadOnlyList<string> filePaths, bool replace = false)
        => ScanInputsAsync(folderPaths, filePaths, replace, clearExisting: replace);

    public void ReportImportFailure(Exception error, string path = "")
    {
        LogService.Merge($"Import failed: {error}", LogLevel.Error, error);
        ScanDiagnostics.Add(ScanDiagnosticItem.FromDiagnostic(
            LivePhotoScanSupport.Failure(path, error, "ScanOperationFailed", stage: ScanDiagnosticStage.Capability)));
        SetStatus("ScanStatus_Failed");
    }

    private Task ScanInputsAsync(IReadOnlyList<string> folderPaths, IReadOnlyList<string> filePaths, bool replace, bool clearExisting = false)
    {
        string[] directories = folderPaths.ToArray();
        string[] files = filePaths.ToArray();
        if (directories.Length == 0 && files.Length == 0) return Task.CompletedTask;

        LogService.Merge($"Merge scan request: replace={replace}, previousRows={Tasks.Count}, directory={directories.FirstOrDefault()}, explicitFiles={files.Length}");
        return RunScanRequestAsync(replace, request => ExecuteScanInputsAsync(directories, files, replace, request), clearExisting);
    }

    private async Task ExecuteScanInputsAsync(
        IReadOnlyList<string> folderPaths,
        IReadOnlyList<string> filePaths,
        bool replace,
        ScanRequestQueue.Request request)
    {
        if (BatchWorkCoordinator.Instance.IsClosing || IsProcessing || _isCleaningUp || !request.IsCurrent) return;

        var scanTiming = Stopwatch.StartNew();
        var oldTasks = Tasks.ToList();
        var oldPending = oldTasks.Where(t => t.Status != ProcessStatus.Success).ToList();

        string[] retainedFiles = replace
            ? Array.Empty<string>()
            : LivePhotoScanSupport.RetainSelections(
                (_lastScanScope?.ExplicitFiles ?? Array.Empty<string>())
                .Concat(oldPending.SelectMany(t => new[] { t.ImagePath, t.VideoPath })))
            .ToArray();

        var inputDirs = folderPaths
            .Concat(!replace ? _lastScanScope?.InputDirectories ?? Array.Empty<string>() : Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        string? excludedDir = null;
        if (!string.IsNullOrWhiteSpace(OutputDirectory))
        {
            string normalizedOut = Path.TrimEndingDirectorySeparator(Path.GetFullPath(OutputDirectory));
            if (!inputDirs.Any(d => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)), normalizedOut, StringComparison.OrdinalIgnoreCase)))
                excludedDir = normalizedOut;
        }

        var options = new MergeScanOptions
        {
            InputDirectories = inputDirs,
            ExplicitFiles = filePaths.Concat(retainedFiles).ToArray(),
            ExcludedDirectory = excludedDir,
            Mode = PairingMethodIndex switch { 1 => PairingMode.Cid, 2 => PairingMode.Vivo, _ => PairingMode.Name },
            RequireSourcePair = false,
            Recursive = AppSettingsService.GetValue("IsRecursiveScanEnabled", false)
        };
        _lastScanScope = options;

        IsScanning = true;
        CancellationToken token = GetScanningToken(request.Token);
        BeginScanSession();
        SetStatus("Status_Scanning");

        try
        {
            if (replace)
                ThumbnailCacheService.Instance.AdvanceGeneration();
            var reporter = CreateScanProgressReporter();
            var result = await Task.Run(() => LivePhotoMergeScanService.ScanAsync(options, token, reporter), token);

            if (!request.IsCurrent) return;
            if (result.Status == ScanOperationStatus.Cancelled || token.IsCancellationRequested)
            {
                ClearCancelledScanResults();
                return;
            }

            var stagedTasks = await Task.Run(() => result.Pairs.ToDictionary(pair =>
            {
                if (!request.IsCurrent) throw new OperationCanceledException();
                return pair.ImagePath;
            }, CreateScanTask, StringComparer.OrdinalIgnoreCase), CancellationToken.None);

            if (!request.IsCurrent) return;

            BeginScanPresentation();
            CancellationToken commitToken = result.Status == ScanOperationStatus.Cancelled ? CancellationToken.None : token;

            await ApplyScanResultAsync(() =>
            {
                static bool SamePair(MergeTaskItem task, LivePhotoFilePairInfo pair) =>
                    string.Equals(task.ImagePath, pair.ImagePath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(task.VideoPath, pair.VideoPath, StringComparison.OrdinalIgnoreCase);

                var diagnostics = result.Diagnostics.ToList();
                var updated = replace
                    ? new List<MergeTaskItem>()
                    : oldTasks.Where(t => t.Status == ProcessStatus.Success).ToList();

                var oldByPath = oldTasks
                    .SelectMany(task => new[] { (Path: task.ImagePath, Task: task), (Path: task.VideoPath, Task: task) })
                    .ToLookup(x => x.Path, x => x.Task, StringComparer.OrdinalIgnoreCase);

                foreach (var pair in result.Pairs)
                {
                    var overlapping = oldByPath[pair.ImagePath].Concat(oldByPath[pair.VideoPath]);
                    if (!replace && overlapping.Any(t => SamePair(t, pair) && t.Status == ProcessStatus.Success)) continue;
                    if (!replace && overlapping.Any(t => !SamePair(t, pair)))
                    {
                        diagnostics.Add(QueueConflict(pair.ImagePath, [pair.VideoPath]));
                        continue;
                    }
                    var row = stagedTasks.TryGetValue(pair.ImagePath, out var staged) ? staged : CreateScanTask(pair);
                    row.SelectionScope = pair.SelectionScope;
                    row.SelectionIntent = pair.SelectionIntent;
                    updated.Add(row);
                }

                if (!replace)
                {
                    var retainedTasks = updated.ToHashSet();
                    foreach (var task in oldPending.Where(t => !retainedTasks.Contains(t)))
                    {
                        if (!diagnostics.Any(d => d.PrimaryPath == task.ImagePath || d.RelatedPaths.Contains(task.ImagePath, StringComparer.OrdinalIgnoreCase)))
                            diagnostics.Add(QueueConflict(task.ImagePath, [task.VideoPath]));
                    }
                }

                var touched = options.ExplicitFiles!
                    .Concat(result.Pairs.SelectMany(p => new[] { p.ImagePath, p.VideoPath }))
                    .Concat(diagnostics.SelectMany(d => d.RelatedPaths.Prepend(d.PrimaryPath)))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var retained = replace
                    ? new List<ScanDiagnosticItem>()
                    : ScanDiagnostics.Where(d => !touched.Contains(d.PrimaryPath)).ToList();

                retained.AddRange(diagnostics.Select(ScanDiagnosticItem.FromDiagnostic));
                UpdateScanDiagnostics(retained);

                for (int i = 0; i < updated.Count; i++)
                    updated[i].Index = i + 1;

                Tasks.ReplaceRangeIfChanged(updated);
                RefreshTaskView(final: true);

                if (Tasks.Count == 0 && retained.Count > 0)
                    IsDiagnosticsExpanded = true;

                TotalPairsCount = Tasks.Count;
                StandaloneImagesCount = retained.Count(d => d.DiagnosticCode == "UnmatchedImage");
                StandaloneVideosCount = retained.Count(d => d.DiagnosticCode == "UnmatchedVideo");
                _mergeDone = false;
                _mergeStoppedByUser = false;
                MergeProgress = Progress = 0;
                ProgressText = $"0/{TotalPairsCount}";
                FlushPendingScanProgress();
                NotifyStatsChanged();
            }, commitToken, () => request.IsCurrent);

            await AwaitScanPresentationAsync(AwaitDisplayRefreshAsync, commitToken);
            if (!request.IsCurrent) return;

            LogService.Merge($"Merge scan done: pairs={Tasks.Count}, diagnostics={ScanDiagnostics.Count}, totalMs={scanTiming.ElapsedMilliseconds}");
            if (Tasks.Count == 0 && ScanDiagnostics.Count > 0)
                LocalInsights.RecordScanOnlyBlocked("Merge", ScanDiagnostics.Select(d => d.DiagnosticCode), scanTiming.ElapsedMilliseconds);

            await ApplyScanResultAsync(() =>
            {
                if (result.Status == ScanOperationStatus.Completed)
                    CompleteScanSnapshot();
                SetStatus(result.Status == ScanOperationStatus.Failed ? "ScanStatus_Failed" : "Status_ScanDone", TotalPairsCount);
            }, commitToken, () => request.IsCurrent);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (request.IsCurrent && !_isCleaningUp)
                ClearCancelledScanResults();
        }
        catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
        {
            if (request.IsCurrent && !_isCleaningUp)
                ReportImportFailure(ex, options.InputDirectories?.FirstOrDefault() ?? options.ExplicitFiles?.FirstOrDefault() ?? "");
        }
        finally
        {
            OnScanningEnded();
            if (request.IsCurrent && !_isCleaningUp)
                NotifyStatusChanged();
        }
    }

    private static ScanDiagnostic QueueConflict(string path, IReadOnlyList<string> related) => new()
    {
        DiagnosticCode = "ConflictAlreadyQueued",
        Severity = ScanDiagnosticSeverity.Error,
        Stage = ScanDiagnosticStage.Pairing,
        PrimaryPath = path,
        RelatedPaths = related,
        MessageKey = "ScanDiagnostic_ConflictAlreadyQueued",
        Summary = "The pending relationship is no longer unique. Run a complete scan before processing it."
    };

    private static MergeTaskItem CreateScanTask(LivePhotoFilePairInfo pair) => new()
    {
        ImageFileName = Path.GetFileName(pair.ImagePath),
        VideoFileName = Path.GetFileName(pair.VideoPath),
        ImageSize = FileSizeFormatter.Format(pair.ImageSizeBytes),
        VideoSize = FileSizeFormatter.Format(pair.VideoSizeBytes),
        ImageSizeBytes = pair.ImageSizeBytes,
        VideoSizeBytes = pair.VideoSizeBytes,
        TotalSizeBytes = pair.ImageSizeBytes + pair.VideoSizeBytes,
        DateTaken = File.Exists(pair.ImagePath) ? File.GetLastWriteTime(pair.ImagePath) : DateTime.MinValue,
        BaseName = pair.BaseName,
        ImagePath = pair.ImagePath,
        VideoPath = pair.VideoPath,
        Protocol = pair.Protocol,
        DetectionMethod = pair.DetectionMethod,
        PairingKind = pair.PairingKind,
        SelectionIntent = pair.SelectionIntent,
        SelectionScope = pair.SelectionScope,
        PairingIdentifier = pair.PairingIdentifier,
        MotionVideoByteOffset = pair.VideoByteOffset,
        MotionVideoByteLength = pair.VideoByteLength,
        MotionVideoContainer = pair.VideoContainer,
        Status = ProcessStatus.Pending,
        Details = ResourceService.GetString("Task_Pending")
    };

    // ── Secondary & Primary Actions ───────────────────────────────

    public void RemoveTask(MergeTaskItem task)
    {
        if (task == null || IsScanning || IsProcessing) return;
        Tasks.Remove(task);
        for (int i = 0; i < Tasks.Count; i++)
            Tasks[i].Index = i + 1;
        TotalPairsCount = Tasks.Count;
        UpdateIsQueueEmpty(Tasks.Count + ScanDiagnostics.Count);

        if (Tasks.Count == 0 && ScanDiagnostics.Count == 0 && !IsProcessing && !IsScanning)
        {
            ClearState();
            return;
        }
        NotifyStatsChanged();
    }

    [RelayCommand]
    private void ToggleSecondaryAction()
    {
        if (IsScanning)
        {
            CancelScanning();
            return;
        }

        if (!IsProcessing)
            ClearState();
        else
            TogglePause();
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task ToggleProcessAsync()
    {
        if (BatchWorkCoordinator.Instance.IsClosing || IsScanning) return;
        if (IsProcessing)
        {
            SetStatus("Status_Stopping");
            CancelProcessing();
            OnPropertyChanged(nameof(ActionBtnText));
            return;
        }

        if (_mergeStoppedByUser || _mergeDone)
        {
            if (_mergeStoppedByUser)
                await ShowMergeCancelledDialogAsync();
            else
                await ShowMergeAlreadyDoneDialogAsync();
            return;
        }

        if (Tasks.Count == 0)
        {
            await ShowEmptyQueueDialogAsync("Merge");
            return;
        }

        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            await ShowNoOutputDirectoryDialogAsync("Merge");
            return;
        }

        if (BatchWorkCoordinator.Instance.IsAnyOtherWorkbenchProcessing(this))
        {
            await ShowOtherPageProcessingDialogAsync();
            return;
        }

        SortIndex = 0;
        SortDescending = false;
        FilterStatus = null;
        HasProblematicItems = false;
        SearchFilterText = string.Empty;
        RefreshTaskView();

        await RunMergeTasksAsync(showCompletionDialog: true);
    }

    /// <summary>
    /// Runs the full Core merge pipeline (also callable by headless Phase 4 end-to-end verification).
    /// </summary>
    public async Task RunMergeTasksAsync(bool showCompletionDialog = true)
    {
        OutputProfile outputProfile;
        bool isExplicitSelection = SelectedModeIndex != 2
            || OutputFormatIndex != 0
            || (ShowSamsungVersion && SamsungVersionIndex != 1)
            || (ShowHuaweiVersion && HuaweiVersionIndex != 0);
        IDisposable? insights = LocalInsights.Begin("Merge", selection: isExplicitSelection ? "Explicit" : "Default");
        void CompleteInsights()
        {
            insights?.Dispose();
            insights = null;
        }

        if (ScanDiagnostics.Count > 0)
            LocalInsights.RecordScanIssueCodes(ScanDiagnostics.Select(d => d.DiagnosticCode));
        try
        {
            outputProfile = ProductSelectionAdapter.Merge(SelectedModeIndex, OutputFormatIndex);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Selection"));
            LocalInsights.SetTaskStatus("PreparationFailed");
            CompleteInsights();
            SetStatus("Status_Error", ex.Message);
            return;
        }

        InitializeRunState();
        _stopwatch = Stopwatch.StartNew();
        OnPropertyChanged(nameof(ElapsedTimeText));

        CancellationToken token = GetProcessingToken();
        string outputDir = OutputDirectory;
        int sourceAction = AfterCompletionActionIndex;
        string sourceArchive = OriginalDirectory;
        var succeededThisRun = new ConcurrentBag<(MergeTaskItem Item, ProductOperationOutcome Outcome)>();
        bool operationFailed = false;
        int alreadySucceeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
        Volatile.Write(ref _completedTasksCount, alreadySucceeded);
        string capabilityDiagnostic = string.Empty;

        try
        {
            Directory.CreateDirectory(outputDir);
            await Task.Run(() =>
            {
                capabilityDiagnostic = ProductOutcomePresentation.CapabilityDiagnostic(() => ProductCapabilityQuery.Query(outputProfile));
            });

            var tasksToProcess = Tasks.Where(t => t.Status != ProcessStatus.Success).ToList();
            bool hasHeic = tasksToProcess.Any(t => HeicConverterService.IsHeicFile(t.ImagePath))
                           || outputProfile.MediaRequirement.ImageContainer == ImageContainer.Heic;
            int maxParallel = BatchConcurrencyPolicy.ResolveMergeParallelism(hasHeic);

            var options = new LivePhotoMergeRunOptions
            {
                CaptureSourceAction = sourceAction is 1 or 2,
                OutputDirectory = outputDir,
                OutputProfile = outputProfile,
                KeepVideoStabilizationEdges = AppSettingsService.GetValue("KeepVideoStabilizationEdges", false),
                StructuredOptions = new()
                {
                    SamsungVariant = outputProfile.TargetProtocol == TargetProtocol.SamsungMotionPhoto && SamsungVersionIndex == 0
                        ? SamsungTargetVariant.Mpv2
                        : SamsungTargetVariant.Mpv3,
                    HuaweiVariant = outputProfile.TargetProtocol == TargetProtocol.HuaweiMovingPhoto && HuaweiVersionIndex == 1
                        ? HuaweiTargetVariant.HonorV2
                        : HuaweiTargetVariant.HuaweiV6
                },
                NamingRuleIndex = NamingRuleIndex,
                CustomNamingPattern = CustomNamingPattern,
                MaxDegreeOfParallelism = maxParallel,
                OverwriteExisting = OverwriteExisting,
                PreserveSubfolders = AppSettingsService.GetValue("IsOutputPreserveSubfolderStructure", true),
                InputDirectory = InputDirectory
            };

            IMergeTaskInfo[] runTasks = Tasks.Cast<IMergeTaskInfo>().ToArray();
            await Task.Run(() => LivePhotoMergeRunnerService.RunWithOutcomesAsync(
                runTasks,
                options,
                PauseEvent,
                token,
                task =>
                {
                    if (task is MergeTaskItem item)
                        UiDispatcher.Post(() =>
                        {
                            if (!BatchWorkCoordinator.Instance.IsClosing && !_isCleaningUp)
                                UpdateTaskStarted(item);
                        });
                },
                (task, outcome, completedCount) =>
                {
                    if (task is MergeTaskItem item)
                    {
                        if (outcome.IsSuccess) succeededThisRun.Add((item, outcome));
                        int latestCompleted = Volatile.Read(ref _completedTasksCount);
                        if (outcome.Status != ProductOperationStatus.Cancelled)
                        {
                            int targetCompleted = alreadySucceeded + completedCount;
                            while (targetCompleted > latestCompleted)
                            {
                                int observed = Interlocked.CompareExchange(ref _completedTasksCount, targetCompleted, latestCompleted);
                                if (observed == latestCompleted) { latestCompleted = targetCompleted; break; }
                                latestCompleted = observed;
                            }
                        }
                        UiDispatcher.Post(() =>
                        {
                            if (BatchWorkCoordinator.Instance.IsClosing || _isCleaningUp) return;
                            item.LastOutcome = outcome;
                            item.OutcomeSummary = ProductOutcomePresentation.Describe(outcome, capabilityDiagnostic);
                            item.OutputPath = outcome.HasUsableOutputs
                                ? outcome.CommittedOutputs.FirstOrDefault()?.Path ?? string.Empty
                                : string.Empty;
                            string details = ProductOutcomePresentation.Status(outcome);
                            if (outcome.Status == ProductOperationStatus.Cancelled)
                                UpdateTaskCancelled(item, details);
                            else
                                UpdateTaskCompleted(item, outcome.IsSuccess, details, latestCompleted);
                        });
                    }
                }), CancellationToken.None);

            // Drain any queued per-item UI updates before post-processing and finalization.
            await UiDispatcher.InvokeAsync(() => { });

            if (token.IsCancellationRequested)
                ReportMergeCancelled();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ReportMergeCancelled();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            operationFailed = _mergeOperationFailed = true;
            LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Preparation"));
            LocalInsights.SetTaskStatus("PreparationFailed");
            LogService.Merge($"Batch input/output protection failed; processing stopped: {ex}", LogLevel.Error, ex);
            ScanDiagnostics.Add(ScanDiagnosticItem.FromDiagnostic(
                LivePhotoScanSupport.Failure(InputDirectory, ex, "BatchSafetyFailed", stage: ScanDiagnosticStage.Read)));
            SetStatus("ScanDiagnostic_BatchSafetyFailed");
        }
        catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
        {
            operationFailed = _mergeOperationFailed = true;
            LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Preparation"));
            LocalInsights.SetTaskStatus("PreparationFailed");
            ReportImportFailure(ex, InputDirectory);
        }
        finally
        {
            _stopwatch.Stop();
            bool wasCancelled = _cancelledByUser;

            // Ensure queued UI state updates have landed even on exception/cancellation paths.
            if (!BatchWorkCoordinator.Instance.IsClosing && !_isCleaningUp)
                await UiDispatcher.InvokeAsync(() => { });

            // Safe post-processing: only for tasks that succeeded in this run, never overwrites originals
            if (!wasCancelled && !operationFailed && sourceAction is 1 or 2)
            {
                foreach (var (task, recordedOutcome) in succeededThisRun)
                {
                    if (token.IsCancellationRequested || BatchWorkCoordinator.Instance.IsClosing) break;
                    try
                    {
                        var outcome = task.LastOutcome ?? recordedOutcome;
                        string[] paths = new[] { task.ImagePath, task.VideoPath }
                            .Where(p => !string.IsNullOrWhiteSpace(p))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        string? moveDir = sourceAction == 1 ? sourceArchive : null;
                        var processing = await ProductSourcePostProcessor.ProcessAsync(
                            outcome, paths, sourceAction == 1, moveDir, token);
                        task.LastOutcome = ProductOutcomeCompletion.Record(outcome with { SourcePostProcessing = processing });
                        task.OutcomeSummary = ProductOutcomePresentation.Describe(task.LastOutcome, capabilityDiagnostic);
                        if (processing.Status != "completed")
                        {
                            task.Details = ResourceService.GetString("ProductWarning_SourceAction") + ": " + processing.Reason;
                            NotifyStatsChanged();
                            if (processing.Status == "cancelled") break;
                        }
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        if (task.LastOutcome is { } completed)
                        {
                            task.LastOutcome = ProductOutcomeCompletion.Record(completed with
                            {
                                SourcePostProcessing = new(
                                    sourceAction == 1 ? "move" : "recycle",
                                    "cancelled",
                                    "Cancelled by user.",
                                    sourceAction == 1 ? sourceArchive : null)
                            });
                            task.OutcomeSummary = ProductOutcomePresentation.Describe(task.LastOutcome, capabilityDiagnostic);
                        }
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (task.LastOutcome is { } completed)
                        {
                            task.LastOutcome = ProductOutcomeCompletion.Record(completed with
                            {
                                SourcePostProcessing = new(
                                    sourceAction == 1 ? "move" : "recycle",
                                    "failed",
                                    ex.Message,
                                    sourceAction == 1 ? sourceArchive : null)
                            });
                        }
                        LocalInsights.RecordItem(new("Merge", task.LastOutcome?.RequestedSelection.TargetProtocol?.ToString(), null,
                            0, 0, 0, LocalInsights.Describe(ex, "SourcePostProcessing"),
                            task.LastOutcome?.SourceProtocol?.ToString(), ExportCompleted: task.LastOutcome?.HasUsableOutputs == true));
                        task.OutcomeSummary += Environment.NewLine + ResourceService.GetString("ProductWarning_SourceAction") + ": " + ex.Message;
                        task.Details = ResourceService.GetString("ProductWarning_SourceAction") + ": " + ex.Message;
                        NotifyStatsChanged();
                        LogService.Merge("Source post-processing failed: " + ex.Message, LogLevel.Warning, ex);
                    }
                }
            }

            wasCancelled = _cancelledByUser;
            FinalizeRunState();
            CompleteInsights();

            if (showCompletionDialog && Tasks.Count > 0 && !_isCleaningUp && !operationFailed)
            {
                if (wasCancelled)
                    await ShowMergeCancelledDialogAsync();
                else
                    await ShowMergeAlreadyDoneDialogAsync();
            }
        }
    }

    private void ReportMergeCancelled()
    {
        foreach (var task in Tasks.Where(t => t.Status == ProcessStatus.Processing))
            UpdateTaskCancelled(task, ResourceService.GetString("Task_Cancelled"));

        int total = Tasks.Count;
        int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
        int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);
        int unprocessed = total - succeeded - failed;
        double elapsed = _stopwatch.Elapsed.TotalSeconds;
        LogService.Merge($"Merge cancelled after {elapsed:F1}s, completed {_completedTasksCount}/{TotalPairsCount}");
        SetStatus("Status_MergeStoppedSummary", total, elapsed, succeeded, failed, unprocessed);
    }

    private void UpdateTaskStarted(MergeTaskItem task)
    {
        task.OutputPath = string.Empty;
        task.LastOutcome = null;
        task.OutcomeSummary = string.Empty;
        task.IsCancelled = false;
        task.Status = ProcessStatus.Processing;
        task.Details = ResourceService.GetString("MergePage_Task_Processing");
        NotifyStatsChanged();
        TaskStartedForScroll?.Invoke(this, task);
    }

    private void UpdateTaskCancelled(MergeTaskItem task, string detailMessage)
    {
        task.IsCancelled = true;
        task.Status = ProcessStatus.Cancelled;
        task.Details = detailMessage;
        NotifyStatsChanged();
    }

    private void UpdateTaskCompleted(MergeTaskItem task, bool isSuccess, string detailMessage, int completedCount)
    {
        task.Status = isSuccess ? ProcessStatus.Success : ProcessStatus.Failed;
        task.Details = detailMessage;
        NotifyStatsChanged();

        if (completedCount >= Tasks.Count && Tasks.Count > 0)
            ProcessingCompletedForScroll?.Invoke(this, EventArgs.Empty);
    }

    private async Task ShowMergeAlreadyDoneDialogAsync()
    {
        int total = Tasks.Count;
        int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
        int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);

        string message =
            ResourceService.Format("Msg_MergeCompletedSummary", total, succeeded, failed) +
            Environment.NewLine + Environment.NewLine +
            ResourceService.GetString("Msg_MergeCompletedDescription");

        bool openOutput = await DialogService.ShowConfirmAsync(
            ResourceService.GetString("Msg_MergeCompletedTitle"),
            message,
            primaryText: ResourceService.GetString("Msg_OpenOutputFolder"),
            closeText: ResourceService.GetString("Msg_GotIt"));

        if (openOutput)
            await OpenMergeOutputFolderAsync();
    }

    private async Task ShowMergeCancelledDialogAsync()
    {
        int total = Tasks.Count;
        int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
        int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);
        int unprocessed = total - succeeded - failed;

        string message =
            ResourceService.Format("Msg_MergeCancelledSummary", total, succeeded, failed, unprocessed) +
            Environment.NewLine + Environment.NewLine +
            ResourceService.GetString("Msg_MergeCompletedDescription");

        bool openOutput = await DialogService.ShowConfirmAsync(
            ResourceService.GetString("Msg_TaskCancelledTitle"),
            message,
            primaryText: ResourceService.GetString("Msg_OpenOutputFolder"),
            closeText: ResourceService.GetString("Msg_GotIt"));

        if (openOutput)
            await OpenMergeOutputFolderAsync();
    }

    // ── Base Overrides ────────────────────────────────────────────

    protected override void OnScanStateChanged(bool isScanning)
    {
        OnPropertyChanged(nameof(ScanButtonText));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(FooterProgressValue));
    }

    protected override void OnBeginScanSession()
    {
        _mergeLocalScanTotal = 0;
        _mergeLocalScanProcessed = 0;
        OnPropertyChanged(nameof(ElapsedTimeText));
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnApplyScanProgress(WorkProgressSnapshot snapshot)
    {
        _mergeLocalScanTotal = snapshot.Total;
        _mergeLocalScanProcessed = snapshot.Completed;
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnCompleteScanSnapshot()
    {
        _mergeLocalScanProcessed = _mergeLocalScanTotal;
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnInitializeRunState()
    {
        _mergeOperationFailed = false;
        _mergeStoppedByUser = false;
        _mergeDone = false;
        _completedTasksCount = 0;
        _lastUiProgressCompleted = -1;
        _lastReportedElapsedSecond = -1;
        MergeProgress = 0;
        Progress = 0;
        ProgressText = $"0/{TotalPairsCount}";
        SetDirectStatus(ProcessingStatusText);
        NotifyStatsChanged();
        OnPropertyChanged(nameof(ActionBtnText));
        _uiUpdateTimer.Start();
    }

    protected override void OnFinalizeRunState()
    {
        if (_isCleaningUp) return;
        _uiUpdateTimer.Stop();

        if (_cancelledByUser)
        {
            _mergeStoppedByUser = true;
            string cancelledText = ResourceService.GetString("Task_Cancelled");
            foreach (var task in Tasks)
            {
                if (task.Status == ProcessStatus.Pending)
                {
                    task.Status = ProcessStatus.Cancelled;
                    task.Details = cancelledText;
                }
            }
            NotifyStatsChanged();
        }
        else if (!_mergeOperationFailed)
        {
            _mergeDone = true;
            if (TotalPairsCount > 0)
            {
                MergeProgress = (_completedTasksCount * 100.0) / TotalPairsCount;
                Progress = MergeProgress;
                ProgressText = $"{_completedTasksCount}/{TotalPairsCount}";
            }

            if (MergeProgress >= 100)
            {
                ProgressBarState = ProgressBarState.Success;
                CompleteScanSnapshot();

                int total = Tasks.Count;
                int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
                int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);
                double elapsed = _stopwatch.Elapsed.TotalSeconds;

                SetStatus("Status_MergeCompletedSummary", total, elapsed, succeeded, failed);
                LogService.Merge($"Merge completed: {succeeded} succeeded, {failed} failed in {elapsed:F1}s");
                NotificationService.ShowBatchCompleted(
                    ResourceService.GetString("Notif_Feature_Merge"),
                    succeeded,
                    failed,
                    elapsed,
                    OutputDirectory);
            }

            HasProblematicItems = Tasks.Any(t => t.Status == ProcessStatus.Failed);
        }

        OnPropertyChanged(nameof(ActionBtnText));
    }

    protected override void OnClearState()
    {
        ResetScanResults();
        ThumbnailCacheService.Instance.AdvanceGeneration();
        FilterStatus = null;
        HasProblematicItems = false;
        SetStatus("Status_Cleared");
    }

    protected override void ResetScanResults()
    {
        _lastScanScope = null;
        Tasks.ReplaceRangeIfChanged([]);
        ClearVisibleScanLists();
        UpdateIsQueueEmpty(0);
        TotalPairsCount = 0;
        StandaloneImagesCount = 0;
        StandaloneVideosCount = 0;
        _completedTasksCount = 0;
        MergeProgress = 0;
        Progress = 0;
        ProgressText = "0/0";
        _mergeStoppedByUser = false;
        _mergeDone = false;
        _mergeLocalScanTotal = 0;
        _mergeLocalScanProcessed = 0;
        _stopwatch.Reset();
        NotifyStatsChanged();
        OnPropertyChanged(nameof(ActionBtnText));
    }

    protected override void OnScanningEnded()
    {
        base.OnScanningEnded();
        _scanCancellationTokenSource?.Dispose();
        _scanCancellationTokenSource = null;
    }

    private void UiUpdateTimer_Tick(object? sender, EventArgs e)
    {
        if (TotalPairsCount == 0) return;

        int currentCompleted = _completedTasksCount;
        if (currentCompleted != _lastUiProgressCompleted)
        {
            _lastUiProgressCompleted = currentCompleted;
            MergeProgress = (currentCompleted * 100.0) / TotalPairsCount;
            Progress = MergeProgress;
            ProgressText = $"{currentCompleted}/{TotalPairsCount}";
            OnPropertyChanged(nameof(FooterProgressValue));
            OnPropertyChanged(nameof(FooterStatusText));
        }

        CheckAndApplyPendingState();

        if (IsPaused && _stopwatch.IsRunning)
            _stopwatch.Stop();
        else if (!IsPaused && !_stopwatch.IsRunning && !_mergeStoppedByUser && !_mergeDone)
            _stopwatch.Start();

        int currentSecond = (int)_stopwatch.Elapsed.TotalSeconds;
        if (currentSecond != _lastReportedElapsedSecond)
        {
            _lastReportedElapsedSecond = currentSecond;
            OnPropertyChanged(nameof(ElapsedTimeText));
        }
    }

    // ── Folder Commands ───────────────────────────────────────────

    private async Task OpenMergeInputFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(InputDirectory)) return;
        if (!Directory.Exists(InputDirectory))
        {
            await ShowInvalidInputDirectoryDialogAsync();
            return;
        }
        FilePickerService.OpenFolderInExplorer(InputDirectory);
    }

    private Task OpenMergeOutputFolderAsync()
    {
        if (!string.IsNullOrWhiteSpace(OutputDirectory))
            FilePickerService.OpenFolderInExplorer(OutputDirectory);
        return Task.CompletedTask;
    }

    private Task OpenMergeOriginalDirAsync()
    {
        if (!string.IsNullOrWhiteSpace(OriginalDirectory))
            FilePickerService.OpenFolderInExplorer(OriginalDirectory);
        return Task.CompletedTask;
    }
}
