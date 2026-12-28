using System;
using System.Collections.Generic;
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
/// Zero-WinUI ViewModel for RepairPage.
/// Scans folders for Apple/Samsung Live Photos and standalone media, runs native metadata & orientation
/// diagnosis, groups paired rows, filters by type/status, and executes non-destructive repairs.
/// </summary>
public sealed partial class RepairViewModel : BatchWorkViewModelBase
{
    private Stopwatch _stopwatch = new();
    private bool _repairStoppedByUser;
    private bool _repairDone;
    private int _repairLocalScanTotal;
    private int _repairLocalScanProcessed;
    private int _totalRepairEntries;
    private volatile int _completedEntriesCount;
    private bool _previousIsOutputToDirectory;

    private readonly DispatcherTimer _uiUpdateTimer;
    private CollectionViewUpdater<RepairTaskItem>? _filteredUpdater;

    private IAsyncRelayCommand? _openRepairInputFolderCommand;
    private IRelayCommand? _openRepairOutputFolderCommand;

    /// <summary>
    /// Delegate invoked by ToggleProcessAsync to ask the UI layer to confirm RepairOptions.
    /// When null (e.g. headless tests), repair runs directly with current RepairOptions.
    /// </summary>
    public Func<RepairOptionsPromptCounts, Task<bool>>? ConfirmRepairOptionsAsync { get; set; }

    public RepairOptions RepairOptions { get; } = new()
    {
        FixImageRotation = true,
        StripImageThumbnail = false,
        FixHeicOrientation = true,
        FixVideoRotation = true
    };

    public RepairViewModel(
        IUiDispatcher? uiDispatcher = null,
        IDialogService? dialogService = null,
        INotificationService? notificationService = null,
        IFilePickerService? filePickerService = null)
        : base(uiDispatcher, dialogService, notificationService, filePickerService)
    {
        SetStatus("RepairPage_Status_Ready");
        _isOutputToDirectory = AppSettingsService.GetValue(nameof(IsOutputToDirectory), false);
        _previousIsOutputToDirectory = _isOutputToDirectory;

        _uiUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _uiUpdateTimer.Tick += UiUpdateTimer_Tick;

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public event EventHandler<RepairTaskItem>? TaskStartedForScroll;
    public event EventHandler? ProcessingCompletedForScroll;

    protected override string ProcessingStatusKey => "RepairPage_Status_Running";
    protected override string ProcessingStatusText => ResourceService.Format("RepairPage_Status_Running");

    public BulkObservableCollection<RepairTaskItem> Tasks { get; } = [];
    public BulkObservableCollection<RepairTaskItem> FilteredTasks { get; } = [];

    // ── Directories & Mode ────────────────────────────────────────

    [ObservableProperty]
    private string _inputDirectory = string.Empty;

    partial void OnInputDirectoryChanged(string value)
    {
        _openRepairInputFolderCommand?.NotifyCanExecuteChanged();
        _openRepairOutputFolderCommand?.NotifyCanExecuteChanged();
        OutputDirectory = string.Empty;

        if (!string.IsNullOrWhiteSpace(value) && !IsProcessing)
            _ = ScanChangedDirectoryAsync(value);
    }

    [ObservableProperty]
    private string _outputDirectory = string.Empty;

    partial void OnOutputDirectoryChanged(string value) =>
        _openRepairOutputFolderCommand?.NotifyCanExecuteChanged();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsInPlaceMode))]
    [NotifyPropertyChangedFor(nameof(OutputModeText))]
    private bool _isOutputToDirectory;

    partial void OnIsOutputToDirectoryChanged(bool value)
    {
        AppSettingsService.SetValue(nameof(IsOutputToDirectory), value);
        _openRepairOutputFolderCommand?.NotifyCanExecuteChanged();

        bool turnedOn = value && !_previousIsOutputToDirectory;
        _previousIsOutputToDirectory = value;

        if (turnedOn && !IsDirectoryPanelOpen)
            IsDirectoryPanelOpen = true;

        if (value && string.IsNullOrWhiteSpace(OutputDirectory) &&
            !string.IsNullOrWhiteSpace(InputDirectory) && Directory.Exists(InputDirectory))
        {
            OutputDirectory = Path.Combine(InputDirectory, ResourceService.GetString("OutputDir_RepairedPhotos"));
        }
    }

    internal void RestoreOutputMode() =>
        IsOutputToDirectory = AppSettingsService.GetValue(nameof(IsOutputToDirectory), false);

    public bool IsInPlaceMode => !IsOutputToDirectory;

    public string OutputModeText => IsOutputToDirectory
        ? ResourceService.GetString("RepairPage_OutputSwitch.OnContent")
        : ResourceService.GetString("RepairPage_OutputSwitch.OffContent");

    [ObservableProperty]
    private bool _isDirectoryPanelOpen = true;

    // ── Diagnostic Counters ───────────────────────────────────────

    [ObservableProperty] private int _totalPhotosCount;
    [ObservableProperty] private int _thumbCorrectCount;
    [ObservableProperty] private int _thumbErrorCount;
    [ObservableProperty] private int _totalPairsCount;
    [ObservableProperty] private int _standaloneImagesCount;
    [ObservableProperty] private int _standaloneVideosCount;

    // ── Filters ───────────────────────────────────────────────────

    [ObservableProperty]
    private int _filterMode; // 0=All, 1=LivePhotos, 2=StandaloneImg, 3=StandaloneVid

    partial void OnFilterModeChanged(int value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(CombinedFilterText));
    }

    [ObservableProperty]
    private int _repairStatusFilter; // 0=All, 1=NeedsRepair, 2=Perfect, 3=Issues

    partial void OnRepairStatusFilterChanged(int value)
    {
        ApplyFilter();
        OnPropertyChanged(nameof(CombinedFilterText));
    }

    [ObservableProperty]
    private bool _isFilterEnabled;

    partial void OnIsFilterEnabledChanged(bool value)
    {
        if (!value)
        {
            FilterMode = 0;
            RepairStatusFilter = 0;
            UpdateFilteredTasks(Tasks.ToArray());
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowProblematicItemsAction))]
    private bool _hasProblematicItems;

    public bool ShowProblematicItemsAction => HasProblematicItems && !IsProcessing;
    public bool ShowFilterBar => Tasks.Count > 0;

    public string CombinedFilterText
    {
        get
        {
            string typeText = FilterMode switch
            {
                1 => ResourceService.GetString("RepairPage_FilterPairs"),
                2 => ResourceService.GetString("RepairPage_FilterStandaloneImg"),
                3 => ResourceService.GetString("RepairPage_FilterStandaloneVid"),
                _ => ResourceService.GetString("RepairPage_FilterAll")
            };
            string statusText = RepairStatusFilter switch
            {
                1 => ResourceService.GetString("RepairPage_FilterStatusRepair"),
                2 => ResourceService.GetString("RepairPage_FilterStatusPerfect"),
                3 => ResourceService.GetString("Queue_Filter_Issues.Text"),
                _ => ResourceService.GetString("RepairPage_FilterStatusAll")
            };
            return $"{typeText}  |  {statusText}";
        }
    }

    [RelayCommand]
    private void SetTypeFilter(string parameter)
    {
        if (int.TryParse(parameter, out int value))
            FilterMode = value;
    }

    [RelayCommand]
    private void SetStatusFilter(string parameter)
    {
        if (int.TryParse(parameter, out int value))
            RepairStatusFilter = value;
    }

    [RelayCommand]
    private void ResetFilter()
    {
        FilterMode = 0;
        RepairStatusFilter = 0;
    }

    [RelayCommand]
    public void ViewProblematicItems()
    {
        IsFilterEnabled = true;
        FilterMode = 0;
        RepairStatusFilter = 3;
    }

    // ── Footer & Action Properties ────────────────────────────────

    public int PendingCount => Tasks.Count(t => t.Entries.Any(e => e.NeedsRepair && e.Status == ProcessStatus.Pending && e.ExecutionStatus == null && !e.IsCancelled));
    public int ProcessingCount => Tasks.Count(t => t.Status == ProcessStatus.Processing);
    public int SuccessCount => Tasks.Count(t => t.Status == ProcessStatus.Success);
    public int FailedCount => Tasks.Count(t => t.Status == ProcessStatus.Failed);
    public int CancelledCount => Tasks.Count(t => t.Status == ProcessStatus.Cancelled || t.Entries.Any(e => e.IsCancelled));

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
                return _repairLocalScanTotal > 0 ? (_repairLocalScanProcessed * 100.0 / _repairLocalScanTotal) : 0;
            if (_repairLocalScanTotal > 0 && !IsProcessing && !_repairDone)
                return 100.0;
            return Progress;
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

            if (_repairStoppedByUser) return ResourceService.GetString("Status_StoppedSimple");
            if (_repairDone && Progress >= 100) return ResourceService.GetString("Status_DoneSimple");
            return Status;
        }
    }

    public bool ShowFooterTotal => Tasks.Count > 0;
    public int FooterTotalCount => Tasks.Count;
    public bool ShowFooterSuccess => SuccessCount > 0;
    public bool ShowFooterFailed => FailedCount > 0;
    public bool ShowFooterUnprocessed => !_repairStoppedByUser && PendingCount > 0;
    public bool ShowFooterCancelled => _repairStoppedByUser && CancelledCount > 0;

    public string ScanButtonText => IsScanning
        ? ResourceService.GetString("RepairPage_DynamicCancelText")
        : ResourceService.GetString("RepairPage_DynamicScanText");

    public override string ActionBtnText
    {
        get
        {
            if (IsProcessing)
                return _cancelledByUser
                    ? ResourceService.GetString("Btn_Stopping")
                    : ResourceService.GetString("Btn_Stop");
            return ResourceService.GetString("Btn_StartRepair");
        }
    }

    public Symbol ActionBtnSymbol => IsProcessing ? Symbol.Stop : Symbol.Wrench;
    public override bool IsProcessingAllowed => !IsScanning && Tasks.Count > 0;
    public override bool CanEditOutputConfiguration => !IsProcessing;

    public IAsyncRelayCommand OpenRepairInputFolderCommand =>
        _openRepairInputFolderCommand ??= new AsyncRelayCommand(OpenRepairInputFolderAsync, () => DirectoryHelper.CanOpenFolder(InputDirectory));

    public IRelayCommand OpenRepairOutputFolderCommand =>
        _openRepairOutputFolderCommand ??= new RelayCommand(OpenRepairOutputFolder, CanOpenRepairOutputFolder);

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(IsProcessing))
        {
            OnPropertyChanged(nameof(ActionBtnSymbol));
            OnPropertyChanged(nameof(ShowProblematicItemsAction));
            UpdateFilterEnabled();
        }
    }

    private void OnLanguageChanged(object? sender, string _)
    {
        UiDispatcher.Post(() =>
        {
            OnPropertyChanged(nameof(ScanButtonText));
            OnPropertyChanged(nameof(ActionBtnText));
            OnPropertyChanged(nameof(SecondaryBtnText));
            OnPropertyChanged(nameof(CombinedFilterText));
            OnPropertyChanged(nameof(OutputModeText));
            NotifyStatsChanged();
        });
    }

    // ── Filtering & Projection ────────────────────────────────────

    private void ClearFilteredTasks()
    {
        if (_filteredUpdater != null) _filteredUpdater.ClearImmediately();
        else FilteredTasks.Clear();
    }

    private void UpdateFilteredTasks(IReadOnlyList<RepairTaskItem> snapshot)
    {
        _filteredUpdater ??= new CollectionViewUpdater<RepairTaskItem>(FilteredTasks, action =>
        {
            UiDispatcher.Post(action);
            return true;
        });
        _filteredUpdater.Request(() => snapshot, publishAtomically: IsScanning);
    }

    private async Task AwaitFilteredTasksAsync()
    {
        Task? current;
        do
        {
            current = _filteredUpdater?.Completion;
            if (current != null) await current.ConfigureAwait(true);
        } while (current != _filteredUpdater?.Completion);
    }

    private void UpdateLivePhotoCounts()
    {
        TotalPairsCount = Tasks.Count(t => t.IsConfirmedLivePhoto);
        StandaloneImagesCount = Tasks.Count(t => !t.IsConfirmedLivePhoto && t.File1IsImage);
        StandaloneVideosCount = Tasks.Count(t => !t.IsConfirmedLivePhoto && !t.File1IsImage);
    }

    private void ApplyFilter()
    {
        if (FilterMode == 0 && RepairStatusFilter == 0)
        {
            int fileSeq = 1;
            for (int i = 0; i < Tasks.Count; i++)
            {
                var task = Tasks[i];
                task.Index = i + 1;
                task.File1Index = fileSeq++;
                task.File2Index = task.File2Entry != null ? fileSeq++ : 0;
            }
            UpdateFilteredTasks(Tasks.ToArray());
            return;
        }

        List<RepairTaskItem> result = FilterMode switch
        {
            1 => Tasks.Where(t => t.IsConfirmedLivePhoto).ToList(),
            2 => Tasks.Where(t => !t.IsConfirmedLivePhoto && t.Entries.Count == 1 && t.File1IsImage).ToList(),
            3 => Tasks.Where(t => t.Entries.Count == 1 && !t.File1IsImage).ToList(),
            _ => [.. Tasks]
        };

        if (RepairStatusFilter == 1)
            result = result.Where(t => t.Entries.Any(e => e.NeedsRepair)).ToList();
        else if (RepairStatusFilter == 2)
            result = result.Where(t => t.Entries.All(e => !e.NeedsRepair)).ToList();
        else if (RepairStatusFilter == 3)
            result = result.Where(t => t.Entries.Any(e => e.Status is ProcessStatus.Warning or ProcessStatus.Failed)).ToList();

        int seq = 1;
        for (int i = 0; i < result.Count; i++)
        {
            var task = result[i];
            task.Index = i + 1;
            task.File1Index = seq++;
            task.File2Index = task.File2Entry != null ? seq++ : 0;
        }

        UpdateFilteredTasks(result);
    }

    private void UpdateFilterEnabled()
    {
        bool canFilter = !IsScanning && !IsProcessing && Tasks.Count > 0;
        if (canFilter != IsFilterEnabled)
            IsFilterEnabled = canFilter;
        OnPropertyChanged(nameof(ShowFilterBar));
    }

    private void NotifyStatsChanged()
    {
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(ProcessingCount));
        OnPropertyChanged(nameof(SuccessCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(CancelledCount));
        OnPropertyChanged(nameof(ElapsedTimeText));
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(ShowFooterTotal));
        OnPropertyChanged(nameof(FooterTotalCount));
        OnPropertyChanged(nameof(ShowFooterSuccess));
        OnPropertyChanged(nameof(ShowFooterFailed));
        OnPropertyChanged(nameof(ShowFooterUnprocessed));
        OnPropertyChanged(nameof(ShowFooterCancelled));
        OnPropertyChanged(nameof(ShowFilterBar));
        OnPropertyChanged(nameof(ShowProblematicItemsAction));
    }

    // ── Scan & Diagnosis Pipeline ─────────────────────────────────

    private async Task ScanChangedDirectoryAsync(string directory)
    {
        try
        {
            await RunScanRequestAsync(true, request => ExecuteDirectoryScanAsync(directory, request));
        }
        catch (Exception error) when (LivePhotoScanSupport.CanReportOperationFailure(error))
        {
            LogService.Repair($"Directory scan failed: {error}", LogLevel.Error, error);
            SetStatus("Status_Error", error.Message);
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task ScanDirectoryAsync()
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
            await ShowNoInputDirectoryDialogAsync("Repair");
            return;
        }
        if (!Directory.Exists(InputDirectory))
        {
            await ShowInvalidInputDirectoryDialogAsync();
            return;
        }

        string directory = InputDirectory;
        await RunScanRequestAsync(true, request => ExecuteDirectoryScanAsync(directory, request), clearExisting: false);
    }

    public Task ScanFolderDirectAsync(string directory)
    {
        return RunScanRequestAsync(true, request => ExecuteDirectoryScanAsync(directory, request), clearExisting: true);
    }

    private async Task ExecuteDirectoryScanAsync(string inputDirectory, ScanRequestQueue.Request request)
    {
        if (!request.IsCurrent || BatchWorkCoordinator.Instance.IsClosing || _isCleaningUp) return;

        var scanTiming = Stopwatch.StartNew();
        IsScanning = true;

        if (IsOutputToDirectory && string.IsNullOrWhiteSpace(OutputDirectory))
            OutputDirectory = Path.Combine(inputDirectory, ResourceService.GetString("OutputDir_RepairedPhotos"));

        CancellationToken token = GetScanningToken(request.Token);
        IsDirectoryPanelOpen = false;

        var scannedTasks = new List<RepairTaskItem>();
        TotalPhotosCount = 0;
        ThumbCorrectCount = 0;
        ThumbErrorCount = 0;
        TotalPairsCount = 0;
        StandaloneImagesCount = 0;
        StandaloneVideosCount = 0;
        Progress = 0;
        ProgressText = "0/0";

        using var discoverySession = new DiscoveryInspectionSession();
        using var scanBatchContext = new RepairBatchContext
        {
            DiscoverySession = discoverySession,
            DiagnosticOptions = new()
            {
                FixImageRotation = true,
                StripImageThumbnail = true,
                FixHeicOrientation = true,
                FixVideoRotation = true
            }
        };

        SetStatus("Status_Scanning");
        BeginScanSession();
        await Task.Yield();
        NotifyStatusChanged();

        _scanCancelledByUser = false;
        _repairStoppedByUser = false;
        _repairDone = false;

        try
        {
            ThumbnailCacheService.Instance.AdvanceGeneration();
            token.ThrowIfCancellationRequested();

            var scanProgress = CreateScanProgressReporter();
            bool appleOnly = AppSettingsService.GetValue("IsAppleOnlyScanEnabled", true);
            var discovery = await Task.Run(() => LivePhotoDiscoveryService.ScanFilesAsync(
                new MergeScanOptions
                {
                    InputDirectory = inputDirectory,
                    Recursive = AppSettingsService.GetValue("IsRecursiveScanEnabled", false)
                },
                appleOnly ? DiscoveryScanMode.SplitOnly | DiscoveryScanMode.CidMatch : DiscoveryScanMode.All,
                token,
                scanProgress,
                session: discoverySession), token);

            token.ThrowIfCancellationRequested();
            if (discovery.Status == ScanOperationStatus.Failed)
            {
                var codes = discovery.Diagnostics
                    .Select(d => string.IsNullOrWhiteSpace(d.DiagnosticCode) ? d.Stage.ToString() : d.DiagnosticCode)
                    .ToList();
                if (codes.Count == 0) codes.Add("ScanFailed");
                LocalInsights.RecordScanOnlyBlocked("Repair", codes, scanTiming.ElapsedMilliseconds);
                SetStatus("Status_Error", discovery.ErrorMessage ?? string.Join("; ", discovery.Diagnostics.Select(d => d.Summary)));
                return;
            }

            bool partialScan = discovery.IsPartial;
            string scanProblems = string.Join("; ", discovery.Diagnostics
                .Where(d => d.Stage == ScanDiagnosticStage.Enumeration)
                .Select(d => d.PrimaryPath + ": " + d.Summary));

            var pairedWorkItems = new List<(string? imagePath, string? videoPath, string baseName)>();
            var standaloneWorkItems = new List<(string? imagePath, string? videoPath, string baseName)>();

            foreach (var pair in discovery.DualFilePairs)
                pairedWorkItems.Add((pair.Image.FilePath, pair.Video.FilePath, Path.GetFileNameWithoutExtension(pair.Image.FilePath)));

            foreach (var item in discovery.Items.Where(i => i.LivePhotoType != LivePhotoType.DualFile))
            {
                standaloneWorkItems.Add((
                    item.IsImage ? item.FilePath : null,
                    item.IsVideo ? item.FilePath : null,
                    Path.GetFileNameWithoutExtension(item.FilePath)));
            }

            pairedWorkItems.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.baseName, b.baseName));
            standaloneWorkItems.Sort((a, b) =>
            {
                int kind = (a.imagePath == null).CompareTo(b.imagePath == null);
                return kind != 0 ? kind : StringComparer.OrdinalIgnoreCase.Compare(a.baseName, b.baseName);
            });

            HashSet<string>? appleFiles = null;
            if (appleOnly)
            {
                appleFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in discovery.Items)
                {
                    try
                    {
                        var hint = await discoverySession.ReadPairingCandidateAsync(item.FilePath, token);
                        if (hint?.Protocol == SourceProtocol.AppleLivePhoto)
                            appleFiles.Add(item.FilePath);
                    }
                    catch (Exception ex) when (LivePhotoScanSupport.IsInputFailure(ex))
                    {
                        LogService.Repair($"Device discovery failed for '{item.FilePath}': {ex.Message}", LogLevel.Warning);
                    }
                }
            }

            int standaloneImg = standaloneWorkItems.Count(w => w.imagePath != null);
            int standaloneVid = standaloneWorkItems.Count(w => w.videoPath != null);
            int totalFiles = pairedWorkItems.Count * 2 + standaloneImg + standaloneVid;

            TotalPhotosCount = totalFiles;
            scanProgress.Report(new WorkProgressSnapshot(totalFiles, 0, Stage: ScanWorkStage.Diagnosing));

            int processedCount = 0;
            int entryIndex = 0;
            int taskGridIndex = 0;

            await Task.Run(async () =>
            {
                int parallel = BatchConcurrencyPolicy.ResolveRepairScanParallelism();
                bool heicRepairEnabled = AppSettingsService.GetValue("IsHeicRepairEnabled", false);
                bool nonLiveVideoEnabled = AppSettingsService.GetValue("IsNonLivePhotoVideoRepairEnabled", false);
                bool preloadVideoThumbnails = AppSettingsService.GetValue("IsRepairScanLoadThumbnail", false);

                // Paired items
                int pairBatchSize = Math.Max(1, parallel / 2);
                for (int batchStart = 0; batchStart < pairedWorkItems.Count; batchStart += pairBatchSize)
                {
                    if (token.IsCancellationRequested) break;
                    int batchEnd = Math.Min(batchStart + pairBatchSize, pairedWorkItems.Count);
                    int batchCount = batchEnd - batchStart;

                    var batchTasks = new (int wi, string baseName, Task<RepairFileEntryItem?> imgTask, Task<RepairFileEntryItem?> vidTask)[batchCount];
                    for (int bi = 0; bi < batchCount; bi++)
                    {
                        int wi = batchStart + bi;
                        var (imgPath, vidPath, baseName) = pairedWorkItems[wi];
                        batchTasks[bi] = (
                            wi,
                            baseName,
                            AnalyzeFileAndCreateEntryAsync(imgPath!, heicRepairEnabled, token, appleFiles, scanBatchContext),
                            AnalyzeFileAndCreateEntryAsync(vidPath!, heicRepairEnabled, token, appleFiles, scanBatchContext));
                    }

                    try { await Task.WhenAll(batchTasks.SelectMany(b => new[] { b.imgTask, b.vidTask })); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }

                    for (int bi = 0; bi < batchCount; bi++)
                    {
                        if (token.IsCancellationRequested) break;
                        var (wi, baseName, imgTask, vidTask) = batchTasks[bi];
                        RepairFileEntryItem? imgEntry = null;
                        RepairFileEntryItem? vidEntry = null;
                        try { imgEntry = await imgTask; } catch (OperationCanceledException) { }
                        try { vidEntry = await vidTask; } catch (OperationCanceledException) { }

                        if (imgEntry == null && vidEntry == null) continue;
                        taskGridIndex = wi + 1;
                        if (imgEntry != null) { entryIndex++; processedCount++; }
                        if (vidEntry != null) { entryIndex++; processedCount++; }

                        if (!nonLiveVideoEnabled && vidEntry?.AnalysisResult is { VideoDurationSeconds: > 3.5 })
                        {
                            vidEntry.NeedsRepair = false;
                            vidEntry.Details = ResourceService.GetString("RepairPage_Task_SkippedDuration");
                        }

                        if (vidEntry == null || !((vidEntry.AnalysisResult?.VideoDurationSeconds ?? 0.0) <= 3.5))
                        {
                            if (imgEntry != null)
                            {
                                int imgIdx = entryIndex - (vidEntry != null ? 1 : 0);
                                scannedTasks.Add(new RepairTaskItem(imgIdx, 0, baseName, isPaired: false, imgEntry) { Index = taskGridIndex });
                            }
                            if (vidEntry != null)
                            {
                                scannedTasks.Add(new RepairTaskItem(entryIndex, 0, baseName, isPaired: false, vidEntry) { Index = taskGridIndex + 1 });
                            }
                        }
                        else
                        {
                            RepairFileEntryItem file1 = imgEntry ?? vidEntry;
                            RepairFileEntryItem? file2 = imgEntry != null ? vidEntry : null;
                            int f1Idx = imgEntry != null ? entryIndex - 1 : entryIndex;
                            scannedTasks.Add(new RepairTaskItem(f1Idx, entryIndex, baseName, isPaired: true, file1, file2) { Index = taskGridIndex });
                        }

                        scanProgress.Report(new WorkProgressSnapshot(totalFiles, processedCount, 0, 0, ScanWorkStage.Diagnosing));
                    }
                }

                // Standalone items
                Task<RepairFileEntryItem?>[] standaloneBatch = Array.Empty<Task<RepairFileEntryItem?>>();
                for (int wi = 0; wi < standaloneWorkItems.Count; wi++)
                {
                    if (token.IsCancellationRequested) break;
                    if (wi % parallel == 0)
                    {
                        standaloneBatch = standaloneWorkItems
                            .Skip(wi)
                            .Take(parallel)
                            .Select(t => AnalyzeFileAndCreateEntryAsync((t.imagePath ?? t.videoPath)!, heicRepairEnabled, token, appleFiles, scanBatchContext))
                            .ToArray();
                        try { await Task.WhenAll(standaloneBatch); }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    }
                    if (token.IsCancellationRequested) break;

                    var (imgPath, vidPath, baseName) = standaloneWorkItems[wi];
                    RepairFileEntryItem? entry = null;
                    try { entry = await standaloneBatch[wi % parallel]; } catch (OperationCanceledException) { }
                    if (entry == null) continue;

                    entryIndex++;
                    processedCount++;
                    taskGridIndex++;

                    if (vidPath != null && !nonLiveVideoEnabled && entry.AnalysisResult is { VideoDurationSeconds: > 3.5 })
                    {
                        entry.NeedsRepair = false;
                        entry.Details = ResourceService.GetString("RepairPage_Task_SkippedDuration");
                    }

                    if (vidPath != null && preloadVideoThumbnails)
                    {
                        ThumbnailCacheService.Instance.Prefetch(vidPath, 128, token);
                    }

                    scannedTasks.Add(new RepairTaskItem(entryIndex, 0, baseName, isPaired: false, entry) { Index = taskGridIndex });
                    scanProgress.Report(new WorkProgressSnapshot(totalFiles, processedCount, 0, 0, ScanWorkStage.Diagnosing));
                }

                if (!token.IsCancellationRequested)
                    scanProgress.Report(new WorkProgressSnapshot(totalFiles, totalFiles, 0, 0, ScanWorkStage.PreparingResults));
            }, token);

            if (!request.IsCurrent) return;
            token.ThrowIfCancellationRequested();

            BeginScanPresentation();
            await ApplyScanResultAsync(() =>
            {
                Tasks.ReplaceRangeIfChanged(scannedTasks);
                ThumbErrorCount = scannedTasks.SelectMany(t => t.Entries).Count(e => e.NeedsRepair);
                ThumbCorrectCount = scannedTasks.SelectMany(t => t.Entries)
                    .Count(e => !e.NeedsRepair && e.AnalysisResult?.IssueType == RepairIssueType.Perfect);
                UpdateLivePhotoCounts();
                UpdateFilteredTasks(Tasks.ToArray());
                UpdateIsQueueEmpty(Tasks.Count);
                UpdateFilterEnabled();
                NotifyStatsChanged();
            }, token, () => request.IsCurrent);

            await AwaitScanPresentationAsync(AwaitFilteredTasksAsync, token);
            if (!request.IsCurrent) return;
            token.ThrowIfCancellationRequested();

            LogService.Repair($"Repair scan done: rows={Tasks.Count}, healthy={ThumbCorrectCount}, needsRepair={ThumbErrorCount}, totalMs={scanTiming.ElapsedMilliseconds}");
            FlushPendingScanProgress();
            CompleteScanSnapshot();

            if (totalFiles > 0)
                SetStatus("RepairPage_Status_ScanDone", ThumbCorrectCount, ThumbErrorCount);
            else
            {
                if (partialScan)
                {
                    var codes = discovery.Diagnostics
                        .Select(d => string.IsNullOrWhiteSpace(d.DiagnosticCode) ? d.Stage.ToString() : d.DiagnosticCode)
                        .ToList();
                    if (codes.Count == 0) codes.Add("PartialScan");
                    LocalInsights.RecordScanOnlyBlocked("Repair", codes, scanTiming.ElapsedMilliseconds);
                }
                IsDirectoryPanelOpen = true;
                SetStatus(partialScan ? "ScanStatus_PartialDetails" : "RepairPage_Status_ScanNoFiles", scanProblems);
            }
        }
        catch (OperationCanceledException)
        {
            if (request.IsCurrent) ClearCancelledScanResults();
        }
        catch (Exception ex)
        {
            if (!request.IsCurrent) return;
            LocalInsights.RecordScanOnlyBlocked("Repair", [LocalInsights.Describe(ex, "Discovery").Code], scanTiming.ElapsedMilliseconds);
            LogService.Repair($"ScanDirectory error: {ex.Message}", LogLevel.Error, ex);
            SetStatus("Status_Error", ex.Message);
        }
        finally
        {
            OnScanningEnded();
            if (request.IsCurrent) NotifyStatusChanged();
            _cancelledByUser = false;
        }
    }

    private static async Task<RepairFileEntryItem?> AnalyzeFileAndCreateEntryAsync(
        string filePath,
        bool heicRepairEnabled,
        CancellationToken token,
        HashSet<string>? appleFiles,
        RepairBatchContext? batchContext)
    {
        bool isImage = !(filePath.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) ||
                         filePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
        bool isHeicFile = filePath.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) ||
                          filePath.EndsWith(".heif", StringComparison.OrdinalIgnoreCase);

        RepairAnalysisResult analysis;
        try
        {
            analysis = batchContext == null
                ? await LivePhotoRepairService.AnalyzeFileAsync(filePath, token, defaultDevicesOnly: appleFiles != null)
                : await LivePhotoRepairService.AnalyzeFileInBatchAsync(filePath, token, appleFiles != null, batchContext);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        bool isSkippedHeic = isHeicFile && !heicRepairEnabled && !analysis.IsSamsungMotionPhoto && analysis.IssueType != RepairIssueType.Error;
        bool isSkippedOtherDevice = analysis.IssueType != RepairIssueType.Error && !analysis.IsSamsungMotionPhoto &&
                                    appleFiles != null && !appleFiles.Contains(filePath);
        if (isSkippedOtherDevice)
            analysis.IssueType = RepairIssueType.OtherDevice;

        string details;
        if (isSkippedOtherDevice)
            details = ResourceService.GetString("RepairPage_Task_SkippedNonApple");
        else if (isSkippedHeic)
            details = ResourceService.GetString("RepairPage_Task_SkippedHeic");
        else if (analysis.NeedsRepair)
            details = ResourceService.GetString("RepairPage_Task_WaitingRepair");
        else if (analysis.IssueType == RepairIssueType.Perfect)
            details = ResourceService.GetString("RepairPage_Task_SkippedNoIssue");
        else if (analysis.IssueType is RepairIssueType.Limited or RepairIssueType.Error)
            details = analysis.IssueDescription;
        else
            details = ResourceService.GetString("RepairPage_Task_Skipped");

        return new RepairFileEntryItem
        {
            FileName = Path.GetFileName(filePath),
            FilePath = filePath,
            IsImage = isImage,
            IssueDescription = FormatDiagnosisLabels(analysis),
            NeedsRepair = analysis.NeedsRepair && !isSkippedHeic,
            IsImageRepairDisabled = isSkippedHeic,
            Status = analysis.IssueType == RepairIssueType.Error ? ProcessStatus.Failed : ProcessStatus.Pending,
            Details = details,
            AnalysisResult = analysis
        };
    }

    private static string MakeAtomicTag(string tagContent)
    {
        if (string.IsNullOrEmpty(tagContent)) return "[]";
        string inner = tagContent.Replace(' ', '\u00A0');
        return "[" + inner + "]";
    }

    private static string FormatDiagnosisLabels(RepairAnalysisResult analysis)
    {
        if (analysis.IssueType == RepairIssueType.Error)
            return MakeAtomicTag(ResourceService.GetString("Tag_ReadError"));
        if (analysis.IssueType is RepairIssueType.NonApple or RepairIssueType.OtherDevice)
            return MakeAtomicTag(ResourceService.GetString("Tag_NonApple"));

        var labels = new List<string>();
        if (analysis.NeedsImageOrientationRepair && analysis.RotationAngle != 0)
            labels.Add(MakeAtomicTag(ResourceService.Format("Tag_RotationLabel", analysis.RotationAngle)));
        if (analysis.NeedsImageOrientationRepair && analysis.ImageOrientation is (2 or 4 or 5 or 7))
            labels.Add(MakeAtomicTag(ResourceService.GetString("Tag_OrientationMirror")));
        if (analysis.HasHeicOrientationConflict)
            labels.Add(MakeAtomicTag(ResourceService.GetString("Tag_OrientationAngleMismatch")));
        if (analysis.HasThumbnail)
            labels.Add(MakeAtomicTag(ResourceService.GetString("Tag_ExtraThumbnail")));
        if (analysis.VideoRotationAngle != 0)
            labels.Add(MakeAtomicTag(ResourceService.Format("Tag_VideoRotation", analysis.VideoRotationAngle)));
        if (analysis.VideoTrackTransform == "flip_vertical")
            labels.Add(MakeAtomicTag(ResourceService.GetString("Tag_FlipVertical")));
        else if (analysis.VideoTrackTransform == "flip_horizontal")
            labels.Add(MakeAtomicTag(ResourceService.GetString("Tag_FlipHorizontal")));
        else if (analysis.NeedsEmbeddedVideoTransform && analysis.VideoRotationAngle == 0)
            labels.Add(MakeAtomicTag(ResourceService.GetString("Tag_VideoOrientationMirror")));

        if (labels.Count == 0)
        {
            labels.Add(analysis.NeedsRepair
                ? MakeAtomicTag(ResourceService.GetString("Tag_RotationLabel"))
                : MakeAtomicTag(ResourceService.GetString("Tag_Status_Normal")));
        }

        return string.Join(" ", labels);
    }

    // ── Queue Mutations ───────────────────────────────────────────

    public void RemoveTask(RepairTaskItem task)
    {
        if (task == null || IsScanning || IsProcessing) return;
        Tasks.Remove(task);
        FilteredTasks.Remove(task);
        RecalculateTaskCounts();

        if (Tasks.Count == 0 && !IsProcessing && !IsScanning)
            ClearState();
        else
            ApplyFilter();
    }

    public void RemoveTaskSlot(RepairTaskItem task, int slot)
    {
        if (task == null || IsScanning || IsProcessing) return;
        if (!task.IsPaired)
        {
            RemoveTask(task);
            return;
        }

        task.RemoveSlot(slot);
        RecalculateTaskCounts();
        if (Tasks.Count == 0 && !IsProcessing && !IsScanning)
            ClearState();
        else
            ApplyFilter();
    }

    private void RecalculateTaskCounts()
    {
        TotalPhotosCount = Tasks.Sum(t => t.Entries.Count);
        ThumbErrorCount = Tasks.SelectMany(t => t.Entries).Count(e => e.NeedsRepair);
        ThumbCorrectCount = Tasks.SelectMany(t => t.Entries).Count(e => !e.NeedsRepair && e.AnalysisResult?.IssueType == RepairIssueType.Perfect);
        UpdateLivePhotoCounts();
        NotifyStatsChanged();
    }

    public RepairOptionsPromptCounts ComputePromptCounts()
    {
        int jpegRot = 0, thumb = 0, heic = 0, video = 0;
        foreach (var entry in Tasks.SelectMany(t => t.Entries))
        {
            if (entry.AnalysisResult is not { } ar) continue;
            bool isHeic = Path.GetExtension(entry.FilePath).ToLowerInvariant() is ".heic" or ".heif";
            uint mask = RepairQueuePolicy.ActionMask(ar, entry.IsImageRepairDisabled, isHeic);
            if ((mask & 1) != 0) jpegRot++;
            if ((mask & 2) != 0) thumb++;
            if ((mask & 4) != 0) heic++;
            if ((mask & 8) != 0) video++;
        }
        return new RepairOptionsPromptCounts(jpegRot, heic, thumb, video);
    }

    // ── Repair Execution ──────────────────────────────────────────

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
            SetStatus("RepairPage_Status_Stopping");
            CancelProcessing();
            OnPropertyChanged(nameof(ActionBtnText));
            return;
        }

        if (_repairStoppedByUser || _repairDone)
        {
            if (_repairStoppedByUser)
                await ShowRepairCancelledDialogAsync();
            else
                await ShowRepairAlreadyDoneDialogAsync();
            return;
        }

        if (Tasks.Count == 0)
        {
            await ShowEmptyQueueDialogAsync("Repair");
            return;
        }

        if (ConfirmRepairOptionsAsync != null)
        {
            bool confirmed = await ConfirmRepairOptionsAsync(ComputePromptCounts());
            if (!confirmed || BatchWorkCoordinator.Instance.IsClosing) return;
        }

        if (BatchWorkCoordinator.Instance.IsAnyOtherWorkbenchProcessing(this))
        {
            await ShowOtherPageProcessingDialogAsync();
            return;
        }

        await RunRepairTasksAsync(showCompletionDialog: true);
    }

    /// <summary>
    /// Executes the non-destructive Core repair pipeline (also callable by Phase 4 headless verifier).
    /// </summary>
    public async Task RunRepairTasksAsync(bool showCompletionDialog = true)
    {
        CancellationToken token = GetProcessingToken();
        InitializeRunState();

        bool allDevices = !AppSettingsService.GetValue("IsAppleOnlyScanEnabled", true);
        bool longVideos = AppSettingsService.GetValue("IsNonLivePhotoVideoRepairEnabled", false);
        bool copyPerfect = IsOutputToDirectory && AppSettingsService.GetValue("IsCopyPerfectToOutput", false);
        bool preserveSubfolders = AppSettingsService.GetValue("IsRecursiveScanEnabled", false)
                                  && AppSettingsService.GetValue("IsOutputPreserveSubfolderStructure", true);
        string destination = GetEffectiveOutputDirectory();
        string normalizedInputRoot = (InputDirectory ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var options = new RepairOptions
        {
            FixImageRotation = RepairOptions.FixImageRotation,
            StripImageThumbnail = RepairOptions.StripImageThumbnail,
            FixHeicOrientation = RepairOptions.FixHeicOrientation,
            FixVideoRotation = RepairOptions.FixVideoRotation
        };

        string repairSelection = (!options.FixImageRotation || !options.FixHeicOrientation ||
                                  !options.FixVideoRotation || options.StripImageThumbnail)
            ? "Explicit"
            : "Default";
        IDisposable? insights = LocalInsights.Begin("Repair", selection: repairSelection);
        void CompleteInsights()
        {
            insights?.Dispose();
            insights = null;
        }
        using var batchContext = new RepairBatchContext();
        _totalRepairEntries = Tasks.Sum(t => t.Entries.Count);
        int processedTasks = 0;
        bool currentTaskStarted = false;

        try
        {
            if (IsOutputToDirectory && !string.IsNullOrWhiteSpace(destination))
                Directory.CreateDirectory(destination);

            foreach (var task in Tasks)
            {
                token.ThrowIfCancellationRequested();
                await Task.Run(() => PauseEvent.Wait(token), token);
                currentTaskStarted = true;

                foreach (var entry in task.Entries)
                {
                    if (entry.AnalysisResult is not { } prior || entry.ExecutionStatus == "success") continue;
                    entry.AnalysisResult = await LivePhotoRepairService.SupplementAnalysisAsync(
                        entry.FilePath, prior, RepairQueuePolicy.OptionsFor(options, entry.IsImageRepairDisabled), !allDevices, token);
                    entry.NeedsRepair = entry.AnalysisResult.NeedsRepair;
                    entry.IssueDescription = FormatDiagnosisLabels(entry.AnalysisResult);
                }

                if (!task.Entries.Any(e => RepairQueuePolicy.ShouldExecute(e.AnalysisResult?.IssueType, e.IsImageRepairDisabled, copyPerfect)))
                {
                    foreach (var entry in task.Entries)
                    {
                        entry.ExecutionStatus = RepairQueuePolicy.DiagnosticOutcome(entry.AnalysisResult?.IssueType, entry.IsImageRepairDisabled);
                        string? issueCode = entry.AnalysisResult?.IssueType.ToString();
                        var diagnosisResult = new LivePhotoRepairService.RepairResult(
                            entry.ExecutionStatus,
                            entry.AnalysisResult?.IssueDescription ?? string.Empty)
                        {
                            Actions = LivePhotoRepairService.ActionResults(
                                options, 0, 0, false,
                                entry.ExecutionStatus == "healthy" ? "not_needed" : "not_checked"),
                            InsightsFault = entry.ExecutionStatus == "failed"
                                ? new LocalInsights.Fault(
                                    Stage: "Repair",
                                    Code: "DiagnosisFailed",
                                    Evidence: issueCode ?? "DiagnosisFailed",
                                    Confidence: "confirmed",
                                    SubStage: "Analysis",
                                    Category: "Inspection",
                                    NativeCode: issueCode,
                                    Fingerprint: LocalInsights.ComputeFingerprint("Repair", "Repair", null, "DiagnosisFailed", issueCode, null))
                                : null
                        };
                        diagnosisResult = LivePhotoRepairService.EnsureRecorded(entry.FilePath, options, diagnosisResult);
                        entry.Details = LivePhotoRepairService.DescribeResult(diagnosisResult);
                        entry.Status = entry.ExecutionStatus == "failed" ? ProcessStatus.Failed
                            : entry.ExecutionStatus == "healthy" ? ProcessStatus.Success : ProcessStatus.Pending;
                        Interlocked.Increment(ref _completedEntriesCount);
                    }
                    currentTaskStarted = false;
                    processedTasks++;
                    NotifyStatsChanged();
                    continue;
                }

                foreach (var entry in task.Entries)
                    UpdateEntryStarted(entry, task);

                Interlocked.Increment(ref _activeWorkerCount);
                try
                {
                    var input = task.Entries.FirstOrDefault(e => e.IsImage) ?? task.Entries[0];
                    var effectiveOptions = RepairQueuePolicy.OptionsFor(options, input.IsImageRepairDisabled);
                    string taskDestination;
                    if (!IsOutputToDirectory)
                    {
                        taskDestination = Path.GetDirectoryName(input.FilePath) ?? destination;
                    }
                    else if (preserveSubfolders && !string.IsNullOrWhiteSpace(normalizedInputRoot))
                    {
                        string? relSub = PathHelper.GetRelativeSubDirectory(normalizedInputRoot, input.FilePath);
                        taskDestination = !string.IsNullOrEmpty(relSub) ? Path.Combine(destination, relSub) : destination;
                    }
                    else
                    {
                        taskDestination = destination;
                    }

                    LivePhotoRepairService.RepairResult result = !RepairQueuePolicy.HasSelectedAction(effectiveOptions)
                        ? new("skipped", ResourceService.GetString("RepairPage_Task_Skipped"))
                        : input.IsImage
                            ? await LivePhotoRepairService.RepairImageFileAsync(
                                input.FilePath, taskDestination, allDevices, false, effectiveOptions, token, copyPerfect, batchContext)
                            : await LivePhotoRepairService.RepairVideoFileAsync(
                                input.FilePath, taskDestination, allDevices, longVideos, false, false, effectiveOptions, token, copyPerfect, batchContext);

                    result = LivePhotoRepairService.EnsureRecorded(input.FilePath, effectiveOptions, result);
                    task.ApplyRepairResult(result);
                    OpenRepairOutputFolderCommand.NotifyCanExecuteChanged();

                    foreach (var _ in task.Entries)
                        Interlocked.Increment(ref _completedEntriesCount);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    foreach (var entry in task.Entries)
                        UpdateEntryCancelled(entry, ResourceService.GetString("Task_Cancelled"));
                    throw;
                }
                catch (Exception ex)
                {
                    LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Repair"));
                    LogService.Repair($"Repair failed: {ex.Message}", LogLevel.Error, ex);
                    foreach (var entry in task.Entries)
                    {
                        UpdateEntryCompleted(entry, false, ex.Message);
                        Interlocked.Increment(ref _completedEntriesCount);
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref _activeWorkerCount);
                    NotifyStatsChanged();
                }

                currentTaskStarted = false;
                processedTasks++;
            }

            Progress = 100;
            ProgressText = $"{_completedEntriesCount}/{_totalRepairEntries}";
            ProcessingCompletedForScroll?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _cancelledByUser = true;
            if (currentTaskStarted)
            {
                LocalInsights.RecordItem(new("Repair", null, null, 0, 0, 1));
                processedTasks++;
            }
            int remainingUnstarted = Math.Max(0, Tasks.Count - processedTasks);
            for (int u = 0; u < remainingUnstarted; u++)
                LocalInsights.RecordItem(new("Repair", null, null, 0, 0, 0, Unstarted: 1));
        }
        finally
        {
            _stopwatch.Stop();
            bool wasCancelled = _cancelledByUser;
            FinalizeRunState();
            CompleteInsights();

            if (Tasks.SelectMany(t => t.Entries).Any(e => e.Status is ProcessStatus.Failed or ProcessStatus.Warning))
                ProgressBarState = ProgressBarState.Idle;

            if (showCompletionDialog && Tasks.Count > 0 && !_isCleaningUp)
            {
                if (wasCancelled)
                    await ShowRepairCancelledDialogAsync();
                else
                    await ShowRepairAlreadyDoneDialogAsync();
            }
        }
    }

    private void UpdateEntryStarted(RepairFileEntryItem entry, RepairTaskItem parentTask)
    {
        entry.ExecutionStatus = null;
        entry.Status = ProcessStatus.Processing;
        entry.Details = ResourceService.GetString("Task_Processing");
        TaskStartedForScroll?.Invoke(this, parentTask);
    }

    private void UpdateEntryCompleted(RepairFileEntryItem entry, bool isSuccess, string detailMessage)
    {
        entry.ExecutionStatus = isSuccess ? "success" : "failed";
        entry.Status = isSuccess ? ProcessStatus.Success : ProcessStatus.Failed;
        entry.Details = detailMessage;
    }

    private void UpdateEntryCancelled(RepairFileEntryItem entry, string detailMessage)
    {
        entry.IsCancelled = true;
        entry.Details = detailMessage;
        NotifyStatsChanged();
    }

    private string RepairSummaryText()
    {
        var entries = Tasks.SelectMany(t => t.Entries).ToArray();
        return ResourceService.Format(
            "Repair_ResultSummary",
            entries.Length,
            entries.Count(e => e.ExecutionStatus == "success"),
            entries.Count(e => e.ExecutionStatus == "healthy"),
            0,
            0,
            entries.Count(e => e.PublishedOutputs.Any(x => x.Kind == "copy")),
            0,
            entries.Count(e => e.ExecutionStatus == "skipped"),
            entries.Count(e => e.Status == ProcessStatus.Failed),
            entries.Count(e => e.ExecutionStatus == null && e.Status != ProcessStatus.Failed));
    }

    private async Task ShowRepairAlreadyDoneDialogAsync()
    {
        string message =
            RepairSummaryText() +
            Environment.NewLine + Environment.NewLine +
            ResourceService.GetString("Msg_RepairCompletedDescription");

        bool openOutput = await DialogService.ShowConfirmAsync(
            ResourceService.GetString("Msg_RepairCompletedTitle"),
            message,
            primaryText: ResourceService.GetString("Msg_OpenOutputFolder"),
            closeText: ResourceService.GetString("Msg_GotIt"));

        if (openOutput)
            OpenRepairOutputFolder();
    }

    private async Task ShowRepairCancelledDialogAsync()
    {
        string message =
            RepairSummaryText() +
            Environment.NewLine + Environment.NewLine +
            ResourceService.GetString("Msg_RepairCompletedDescription");

        bool openOutput = await DialogService.ShowConfirmAsync(
            ResourceService.GetString("Msg_TaskCancelledTitle"),
            message,
            primaryText: ResourceService.GetString("Msg_OpenOutputFolder"),
            closeText: ResourceService.GetString("Msg_GotIt"));

        if (openOutput)
            OpenRepairOutputFolder();
    }

    // ── Base Overrides ────────────────────────────────────────────

    protected override void OnScanStateChanged(bool isScanning)
    {
        OnPropertyChanged(nameof(ScanButtonText));
        OnPropertyChanged(nameof(FooterStatusText));
        OnPropertyChanged(nameof(FooterProgressValue));
        UpdateFilterEnabled();
    }

    protected override void OnBeginScanSession()
    {
        _repairLocalScanTotal = 0;
        _repairLocalScanProcessed = 0;
        OnPropertyChanged(nameof(ElapsedTimeText));
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnApplyScanProgress(WorkProgressSnapshot snapshot)
    {
        _repairLocalScanTotal = snapshot.Total;
        _repairLocalScanProcessed = snapshot.Completed;
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnCompleteScanSnapshot()
    {
        _repairLocalScanProcessed = _repairLocalScanTotal;
        OnPropertyChanged(nameof(FooterProgressValue));
        OnPropertyChanged(nameof(FooterStatusText));
    }

    protected override void OnInitializeRunState()
    {
        _repairStoppedByUser = false;
        _repairDone = false;
        HasProblematicItems = false;
        _completedEntriesCount = 0;
        _lastRepairUiCompleted = -1;
        _lastRepairElapsedSec = -1;
        _stopwatch = Stopwatch.StartNew();

        foreach (var task in Tasks)
            task.ResetOperationResult();
        foreach (var entry in Tasks.SelectMany(t => t.Entries))
        {
            entry.ExecutionStatus = null;
            entry.ExecutionOutcomeKey = null;
            entry.PublishedOutputs = [];
            entry.IsCancelled = false;
        }

        OpenRepairOutputFolderCommand.NotifyCanExecuteChanged();
        Progress = 0;
        ProgressText = $"0/{Tasks.Sum(t => t.Entries.Count)}";
        SetDirectStatus(ProcessingStatusText);
        NotifyStatsChanged();
        _uiUpdateTimer.Start();
    }

    protected override void OnFinalizeRunState()
    {
        if (_isCleaningUp) return;
        _uiUpdateTimer.Stop();

        if (_cancelledByUser)
        {
            _repairStoppedByUser = true;
            string cancelledText = ResourceService.GetString("Task_Cancelled");
            foreach (var entry in Tasks.SelectMany(t => t.Entries))
            {
                if (entry.ExecutionStatus == null && entry.Status == ProcessStatus.Pending)
                {
                    entry.IsCancelled = true;
                    entry.Status = ProcessStatus.Cancelled;
                    entry.Details = cancelledText;
                }
            }
        }
        else
        {
            _repairDone = true;
            var entries = Tasks.SelectMany(t => t.Entries).ToArray();
            int succeeded = entries.Count(e => e.ExecutionStatus == "success");
            int failed = entries.Count(e => e.Status == ProcessStatus.Failed);
            double elapsed = _stopwatch.Elapsed.TotalSeconds;

            HasProblematicItems = entries.Any(e => e.Status is ProcessStatus.Failed or ProcessStatus.Warning);
            SetDirectStatus(RepairSummaryText());
            LogService.Repair($"Repair completed: {succeeded} repaired, {failed} failed in {elapsed:F1}s");
            NotificationService.ShowBatchCompleted(
                ResourceService.GetString("Notif_Feature_Repair"),
                succeeded,
                failed,
                elapsed,
                GetEffectiveOutputDirectory());
        }

        NotifyStatsChanged();
    }

    protected override void OnClearState()
    {
        ResetScanResults();
        ThumbnailCacheService.Instance.AdvanceGeneration();
        FilterMode = 0;
        RepairStatusFilter = 0;
        HasProblematicItems = false;
        IsDirectoryPanelOpen = true;
        SetStatus("Status_Cleared");
    }

    protected override void ResetScanResults()
    {
        Tasks.ReplaceRangeIfChanged([]);
        ClearFilteredTasks();
        UpdateIsQueueEmpty(0);
        TotalPhotosCount = 0;
        ThumbCorrectCount = 0;
        ThumbErrorCount = 0;
        TotalPairsCount = 0;
        StandaloneImagesCount = 0;
        StandaloneVideosCount = 0;
        _completedEntriesCount = 0;
        _totalRepairEntries = 0;
        _repairLocalScanTotal = 0;
        _repairLocalScanProcessed = 0;
        _repairStoppedByUser = false;
        _repairDone = false;
        Progress = 0;
        ProgressText = "0/0";
        _stopwatch.Reset();
        UpdateFilterEnabled();
        NotifyStatsChanged();
    }

    protected override void OnScanningEnded()
    {
        base.OnScanningEnded();
        _scanCancellationTokenSource?.Dispose();
        _scanCancellationTokenSource = null;
    }

    private int _lastRepairUiCompleted = -1;
    private long _lastRepairElapsedSec = -1;

    private void UiUpdateTimer_Tick(object? sender, EventArgs e)
    {
        if (_totalRepairEntries == 0) return;
        int currentCompleted = _completedEntriesCount;
        if (currentCompleted != _lastRepairUiCompleted)
        {
            _lastRepairUiCompleted = currentCompleted;
            Progress = (currentCompleted * 100.0) / _totalRepairEntries;
            ProgressText = $"{currentCompleted}/{_totalRepairEntries}";
            OnPropertyChanged(nameof(FooterProgressValue));
            OnPropertyChanged(nameof(FooterStatusText));
        }
        CheckAndApplyPendingState();

        if (IsPaused && _stopwatch.IsRunning)
            _stopwatch.Stop();
        else if (!IsPaused && !_stopwatch.IsRunning && !_repairStoppedByUser && !_repairDone)
            _stopwatch.Start();

        long elapsedSec = (long)_stopwatch.Elapsed.TotalSeconds;
        if (elapsedSec != _lastRepairElapsedSec)
        {
            _lastRepairElapsedSec = elapsedSec;
            OnPropertyChanged(nameof(ElapsedTimeText));
        }
    }

    // ── Folder Commands ───────────────────────────────────────────

    [RelayCommand]
    private async Task PickInputDirectoryAsync()
    {
        string? folder = await FilePickerService.PickFolderAsync(ResourceService.GetString("RepairPage_InputLabel.Text"));
        if (!string.IsNullOrWhiteSpace(folder))
            InputDirectory = folder;
    }

    [RelayCommand]
    private async Task PickOutputDirectoryAsync()
    {
        string? folder = await FilePickerService.PickFolderAsync(ResourceService.GetString("RepairPage_OutputLabel.Text"));
        if (!string.IsNullOrWhiteSpace(folder))
            OutputDirectory = folder;
    }

    private async Task OpenRepairInputFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(InputDirectory)) return;
        if (!Directory.Exists(InputDirectory))
        {
            await ShowInvalidInputDirectoryDialogAsync();
            return;
        }
        FilePickerService.OpenFolderInExplorer(InputDirectory);
    }

    public string GetEffectiveOutputDirectory()
    {
        if (IsOutputToDirectory)
        {
            if (!string.IsNullOrWhiteSpace(OutputDirectory))
                return OutputDirectory;

            if (!string.IsNullOrWhiteSpace(InputDirectory))
            {
                string sub = ResourceService.GetString("OutputDir_RepairedPhotos");
                if (string.IsNullOrWhiteSpace(sub)) sub = "已修复照片";
                return Path.Combine(InputDirectory, sub);
            }
        }
        return InputDirectory ?? string.Empty;
    }

    private bool CanOpenRepairOutputFolder() =>
        !string.IsNullOrWhiteSpace(GetEffectiveOutputDirectory()) ||
        !string.IsNullOrWhiteSpace(OutputDirectory) ||
        !string.IsNullOrWhiteSpace(InputDirectory);

    private void OpenRepairOutputFolder()
    {
        string folder = GetEffectiveOutputDirectory();
        if (!string.IsNullOrWhiteSpace(folder))
            FilePickerService.OpenFolderInExplorer(folder);
    }
}

public sealed record RepairOptionsPromptCounts(int JpegRotationCount, int HeicOrientationCount, int ThumbnailCount, int VideoRotationCount);
