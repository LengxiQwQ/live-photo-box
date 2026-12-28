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
/// Zero-WinUI ViewModel for SplitPage.
/// Supports single-file Live Photo discovery, protocol filtering, target protocol/format remuxing,
/// custom naming templates, concurrent split execution with pause/cancel/post-processing, and diagnostics.
/// </summary>
public sealed partial class SplitViewModel : BatchWorkViewModelBase
{
    private static readonly string[] SeparatorChars = ["_", "-", " ", "+", ""];

    private static readonly Dictionary<string, string> PresetTemplates = new(StringComparer.Ordinal)
    {
        ["Default"] = "{name}",
        ["LivePhoto"] = "LivePhoto{date}{counter:D3}",
        ["Timestamp"] = "{date}_{time}_{counter:D3}",
        ["Full"] = "{name}_{date}_{time}",
    };

    private MergeScanOptions? _lastScanScope;
    private Stopwatch _stopwatch = new();
    private bool _splitStoppedByUser;
    private bool _splitDone;
    private bool _splitOperationFailed;

    private int _splitLocalScanTotal;
    private int _splitLocalScanProcessed;
    private volatile int _completedTasksCount;
    private int _lastUiProgressCompleted = -1;
    private int _lastReportedElapsedSecond = -1;
    private bool _originalDirectoryUserSet;
    private bool _suppressInputDirectoryAutoScan;

    private readonly DispatcherTimer _uiUpdateTimer;
    private CollectionViewUpdater<SplitTaskItem>? _displayUpdater;
    private CollectionViewUpdater<ScanDiagnosticItem>? _diagnosticsUpdater;

    private IAsyncRelayCommand? _openSplitInputFolderCommand;
    private IAsyncRelayCommand? _openSplitOutputFolderCommand;
    private IAsyncRelayCommand? _openSplitOriginalDirCommand;

    public SplitViewModel(
        IUiDispatcher? uiDispatcher = null,
        IDialogService? dialogService = null,
        INotificationService? notificationService = null,
        IFilePickerService? filePickerService = null)
        : base(uiDispatcher, dialogService, notificationService, filePickerService)
    {
        SetStatus("SplitPage_Status_Ready");
        RebuildOptionLists();
        RefreshAvailableOutputFormats(ProtocolIndex);
        LoadSegmentsFromTemplate();

        _uiUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _uiUpdateTimer.Tick += UiUpdateTimer_Tick;

        ScanDiagnostics.CollectionChanged += OnScanDiagnosticsCollectionChanged;
        Tasks.CollectionChanged += OnTasksCollectionChanged;

        AppSettingsService.SettingsCleared += OnSettingsCleared;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public event EventHandler<SplitTaskItem>? TaskStartedForScroll;
    public event EventHandler? ProcessingCompletedForScroll;

    protected override string ProcessingStatusKey => "SplitPage_Status_Running";
    protected override string ProcessingStatusText => ResourceService.Format("SplitPage_Status_Running");

    // ── Collections ───────────────────────────────────────────────

    public BulkObservableCollection<SplitTaskItem> Tasks { get; } = [];
    public BulkObservableCollection<SplitTaskItem> DisplayTasks { get; } = [];
    public BulkObservableCollection<ScanDiagnosticItem> ScanDiagnostics { get; } = [];
    public BulkObservableCollection<NamingSegment> NamingSegments { get; } = [];

    public ObservableCollection<BatchSelectOption> MatchProtocolOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> ProtocolOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> AvailableOutputFormats { get; } = [];
    public ObservableCollection<BatchSelectOption> SeparatorOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> AfterCompletionOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> SortOptions { get; } = [];

    // ── Directory & Counts ────────────────────────────────────────

    [ObservableProperty]
    private string _inputDirectory = string.Empty;

    partial void OnInputDirectoryChanged(string value)
    {
        _openSplitInputFolderCommand?.NotifyCanExecuteChanged();
        if (_suppressInputDirectoryAutoScan) return;

        OutputDirectory = string.Empty;
        if (!string.IsNullOrWhiteSpace(value) && !IsProcessing)
            _ = ScanChangedDirectoryAsync(value);
    }

    [ObservableProperty]
    private string _outputDirectory = string.Empty;

    partial void OnOutputDirectoryChanged(string value) =>
        _openSplitOutputFolderCommand?.NotifyCanExecuteChanged();

    [ObservableProperty]
    private int _totalCount;

    [ObservableProperty]
    private int _recognizedCount;

    [ObservableProperty]
    private int _skippedCount;

    [ObservableProperty]
    private double _splitProgress;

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
        ProcessStatus.Pending => ResourceService.GetString("SplitPage_Filter_Pending.Text"),
        ProcessStatus.Success => ResourceService.GetString("SplitPage_Filter_Success.Text"),
        ProcessStatus.Failed => ResourceService.GetString("SplitPage_Filter_Failed.Text"),
        _ => ResourceService.GetString("SplitPage_Filter_All.Text")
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

    // ── Match / Output Protocol / Format ──────────────────────────

    public int MatchProtocolIndex
    {
        get
        {
            int value = ScanSettingsMigration.SplitChoice();
            return value == 1 || value is < 0 or > 7 ? 0 : value;
        }
        set
        {
            if (value is < 0 or > 7) return;
            AppSettingsService.SetValue("SplitMatchProtocolIndex", value);
            LogService.Split($"Split match protocol changed to index: {value}");
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedMatchProtocolOption));
        }
    }

    public BatchSelectOption? SelectedMatchProtocolOption
    {
        get => MatchProtocolOptions.FirstOrDefault(o => o.Id == MatchProtocolIndex) ?? MatchProtocolOptions.FirstOrDefault();
        set
        {
            if (value != null && value.Id != MatchProtocolIndex)
                MatchProtocolIndex = value.Id;
        }
    }

    public int ProtocolIndex
    {
        get => Math.Clamp(AppSettingsService.GetValue("SplitProtocolIndex", 0), 0, 2);
        set
        {
            int clamped = Math.Clamp(value, 0, 2);
            AppSettingsService.SetValue("SplitProtocolIndex", clamped);
            LogService.Split($"Split protocol changed to index: {clamped}");
            RefreshAvailableOutputFormats(clamped);
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedProtocolOption));
        }
    }

    public BatchSelectOption? SelectedProtocolOption
    {
        get => ProtocolOptions.FirstOrDefault(o => o.Id == ProtocolIndex) ?? ProtocolOptions.FirstOrDefault();
        set
        {
            if (value != null && value.Id != ProtocolIndex)
            {
                ProtocolIndex = value.Id;
            }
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
        get => AppSettingsService.GetValue("SplitOutputFormatIndex", 0);
        set
        {
            AppSettingsService.SetValue("SplitOutputFormatIndex", value);
            LogService.Split($"Output format changed to index: {value}");
            if (SelectedOutputFormat?.Id != value)
                SelectedOutputFormat = AvailableOutputFormats.FirstOrDefault(f => f.Id == value);
            OnPropertyChanged();
        }
    }

    private LivePhotoProtocolType? MatchProtocolType => MatchProtocolIndex switch
    {
        1 => LivePhotoProtocolType.Fusion,
        2 => LivePhotoProtocolType.GoogleV1,
        3 => LivePhotoProtocolType.GoogleV2,
        4 => LivePhotoProtocolType.OPPO,
        5 => LivePhotoProtocolType.Vivo,
        6 => LivePhotoProtocolType.Samsung,
        7 => LivePhotoProtocolType.Huawei,
        8 => LivePhotoProtocolType.Apple,
        _ => null
    };

    private static LivePhotoProtocolType MapNativeProtocol(SourceProtocol protocol) => protocol switch
    {
        SourceProtocol.AppleLivePhoto => LivePhotoProtocolType.Apple,
        SourceProtocol.GoogleMicroVideoV1 => LivePhotoProtocolType.GoogleV1,
        SourceProtocol.GoogleMotionPhotoV2 => LivePhotoProtocolType.GoogleV2,
        SourceProtocol.OppoLivePhoto => LivePhotoProtocolType.OPPO,
        SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile => LivePhotoProtocolType.Vivo,
        SourceProtocol.SamsungMotionPhotoJpeg or SourceProtocol.SamsungMotionPhotoHeic => LivePhotoProtocolType.Samsung,
        SourceProtocol.HuaweiMovingPhoto or SourceProtocol.HonorMovingPhoto => LivePhotoProtocolType.Huawei,
        _ => LivePhotoProtocolType.Unknown
    };

    // ── Naming Template ───────────────────────────────────────────

    public string CustomNamingPattern
    {
        get => AppSettingsService.GetValue("SplitCustomNamingPattern", "{name}");
        set
        {
            AppSettingsService.SetValue("SplitCustomNamingPattern", value);
            OnPropertyChanged();
            RefreshNamingPreview();
        }
    }

    public int NamingSeparatorIndex
    {
        get => Math.Clamp(AppSettingsService.GetValue("SplitNamingSeparatorIndex", 0), 0, SeparatorChars.Length - 1);
        set
        {
            if (value < 0) return; // ComboBox clears its selection while localized options are rebuilt.
            int clamped = Math.Clamp(value, 0, SeparatorChars.Length - 1);
            AppSettingsService.SetValue("SplitNamingSeparatorIndex", clamped);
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
        AppSettingsService.SetValue("SplitCustomNamingPattern", template);
        OnPropertyChanged(nameof(CustomNamingPattern));
        OnPropertyChanged(nameof(IsNamingEmpty));
        RefreshNamingPreview();
    }

    public void RefreshNamingPreview()
    {
        try
        {
            HasInvalidNamingPreview = false;
            string sampleBaseName = ResourceService.GetString("NamingPreview_PlaceholderName");
            NamingPreviewText = LivePhotoMergeService.RenderNamingTemplate(
                CustomNamingPattern, sampleBaseName, ProtocolIndex, 1);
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
        get => AppSettingsService.GetValue("SplitOverwriteExisting", false);
        set
        {
            AppSettingsService.SetValue("SplitOverwriteExisting", value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(OverwriteStatusText));
        }
    }

    public string OverwriteStatusText => OverwriteExisting
        ? ResourceService.GetString("SplitPage_ToggleOn")
        : ResourceService.GetString("SplitPage_ToggleOff");

    public int AfterCompletionActionIndex
    {
        get => Math.Clamp(AppSettingsService.GetValue("SplitAfterCompletionActionIndex", 0), 0, 2);
        set
        {
            if (value < 0) return; // ComboBox clears its selection while localized options are rebuilt.
            int clamped = Math.Clamp(value, 0, 2);
            AppSettingsService.SetValue("SplitAfterCompletionActionIndex", clamped);
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsOriginalDirSectionVisible));
        }
    }

    public bool IsOriginalDirSectionVisible => AfterCompletionActionIndex == 1;

    public string OriginalDirectory
    {
        get => AppSettingsService.GetValue("SplitOriginalDirectory", string.Empty);
        set
        {
            AppSettingsService.SetValue("SplitOriginalDirectory", value);
            OnPropertyChanged();
            _openSplitOriginalDirCommand?.NotifyCanExecuteChanged();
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
                return ResourceService.Format("SplitPage_StatusElapsed", _stopwatch.Elapsed.ToString(@"mm\:ss"));
            if (IsScanning || ScanStopwatch.Elapsed.TotalSeconds > 0)
                return ResourceService.Format("SplitPage_StatusScanElapsed", ScanStopwatch.Elapsed.ToString(@"mm\:ss"));
            return ResourceService.GetString("SplitPage_StatusElapsedIdle");
        }
    }

    public double FooterProgressValue
    {
        get
        {
            if (IsScanning)
                return _splitLocalScanTotal > 0 ? (_splitLocalScanProcessed * 100.0 / _splitLocalScanTotal) : 0;
            if (_splitLocalScanTotal > 0 && !IsProcessing && !_splitDone)
                return 100.0;
            return SplitProgress;
        }
    }

    public string FooterStatusText
    {
        get
        {
            if (IsScanning)
                return _scanCancelledByUser
                    ? ResourceService.GetString("SplitPage_Status_ScanCancelling")
                    : ScanProgressStatusText;

            if (IsProcessing)
            {
                if (_cancelledByUser) return ResourceService.GetString("Status_Stopping");
                if (IsPaused) return ResourceService.GetString("Status_Paused");
                if (_isPausing) return ResourceService.GetString("Status_Pausing");
                return ProcessingStatusText;
            }

            if (_splitStoppedByUser) return ResourceService.GetString("Status_StoppedSimple");
            if (_splitDone && Progress >= 100) return ResourceService.GetString("Status_DoneSimple");
            return Status;
        }
    }

    public bool ShowFooterTotal => TotalCount > 0;
    public bool ShowFooterSuccess => SuccessCount > 0;
    public bool ShowFooterFailed => FailedCount > 0;
    public bool ShowFooterUnprocessed => !_splitStoppedByUser && PendingCount > 0;
    public bool ShowFooterCancelled => _splitStoppedByUser && CancelledCount > 0;

    public string ScanButtonText => IsScanning
        ? ResourceService.GetString("SplitPage_DynamicCancelText")
        : ResourceService.GetString("SplitPage_DynamicScanText");

    public override string ActionBtnText
    {
        get
        {
            if (IsProcessing)
                return _cancelledByUser
                    ? ResourceService.GetString("Btn_Stopping")
                    : ResourceService.GetString("Btn_Stop");
            return ResourceService.GetString("Btn_StartSplit");
        }
    }

    public Symbol ActionBtnSymbol => IsProcessing ? Symbol.Stop : Symbol.Play;
    public override bool IsProcessingAllowed => !IsScanning && Tasks.Count > 0;
    public bool CanEditSelectedMode => !IsProcessing;
    public override bool CanEditOutputConfiguration => !IsProcessing;

    public IAsyncRelayCommand OpenSplitInputFolderCommand =>
        _openSplitInputFolderCommand ??= new AsyncRelayCommand(OpenSplitInputFolderAsync, () => DirectoryHelper.CanOpenFolder(InputDirectory));

    public IAsyncRelayCommand OpenSplitOutputFolderCommand =>
        _openSplitOutputFolderCommand ??= new AsyncRelayCommand(OpenSplitOutputFolderAsync, () => !string.IsNullOrWhiteSpace(OutputDirectory));

    public IAsyncRelayCommand OpenSplitOriginalDirCommand =>
        _openSplitOriginalDirCommand ??= new AsyncRelayCommand(OpenSplitOriginalDirAsync, () => !string.IsNullOrWhiteSpace(OriginalDirectory));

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

    // ── Option Builders & Localization Sync ───────────────────────

    private void RebuildOptionLists()
    {
        MatchProtocolOptions.Clear();
        (int Id, string NameKey, string HintKey)[] matchSpecs =
        [
            (0, "SplitPage_Match_All.Content", "SplitPage_Match_All_Hint"),
            (2, "SplitPage_Match_V1.Content", "SplitPage_Match_V1_Hint"),
            (3, "SplitPage_Match_V2.Content", "SplitPage_Match_V2_Hint"),
            (4, "SplitPage_Match_Oppo.Content", "SplitPage_Match_Oppo_Hint"),
            (5, "SplitPage_Match_Vivo.Content", "SplitPage_Match_Vivo_Hint"),
            (6, "SplitPage_Match_Samsung.Content", "SplitPage_Match_Samsung_Hint"),
            (7, "SplitPage_Match_Huawei.Content", "SplitPage_Match_Huawei_Hint"),
        ];
        foreach (var (id, nameKey, hintKey) in matchSpecs)
        {
            MatchProtocolOptions.Add(new BatchSelectOption
            {
                Id = id,
                DisplayName = ResourceService.GetString(nameKey),
                Hint = ResolveHint(hintKey),
                HasWarning = nameKey == "SplitPage_Match_Vivo.Content"
            });
        }

        ProtocolOptions.Clear();
        (int Id, string NameKey, string HintKey)[] protoSpecs =
        [
            (0, "SplitPage_Protocol_None.Content", "SplitPage_Protocol_None_Hint"),
            (1, "SplitPage_Protocol_Apple.Content", "SplitPage_Protocol_Apple_Hint"),
            (2, "SplitPage_Protocol_Vivo.Content", "SplitPage_Protocol_Vivo_Hint"),
        ];
        foreach (var (id, nameKey, hintKey) in protoSpecs)
        {
            ProtocolOptions.Add(new BatchSelectOption
            {
                Id = id,
                DisplayName = ResourceService.GetString(nameKey),
                Hint = ResolveHint(hintKey)
            });
        }

        SeparatorOptions.Clear();
        string[] sepKeys =
        [
            "SplitPage_NamingTemplate_Separator_Underscore.Content",
            "SplitPage_NamingTemplate_Separator_Dash.Content",
            "SplitPage_NamingTemplate_Separator_Space.Content",
            "SplitPage_NamingTemplate_Separator_Plus.Content",
            "SplitPage_NamingTemplate_Separator_None.Content"
        ];
        for (int i = 0; i < sepKeys.Length; i++)
            SeparatorOptions.Add(new BatchSelectOption { Id = i, DisplayName = ResourceService.GetString(sepKeys[i]) });

        AfterCompletionOptions.Clear();
        string[] afterKeys =
        [
            "SplitPage_AfterCompletion_NoAction.Content",
            "SplitPage_AfterCompletion_MoveToDir.Content",
            "SplitPage_AfterCompletion_RecycleBin.Content"
        ];
        for (int i = 0; i < afterKeys.Length; i++)
            AfterCompletionOptions.Add(new BatchSelectOption { Id = i, DisplayName = ResourceService.GetString(afterKeys[i]) });

        SortOptions.Clear();
        string[] sortKeys =
        [
            "SplitPage_Sort_Name.Content",
            "SplitPage_Sort_Size.Content",
            "SplitPage_Sort_Date.Content"
        ];
        for (int i = 0; i < sortKeys.Length; i++)
            SortOptions.Add(new BatchSelectOption { Id = i, DisplayName = ResourceService.GetString(sortKeys[i]) });

        OnPropertyChanged(nameof(SelectedMatchProtocolOption));
        OnPropertyChanged(nameof(SelectedProtocolOption));
    }

    public void RefreshAvailableOutputFormats(int protocolIndex)
    {
        int[] available = ProtocolFormatMatrix.GetAvailableSplitFormats(protocolIndex);
        AvailableOutputFormats.Clear();
        foreach (int formatIndex in available)
            AvailableOutputFormats.Add(CreateSplitFormatOption(formatIndex));

        int targetFormat = available.Contains(OutputFormatIndex)
            ? OutputFormatIndex
            : ProtocolFormatMatrix.GetDefaultSplitFormat(protocolIndex);

        if (targetFormat != OutputFormatIndex)
            OutputFormatIndex = targetFormat;
        else
            SelectedOutputFormat = AvailableOutputFormats.FirstOrDefault(f => f.Id == targetFormat);

        OnPropertyChanged(nameof(OutputFormatIndex));
    }

    private static BatchSelectOption CreateSplitFormatOption(int formatIndex)
    {
        string nameKey = formatIndex switch
        {
            ProtocolFormatMatrix.SplitFormatKeep => "SplitPage_OutputFormat_Default.Content",
            ProtocolFormatMatrix.SplitFormatJpgMov => "SplitPage_OutputFormat_JpgMov.Content",
            ProtocolFormatMatrix.SplitFormatHeicMov => "SplitPage_OutputFormat_HeicMov.Content",
            ProtocolFormatMatrix.SplitFormatJpgMp4 => "SplitPage_OutputFormat_JpgMp4.Content",
            _ => string.Empty
        };

        string hintKey = formatIndex switch
        {
            ProtocolFormatMatrix.SplitFormatKeep => "SplitPage_FormatHint_Default",
            ProtocolFormatMatrix.SplitFormatJpgMov => "SplitPage_FormatHint_JpgMov",
            ProtocolFormatMatrix.SplitFormatHeicMov => "SplitPage_FormatHint_HeicMov",
            ProtocolFormatMatrix.SplitFormatJpgMp4 => "SplitPage_FormatHint_JpgMp4",
            _ => string.Empty
        };

        string fallbackName = formatIndex switch
        {
            ProtocolFormatMatrix.SplitFormatKeep => "默认（原样拆分）",
            ProtocolFormatMatrix.SplitFormatJpgMov => "JPG + MOV (H.265)",
            ProtocolFormatMatrix.SplitFormatHeicMov => "HEIC + MOV (H.265)",
            ProtocolFormatMatrix.SplitFormatJpgMp4 => "JPG + MP4 (H.264)",
            _ => string.Empty
        };

        string name = ResourceService.GetString(nameKey);
        if (string.IsNullOrWhiteSpace(name) || name == nameKey)
            name = fallbackName;

        return new BatchSelectOption
        {
            Id = formatIndex,
            DisplayName = name,
            Hint = ResolveHint(hintKey)
        };
    }

    private static string ResolveHint(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return string.Empty;
        string val = ResourceService.GetString(key);
        return val == key ? string.Empty : val;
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
            RefreshAvailableOutputFormats(ProtocolIndex);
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
            OnPropertyChanged(nameof(ProtocolIndex));
            OnPropertyChanged(nameof(SelectedProtocolOption));
            RefreshAvailableOutputFormats(ProtocolIndex);
            OnPropertyChanged(nameof(MatchProtocolIndex));
            OnPropertyChanged(nameof(SelectedMatchProtocolOption));
            OnPropertyChanged(nameof(OutputFormatIndex));
            OnPropertyChanged(nameof(CustomNamingPattern));
            OnPropertyChanged(nameof(NamingSeparatorIndex));
            OnPropertyChanged(nameof(OverwriteExisting));
            OnPropertyChanged(nameof(OverwriteStatusText));
            OnPropertyChanged(nameof(AfterCompletionActionIndex));
            OnPropertyChanged(nameof(IsOriginalDirSectionVisible));
            OnPropertyChanged(nameof(OriginalDirectory));
            LoadSegmentsFromTemplate();
        });
    }

    // ── Collection Handlers & View Projection ─────────────────────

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
            change.NewItems.OfType<SplitTaskItem>().Any(t => t.Status == ProcessStatus.Pending))
        {
            _splitDone = false;
            _splitStoppedByUser = false;
            SetStatus("SplitPage_Status_Ready");
            OnPropertyChanged(nameof(ActionBtnText));
            NotifyStatsChanged();
        }
        RefreshTaskView();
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
        _displayUpdater ??= new CollectionViewUpdater<SplitTaskItem>(DisplayTasks, action =>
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

    private IReadOnlyList<SplitTaskItem> BuildTaskView(bool sort)
    {
        var source = Tasks.ToList();
        IEnumerable<SplitTaskItem> query = source;

        if (!string.IsNullOrWhiteSpace(SearchFilterText))
        {
            string s = SearchFilterText.Trim();
            query = query.Where(t => t.SourceFileName.Contains(s, StringComparison.OrdinalIgnoreCase));
        }

        if (FilterStatus.HasValue)
            query = query.Where(t => t.Status == FilterStatus.Value);

        query = !sort ? query : SortIndex switch
        {
            0 => SortDescending
                ? query.OrderByDescending(t => t.SourceFileName, StringComparer.OrdinalIgnoreCase)
                : query.OrderBy(t => t.SourceFileName, StringComparer.OrdinalIgnoreCase),
            1 => SortDescending
                ? query.OrderByDescending(t => t.FileSizeBytes)
                : query.OrderBy(t => t.FileSizeBytes),
            2 => SortDescending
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

    public void SetInputDirectoryWithoutScan(string directory)
    {
        _suppressInputDirectoryAutoScan = true;
        try
        {
            InputDirectory = directory;
        }
        finally
        {
            _suppressInputDirectoryAutoScan = false;
        }
    }

    private async Task ScanChangedDirectoryAsync(string directory)
    {
        try
        {
            OutputDirectory = Path.Combine(directory, ResourceService.GetString("OutputDir_SplitPhotos"));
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
            SetStatus("SplitPage_Status_ScanCancelling");
            return;
        }
        if (string.IsNullOrWhiteSpace(InputDirectory))
        {
            await ShowNoInputDirectoryDialogAsync("Split");
            return;
        }
        if (!Directory.Exists(InputDirectory))
        {
            await ShowInvalidInputDirectoryDialogAsync();
            return;
        }
        if (string.IsNullOrWhiteSpace(OutputDirectory))
            OutputDirectory = Path.Combine(InputDirectory, ResourceService.GetString("OutputDir_SplitPhotos"));
        AutoFillOriginalDirectory();
        await ScanInputsAsync([InputDirectory], Array.Empty<string>(), replace: true);
    }

    public Task ImportStorageItemsAsync(IReadOnlyList<string> folderPaths, IReadOnlyList<string> filePaths, bool replace = false)
        => ScanInputsAsync(folderPaths, filePaths, replace, clearExisting: replace);

    public void ReportImportFailure(Exception error, string path = "")
    {
        LogService.Split($"Import failed: {error}", LogLevel.Error, error);
        ScanDiagnostics.Add(ScanDiagnosticItem.FromDiagnostic(
            LivePhotoScanSupport.Failure(path, error, "ScanOperationFailed", stage: ScanDiagnosticStage.Capability)));
        SetStatus("ScanStatus_Failed");
    }

    private Task ScanInputsAsync(IReadOnlyList<string> folderPaths, IReadOnlyList<string> filePaths, bool replace, bool clearExisting = false)
    {
        string[] directories = folderPaths.ToArray();
        string[] files = filePaths.ToArray();
        if (directories.Length == 0 && files.Length == 0) return Task.CompletedTask;

        LogService.Split($"Split scan request: replace={replace}, previousRows={Tasks.Count}, directory={directories.FirstOrDefault()}, explicitFiles={files.Length}");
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
        var targetProtocol = MatchProtocolType;

        string[] retainedFiles = replace
            ? Array.Empty<string>()
            : LivePhotoScanSupport.RetainSelections(
                (_lastScanScope?.ExplicitFiles ?? Array.Empty<string>())
                .Concat(oldTasks
                    .Where(t => t.Status != ProcessStatus.Success)
                    .SelectMany(t => new[] { t.SourcePath, t.SecondaryPath })
                    .Where(p => p != null)
                    .Select(p => p!))
                .Concat(ScanDiagnostics
                    .Where(d => d.IsImage || d.IsVideo)
                    .SelectMany(d => d.RelatedPaths.Prepend(d.PrimaryPath))))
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
            Recursive = AppSettingsService.GetValue("IsRecursiveScanEnabled", false)
        };
        _lastScanScope = options;

        IsScanning = true;
        CancellationToken token = GetScanningToken(request.Token);
        BeginScanSession();
        SetStatus("SplitPage_Status_Scanning");

        try
        {
            if (replace)
                ThumbnailCacheService.Instance.AdvanceGeneration();
            var reporter = CreateScanProgressReporter();
            const DiscoveryScanMode splitScanMode = DiscoveryScanMode.SplitOnly | DiscoveryScanMode.CidMatch | DiscoveryScanMode.VivoMatch;
            var result = await Task.Run(
                () => LivePhotoDiscoveryService.ScanFilesAsync(options, splitScanMode, token, reporter),
                token);

            if (!request.IsCurrent) return;
            if (result.Status == ScanOperationStatus.Cancelled || token.IsCancellationRequested)
            {
                ClearCancelledScanResults();
                return;
            }

            static bool IsSplitCandidate(LivePhotoDiscoveryItem item) =>
                item.LivePhotoType is LivePhotoType.SingleFileJpeg or LivePhotoType.SingleFileHeic ||
                (item.LivePhotoType == LivePhotoType.DualFile && item.IsImage);

            var stagedTasks = await Task.Run(() => result.Items
                .Where(IsSplitCandidate)
                .Where(item => targetProtocol == null || MapNativeProtocol(item.Protocol) == targetProtocol.Value)
                .ToDictionary(item =>
                {
                    if (!request.IsCurrent) throw new OperationCanceledException();
                    return item.FilePath;
                }, CreateScanTask, StringComparer.OrdinalIgnoreCase), CancellationToken.None);

            if (!request.IsCurrent) return;

            BeginScanPresentation();
            CancellationToken commitToken = result.Status == ScanOperationStatus.Cancelled ? CancellationToken.None : token;

            await ApplyScanResultAsync(() =>
            {
                var diagnostics = result.Diagnostics.ToList();
                var selected = result.Items
                    .Where(IsSplitCandidate)
                    .ToList();

                foreach (var item in selected.Where(i => targetProtocol != null && MapNativeProtocol(i.Protocol) != targetProtocol.Value))
                    diagnostics.Add(LivePhotoScanSupport.Info(item.FilePath, "ProtocolFiltered", "This source protocol is not selected."));

                selected.RemoveAll(i => targetProtocol != null && MapNativeProtocol(i.Protocol) != targetProtocol.Value);

                var updated = replace
                    ? new List<SplitTaskItem>()
                    : oldTasks.Where(t => t.Status == ProcessStatus.Success).ToList();

                var includedPaths = updated.Select(t => t.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var item in selected)
                {
                    if (!includedPaths.Add(item.FilePath)) continue;
                    updated.Add(stagedTasks.TryGetValue(item.FilePath, out var staged) ? staged : CreateScanTask(item));
                }

                var touched = options.ExplicitFiles!
                    .Concat(result.Items.Select(i => i.FilePath))
                    .Concat(diagnostics.Select(d => d.PrimaryPath))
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

                TotalCount = RecognizedCount = Tasks.Count;
                SkippedCount = retained.Count;
                _splitDone = false;
                _splitStoppedByUser = false;
                SplitProgress = Progress = 0;
                ProgressText = $"0/{TotalCount}";
                FlushPendingScanProgress();
                NotifyStatsChanged();
            }, commitToken, () => request.IsCurrent);

            await AwaitScanPresentationAsync(AwaitDisplayRefreshAsync, commitToken);
            if (!request.IsCurrent) return;

            LogService.Split($"Split scan done: rows={Tasks.Count}, diagnostics={ScanDiagnostics.Count}, totalMs={scanTiming.ElapsedMilliseconds}");
            if (Tasks.Count == 0 && ScanDiagnostics.Count > 0)
                LocalInsights.RecordScanOnlyBlocked("Split", ScanDiagnostics.Select(d => d.DiagnosticCode), scanTiming.ElapsedMilliseconds);

            await ApplyScanResultAsync(() =>
            {
                if (result.Status == ScanOperationStatus.Completed)
                    CompleteScanSnapshot();
                SetStatus(result.Status == ScanOperationStatus.Failed ? "ScanStatus_Failed" : "SplitPage_Status_ScanDone", TotalCount);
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

    private static SplitTaskItem CreateScanTask(LivePhotoDiscoveryItem item) => new()
    {
        SourceFileName = Path.GetFileName(item.FilePath),
        SourcePath = item.FilePath,
        SecondaryPath = item.PairedVideoPath,
        FileSize = FileSizeFormatter.Format(item.FileSizeBytes),
        FileSizeBytes = item.FileSizeBytes,
        DateTaken = item.LastWriteTime,
        BaseName = Path.GetFileNameWithoutExtension(item.FilePath),
        AppendedVideoLength = item.AppendedVideoLength,
        DetectedProtocol = item.Protocol,
        Status = ProcessStatus.Pending,
        Details = ResourceService.GetString("SplitPage_Task_Pending")
    };

    // ── Secondary & Primary Actions ───────────────────────────────

    public void RemoveTask(SplitTaskItem task)
    {
        if (task == null || IsScanning || IsProcessing) return;
        Tasks.Remove(task);
        for (int i = 0; i < Tasks.Count; i++)
            Tasks[i].Index = i + 1;
        TotalCount = Tasks.Count;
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

        if (_splitStoppedByUser || _splitDone)
        {
            if (_splitStoppedByUser)
                await ShowSplitCancelledDialogAsync();
            else
                await ShowSplitAlreadyDoneDialogAsync();
            return;
        }

        if (Tasks.Count == 0)
        {
            await ShowEmptyQueueDialogAsync("Split");
            return;
        }

        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            await ShowNoOutputDirectoryDialogAsync("Split");
            return;
        }

        if (BatchWorkCoordinator.Instance.IsAnyOtherWorkbenchProcessing(this))
        {
            await ShowOtherPageProcessingDialogAsync();
            return;
        }

        // Reset sort & filter before execution so user watches queue progress in order
        SortIndex = 0;
        SortDescending = false;
        FilterStatus = null;
        SearchFilterText = string.Empty;
        RefreshTaskView();

        await RunSplitTasksAsync(showCompletionDialog: true);
    }

    /// <summary>
    /// Executes the split pipeline directly (also callable by headless end-to-end verification tests).
    /// </summary>
    public async Task RunSplitTasksAsync(bool showCompletionDialog = true)
    {
        SplitMediaFormat outputFormat;
        bool isExplicitSelection = ProtocolIndex != 0 || OutputFormatIndex != 0;
        IDisposable? insights = LocalInsights.Begin("Split", selection: isExplicitSelection ? "Explicit" : "Default");
        void CompleteInsights()
        {
            insights?.Dispose();
            insights = null;
        }

        if (ScanDiagnostics.Count > 0)
            LocalInsights.RecordScanIssueCodes(ScanDiagnostics.Select(d => d.DiagnosticCode));
        try
        {
            outputFormat = ProductSelectionAdapter.Split(ProtocolIndex, OutputFormatIndex);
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
        bool overwriteExisting = OverwriteExisting;
        bool keepVideoStabilizationEdges = AppSettingsService.GetValue("KeepVideoStabilizationEdges", false);
        string? inputDirectory = AppSettingsService.GetValue("IsOutputPreserveSubfolderStructure", true)
            ? InputDirectory
            : null;
        int sourceAction = AfterCompletionActionIndex;
        string sourceArchive = OriginalDirectory;
        var succeededThisRun = new ConcurrentBag<SplitTaskItem>();
        string capabilityDiagnostic = string.Empty;

        try
        {
            Directory.CreateDirectory(outputDir);
            await Task.Run(async () =>
            {
                capabilityDiagnostic = ProductOutcomePresentation.CapabilityDiagnostic(() => ProductCapabilityQuery.Query(outputFormat));
                var tasksToProcess = Tasks.Where(t => t.Status != ProcessStatus.Success).ToList();
                using var originals = new SourceInputProtection(Tasks.SelectMany(t => new[] { t.SourcePath, t.SecondaryPath }));
                if (!originals.IsComplete)
                {
                    _splitOperationFailed = true;
                    LocalInsights.RecordFailure(new("Inspection", "SourceProtectionFailed", "SourceProtection", "confirmed"));
                    LocalInsights.SetTaskStatus("PreparationFailed");
                    string diag = originals.Diagnostic ?? "来源保护未完成，未生成输出。";
                    await UiDispatcher.InvokeAsync(() =>
                    {
                        if (BatchWorkCoordinator.Instance.IsClosing || _isCleaningUp) return;
                        foreach (var task in tasksToProcess)
                        {
                            task.Details = diag;
                            task.Status = ProcessStatus.Failed;
                        }
                        NotifyStatsChanged();
                    });
                    return;
                }

                bool involvesTranscode = outputFormat != SplitMediaFormat.KeepSource || keepVideoStabilizationEdges;
                int maxParallel = BatchConcurrencyPolicy.ResolveSplitParallelism(
                    involvesTranscode,
                    HardwareService.ShouldPreferHardwareAcceleration());
                using var semaphore = new SemaphoreSlim(maxParallel, maxParallel);
                var pendingTasks = new List<Task>();
                int localCompletedCount = Tasks.Count(t => t.Status == ProcessStatus.Success);
                _completedTasksCount = localCompletedCount;
                object lockObj = new();

                async Task ProcessTaskAsync(SplitTaskItem task)
                {
                    await semaphore.WaitAsync(token);
                    bool activeCounted = false;
                    try
                    {
                        PauseEvent.Wait(token);
                        Interlocked.Increment(ref _activeWorkerCount);
                        activeCounted = true;
                        token.ThrowIfCancellationRequested();

                        UiDispatcher.Post(() =>
                        {
                            if (!BatchWorkCoordinator.Instance.IsClosing && !_isCleaningUp)
                                UpdateTaskStarted(task);
                        });

                        bool isSuccess = false;
                        string detailMessage = string.Empty;
                        bool isCanceled = false;
                        string outputImagePath = string.Empty;
                        string outputVideoPath = string.Empty;
                        ProductOperationOutcome? outcome = null;

                        try
                        {
                            string outputBaseName = ComputeOutputBaseName(task);
                            outcome = await LivePhotoSplitService.SplitWithOutcomeAsync(
                                task.SourcePath,
                                outputDir,
                                outputFormat,
                                token,
                                inputDirectory,
                                outputBaseName,
                                overwriteExisting,
                                task.SecondaryPath,
                                keepVideoStabilizationEdges: keepVideoStabilizationEdges, captureSourceAction: sourceAction is 1 or 2);

                            isSuccess = outcome.IsSuccess;
                            isCanceled = outcome.Status == ProductOperationStatus.Cancelled;
                            outputImagePath = outcome.CommittedOutputs.FirstOrDefault(o => o.Role == "PrimaryImage")?.Path ?? string.Empty;
                            outputVideoPath = outcome.CommittedOutputs.FirstOrDefault(o => o.Role == "MotionVideo")?.Path ?? string.Empty;
                            if (isSuccess) succeededThisRun.Add(task);
                            detailMessage = ProductOutcomePresentation.Status(outcome);
                        }
                        catch (OperationCanceledException)
                        {
                            isCanceled = true;
                            detailMessage = ResourceService.GetString("Task_Cancelled");
                        }
                        catch (Exception ex)
                        {
                            if (token.IsCancellationRequested)
                            {
                                isCanceled = true;
                                detailMessage = ResourceService.GetString("Task_Cancelled");
                            }
                            else
                            {
                                isSuccess = false;
                                detailMessage = ResourceService.Format("Task_Error", ex.Message);
                                LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Split"));
                                LogService.Split($"Split failed for {task.SourcePath}: {ex.Message}", LogLevel.Error, ex);
                            }
                        }

                        int currentCompleted = 0;
                        if (!isCanceled)
                        {
                            lock (lockObj)
                            {
                                localCompletedCount++;
                                currentCompleted = localCompletedCount;
                                _completedTasksCount = currentCompleted;
                            }
                        }

                        await UiDispatcher.InvokeAsync(() =>
                        {
                            if (BatchWorkCoordinator.Instance.IsClosing || _isCleaningUp) return;
                            task.LastOutcome = outcome;
                            task.OutcomeSummary = outcome is null
                                ? detailMessage
                                : ProductOutcomePresentation.Describe(outcome, capabilityDiagnostic);
                            task.OutputImagePath = outcome?.HasUsableOutputs == true ? outputImagePath : string.Empty;
                            task.OutputVideoPath = outcome?.HasUsableOutputs == true ? outputVideoPath : string.Empty;

                            if (isCanceled)
                                UpdateTaskCancelled(task, detailMessage);
                            else
                                UpdateTaskCompleted(task, isSuccess, detailMessage, currentCompleted);
                        });

                        if (isCanceled)
                            throw new OperationCanceledException();
                    }
                    finally
                    {
                        if (activeCounted)
                            Interlocked.Decrement(ref _activeWorkerCount);
                        try { semaphore.Release(); } catch (ObjectDisposedException) { }
                    }
                }

                try
                {
                    foreach (var task in tasksToProcess)
                    {
                        if (token.IsCancellationRequested) break;
                        pendingTasks.Add(ProcessTaskAsync(task));

                        if (pendingTasks.Count >= maxParallel)
                        {
                            Task completed = await Task.WhenAny(pendingTasks);
                            pendingTasks.Remove(completed);
                            try { await completed; }
                            catch (OperationCanceledException) { break; }
                        }
                    }

                    if (!token.IsCancellationRequested)
                        await Task.WhenAll(pendingTasks);

                    token.ThrowIfCancellationRequested();
                }
                finally
                {
                    try { await Task.WhenAll(pendingTasks); } catch { }
                }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            int total = Tasks.Count;
            int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
            int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);
            int unprocessed = total - succeeded - failed;
            double elapsed = _stopwatch.Elapsed.TotalSeconds;
            LogService.Split($"Split cancelled by user after {elapsed:F1}s, completed {_completedTasksCount}/{TotalCount}");
            SetStatus("Status_SplitStoppedSummary", total, elapsed, succeeded, failed, unprocessed);
        }
        catch (Exception ex) when (LivePhotoScanSupport.CanReportOperationFailure(ex))
        {
            _splitOperationFailed = true;
            LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Preparation"));
            LocalInsights.SetTaskStatus("PreparationFailed");
            ReportImportFailure(ex, OutputDirectory);
        }
        finally
        {
            _stopwatch.Stop();
            bool wasCancelled = _cancelledByUser;

            // Source post-processing (only for tasks that succeeded in this run; never overwrites originals)
            if (!wasCancelled && !_splitOperationFailed && sourceAction is 1 or 2)
            {
                foreach (var task in succeededThisRun)
                {
                    if (token.IsCancellationRequested || BatchWorkCoordinator.Instance.IsClosing) break;
                    try
                    {
                        var outcome = task.LastOutcome ?? throw new IOException("Missing completion receipt.");
                        string[] paths = new[] { task.SourcePath, task.SecondaryPath }
                            .Where(p => !string.IsNullOrWhiteSpace(p))
                            .Select(p => p!)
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
                        LocalInsights.RecordItem(new("Split", task.LastOutcome?.RequestedSelection.TargetProtocol?.ToString(), null,
                            0, 0, 0, LocalInsights.Describe(ex, "SourcePostProcessing"),
                            task.LastOutcome?.SourceProtocol?.ToString(), ExportCompleted: task.LastOutcome?.HasUsableOutputs == true));
                        task.OutcomeSummary += Environment.NewLine + ResourceService.GetString("ProductWarning_SourceAction") + ": " + ex.Message;
                        task.Details = ResourceService.GetString("ProductWarning_SourceAction") + ": " + ex.Message;
                        NotifyStatsChanged();
                        LogService.Split("Source post-processing failed: " + ex.Message, LogLevel.Warning, ex);
                    }
                }
            }

            wasCancelled = _cancelledByUser;
            FinalizeRunState();
            CompleteInsights();

            if (showCompletionDialog && Tasks.Count > 0 && !_isCleaningUp && !_splitOperationFailed)
            {
                if (wasCancelled)
                    await ShowSplitCancelledDialogAsync();
                else
                    await ShowSplitAlreadyDoneDialogAsync();
            }
        }
    }

    private string ComputeOutputBaseName(SplitTaskItem task)
    {
        string baseName = Path.GetFileNameWithoutExtension(task.SourcePath);
        string rendered = LivePhotoMergeService.RenderNamingTemplate(
            CustomNamingPattern, baseName, ProtocolIndex, task.Index, task.SourcePath);
        return LivePhotoMergeService.SanitizeOutputStem(rendered, baseName);
    }

    private void UpdateTaskStarted(SplitTaskItem task)
    {
        task.LastOutcome = null;
        task.OutcomeSummary = string.Empty;
        task.IsCancelled = false;
        task.OutputImagePath = string.Empty;
        task.OutputVideoPath = string.Empty;
        task.Status = ProcessStatus.Processing;
        task.ProgressText = "0%";
        task.Details = ResourceService.GetString("SplitPage_Task_Processing");
        NotifyStatsChanged();
        TaskStartedForScroll?.Invoke(this, task);
    }

    private void UpdateTaskCancelled(SplitTaskItem task, string detailMessage)
    {
        task.IsCancelled = true;
        task.Status = ProcessStatus.Cancelled;
        task.ProgressText = "0%";
        task.Details = detailMessage;
        NotifyStatsChanged();
    }

    private void UpdateTaskCompleted(SplitTaskItem task, bool isSuccess, string detailMessage, int completedCount)
    {
        task.Status = isSuccess ? ProcessStatus.Success : ProcessStatus.Failed;
        task.ProgressText = isSuccess ? "100%" : "0%";
        task.Details = detailMessage;
        NotifyStatsChanged();

        if (completedCount >= Tasks.Count && Tasks.Count > 0)
            ProcessingCompletedForScroll?.Invoke(this, EventArgs.Empty);
    }

    private async Task ShowSplitAlreadyDoneDialogAsync()
    {
        int total = Tasks.Count;
        int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
        int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);

        string message =
            ResourceService.Format("Msg_SplitCompletedSummary", total, succeeded, failed) +
            Environment.NewLine + Environment.NewLine +
            ResourceService.GetString("Msg_SplitCompletedDescription");

        bool openOutput = await DialogService.ShowConfirmAsync(
            ResourceService.GetString("Msg_SplitCompletedTitle"),
            message,
            primaryText: ResourceService.GetString("Msg_OpenOutputFolder"),
            closeText: ResourceService.GetString("Msg_GotIt"));

        if (openOutput)
            await OpenSplitOutputFolderAsync();
    }

    private async Task ShowSplitCancelledDialogAsync()
    {
        int total = Tasks.Count;
        int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
        int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);
        int unprocessed = total - succeeded - failed;

        string message =
            ResourceService.Format("Msg_SplitCancelledSummary", total, succeeded, failed, unprocessed) +
            Environment.NewLine + Environment.NewLine +
            ResourceService.GetString("Msg_SplitCompletedDescription");

        bool openOutput = await DialogService.ShowConfirmAsync(
            ResourceService.GetString("Msg_TaskCancelledTitle"),
            message,
            primaryText: ResourceService.GetString("Msg_OpenOutputFolder"),
            closeText: ResourceService.GetString("Msg_GotIt"));

        if (openOutput)
            await OpenSplitOutputFolderAsync();
    }

    // ── Base Class Overrides ──────────────────────────────────────

    protected override void OnScanStateChanged(bool isScanning)
    {
        OnPropertyChanged(nameof(ScanButtonText));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(FooterProgressValue));
    }

    protected override void OnBeginScanSession()
    {
        _splitLocalScanTotal = 0;
        _splitLocalScanProcessed = 0;
        OnPropertyChanged(nameof(ElapsedTimeText));
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnApplyScanProgress(WorkProgressSnapshot snapshot)
    {
        _splitLocalScanTotal = snapshot.Total;
        _splitLocalScanProcessed = snapshot.Completed;
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnCompleteScanSnapshot()
    {
        _splitLocalScanProcessed = _splitLocalScanTotal;
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnInitializeRunState()
    {
        _splitOperationFailed = false;
        _splitStoppedByUser = false;
        _splitDone = false;
        HasProblematicItems = false;
        _completedTasksCount = 0;
        _lastUiProgressCompleted = -1;
        _lastReportedElapsedSecond = -1;
        SplitProgress = 0;
        Progress = 0;
        ProgressText = $"0/{TotalCount}";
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
            _splitStoppedByUser = true;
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
        else if (!_splitOperationFailed)
        {
            _splitDone = true;
            if (TotalCount > 0)
            {
                SplitProgress = (_completedTasksCount * 100.0) / TotalCount;
                Progress = SplitProgress;
                ProgressText = $"{_completedTasksCount}/{TotalCount}";
            }

            if (SplitProgress >= 100)
            {
                ProgressBarState = ProgressBarState.Success;
                CompleteScanSnapshot();

                int total = Tasks.Count;
                int succeeded = Tasks.Count(t => t.Status == ProcessStatus.Success);
                int failed = Tasks.Count(t => t.Status == ProcessStatus.Failed);
                double elapsed = _stopwatch.Elapsed.TotalSeconds;

                SetStatus("Status_SplitCompletedSummary", total, elapsed, succeeded, failed);
                LogService.Split($"Split completed: {succeeded} succeeded, {failed} failed in {elapsed:F1}s");
                NotificationService.ShowBatchCompleted(
                    ResourceService.GetString("Notif_Feature_Split"),
                    succeeded,
                    failed,
                    elapsed,
                    OutputDirectory);
            }

            HasProblematicItems = Tasks.Any(t => t.Status == ProcessStatus.Failed);
            OnPropertyChanged(nameof(ShowProblematicItemsAction));
        }

        OnPropertyChanged(nameof(ActionBtnText));
    }

    protected override void OnClearState()
    {
        ResetScanResults();
        ThumbnailCacheService.Instance.AdvanceGeneration();
        FilterStatus = null;
        HasProblematicItems = false;
        SetStatus("SplitPage_Status_Cleared");
    }

    protected override void ResetScanResults()
    {
        _lastScanScope = null;
        Tasks.ReplaceRangeIfChanged([]);
        ClearVisibleScanLists();
        UpdateIsQueueEmpty(0);
        TotalCount = 0;
        RecognizedCount = 0;
        SkippedCount = 0;
        _completedTasksCount = 0;
        SplitProgress = 0;
        Progress = 0;
        ProgressText = "0/0";
        _splitStoppedByUser = false;
        _splitDone = false;
        _splitLocalScanTotal = 0;
        _splitLocalScanProcessed = 0;
        _stopwatch.Reset();
        NotifyStatsChanged();
        OnPropertyChanged(nameof(ActionBtnText));
    }

    protected override void OnScanningEnded()
    {
        // Always release _scanLease via base.OnScanningEnded() even when closing,
        // otherwise ApplicationShutdown.StopAndDrainAsync deadlocks waiting for WorkLifetime idle.
        base.OnScanningEnded();
        _scanCancellationTokenSource?.Dispose();
        _scanCancellationTokenSource = null;
    }

    private void UiUpdateTimer_Tick(object? sender, EventArgs e)
    {
        if (TotalCount == 0) return;

        int currentCompleted = _completedTasksCount;
        if (currentCompleted != _lastUiProgressCompleted)
        {
            _lastUiProgressCompleted = currentCompleted;
            SplitProgress = (currentCompleted * 100.0) / TotalCount;
            Progress = SplitProgress;
            ProgressText = $"{currentCompleted}/{TotalCount}";
            OnPropertyChanged(nameof(FooterProgressValue));
            OnPropertyChanged(nameof(FooterStatusText));
        }

        CheckAndApplyPendingState();

        if (IsPaused && _stopwatch.IsRunning)
            _stopwatch.Stop();
        else if (!IsPaused && !_stopwatch.IsRunning && !_splitStoppedByUser && !_splitDone)
            _stopwatch.Start();

        int currentSecond = (int)_stopwatch.Elapsed.TotalSeconds;
        if (currentSecond != _lastReportedElapsedSecond)
        {
            _lastReportedElapsedSecond = currentSecond;
            OnPropertyChanged(nameof(ElapsedTimeText));
        }
    }

    // ── Folder Commands ───────────────────────────────────────────

    private async Task OpenSplitInputFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(InputDirectory)) return;
        if (!Directory.Exists(InputDirectory))
        {
            await ShowInvalidInputDirectoryDialogAsync();
            return;
        }
        FilePickerService.OpenFolderInExplorer(InputDirectory);
    }

    private Task OpenSplitOutputFolderAsync()
    {
        if (!string.IsNullOrWhiteSpace(OutputDirectory))
            FilePickerService.OpenFolderInExplorer(OutputDirectory);
        return Task.CompletedTask;
    }

    private Task OpenSplitOriginalDirAsync()
    {
        if (!string.IsNullOrWhiteSpace(OriginalDirectory))
            FilePickerService.OpenFolderInExplorer(OriginalDirectory);
        return Task.CompletedTask;
    }
}
