using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;
using LivePhotoBox.Helpers;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Models;

/// <summary>
/// Zero-WinUI MergeTask model implementing Core IMergeTaskInfo.
/// Thumbnail rendering is delegated to Phase 2 LiveMediaPreview (BitmapLease).
/// </summary>
public sealed partial class MergeTaskItem : ObservableObject, IMergeTaskInfo
{
    public MergeScanOptions? SelectionScope { get; set; }
    public SelectionIntent SelectionIntent { get; set; } = SelectionIntent.UserComposition;

    [ObservableProperty] private int _index;
    [ObservableProperty] private string _imageFileName = string.Empty;
    [ObservableProperty] private string _videoFileName = string.Empty;
    [ObservableProperty] private string _imageSize = string.Empty;
    [ObservableProperty] private string _videoSize = string.Empty;
    [ObservableProperty] private string _imagePath = string.Empty;
    [ObservableProperty] private string _videoPath = string.Empty;
    [ObservableProperty] private string _outputPath = string.Empty;
    [ObservableProperty] private ProcessStatus _status = ProcessStatus.Pending;
    [ObservableProperty] private string _details = string.Empty;
    [ObservableProperty] private string _outcomeSummary = string.Empty;
    [ObservableProperty] private bool _isCancelled;

    internal ProductOperationOutcome? LastOutcome { get; set; }

    public long ImageSizeBytes { get; set; }
    public long VideoSizeBytes { get; set; }
    public long TotalSizeBytes { get; set; }
    public DateTime DateTaken { get; set; }
    public string BaseName { get; set; } = string.Empty;

    public LivePhotoProtocolType Protocol { get; set; } = LivePhotoProtocolType.Unknown;
    public LivePhotoDetectionMethod DetectionMethod { get; set; }
    public PairingKind PairingKind { get; set; }
    public string? PairingIdentifier { get; set; }
    public long MotionVideoByteOffset { get; set; }
    public long MotionVideoByteLength { get; set; }
    public VideoContainer MotionVideoContainer { get; set; } = VideoContainer.Unknown;

    public bool IsSuccess => Status == ProcessStatus.Success;
    public bool HasOutput => Status == ProcessStatus.Success;
    public bool HasErrorDetails => Status == ProcessStatus.Failed && !string.IsNullOrWhiteSpace(Details);

    public string DisplayImageName => FileNameFormatter.Truncate(ImageFileName);
    public string DisplayVideoName => FileNameFormatter.Truncate(VideoFileName);

    public string DisplayStatusText => Status == ProcessStatus.Failed
        ? ResourceService.GetString("MergePage_Task_Failed")
        : !string.IsNullOrWhiteSpace(Details)
            ? Details
            : Status switch
            {
                ProcessStatus.Pending => ResourceService.GetString("Task_Pending"),
                ProcessStatus.Processing => ResourceService.GetString("MergePage_Task_Processing"),
                ProcessStatus.Success => ResourceService.GetString("Task_Success"),
                ProcessStatus.Cancelled => ResourceService.GetString("Task_Cancelled"),
                _ => Status.ToString()
            };

    public IBrush StatusBrush => BatchVisualSemantics.StatusBrush(Status);

    partial void OnStatusChanged(ProcessStatus value)
    {
        OnPropertyChanged(nameof(IsSuccess));
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(HasErrorDetails));
        OnPropertyChanged(nameof(DisplayStatusText));
        OnPropertyChanged(nameof(StatusBrush));
    }

    partial void OnDetailsChanged(string value)
    {
        OnPropertyChanged(nameof(HasErrorDetails));
        OnPropertyChanged(nameof(DisplayStatusText));
    }

    partial void OnImageFileNameChanged(string value) => OnPropertyChanged(nameof(DisplayImageName));
    partial void OnVideoFileNameChanged(string value) => OnPropertyChanged(nameof(DisplayVideoName));
}

/// <summary>
/// Zero-WinUI single file entry inside a RepairTaskItem (either photo or video).
/// </summary>
public sealed partial class RepairFileEntryItem : ObservableObject
{
    [ObservableProperty] private string _fileName = string.Empty;
    [ObservableProperty] private string _filePath = string.Empty;
    [ObservableProperty] private ProcessStatus _status = ProcessStatus.Pending;
    [ObservableProperty] private string _issueDescription = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayStatus))]
    private bool _needsRepair;
    [ObservableProperty] private string _details = string.Empty;
    [ObservableProperty] private bool _isCancelled;
    [ObservableProperty] private bool _isImage = true;

    public RepairAnalysisResult? AnalysisResult { get; set; }

    private string? _executionStatus;
    internal string? ExecutionStatus
    {
        get => _executionStatus;
        set
        {
            if (!SetProperty(ref _executionStatus, value)) return;
            OnPropertyChanged(nameof(DisplayStatus));
            OnPropertyChanged(nameof(HasErrorDetails));
        }
    }

    internal RepairPublishedOutput[] PublishedOutputs { get; set; } = [];
    internal string? ExecutionOutcomeKey { get; set; }
    internal bool IsImageRepairDisabled { get; set; }

    public string DisplayFileName => FileNameFormatter.Truncate(FileName);
    public bool IsDiagnosisError => AnalysisResult?.IssueType == RepairIssueType.Error;

    public ProcessStatus DisplayStatus
    {
        get
        {
            if (IsCancelled) return ProcessStatus.Cancelled;
            if (Status is ProcessStatus.Processing or ProcessStatus.Cancelled or ProcessStatus.Failed or ProcessStatus.Warning) return Status;
            if (IsDiagnosisError) return ProcessStatus.Failed;
            if (IsImageRepairDisabled) return ProcessStatus.Pending;
            if (AnalysisResult?.IssueType == RepairIssueType.Limited) return ProcessStatus.Warning;

            if (AnalysisResult?.IssueType == RepairIssueType.Perfect ||
                ExecutionStatus is "healthy" or "not_needed" or "copied" or "skipped" ||
                !NeedsRepair)
            {
                if (ExecutionStatus is "failed") return ProcessStatus.Failed;
                return ProcessStatus.Success;
            }

            return Status;
        }
    }

    public bool HasErrorDetails => DisplayStatus is ProcessStatus.Failed or ProcessStatus.Warning && !string.IsNullOrWhiteSpace(Details);

    partial void OnDetailsChanged(string value)
    {
        OnPropertyChanged(nameof(DisplayStatus));
        OnPropertyChanged(nameof(HasErrorDetails));
    }

    partial void OnStatusChanged(ProcessStatus value)
    {
        OnPropertyChanged(nameof(DisplayStatus));
        OnPropertyChanged(nameof(HasErrorDetails));
    }

    partial void OnIsCancelledChanged(bool value)
    {
        OnPropertyChanged(nameof(DisplayStatus));
        OnPropertyChanged(nameof(HasErrorDetails));
    }

    partial void OnFileNameChanged(string value) => OnPropertyChanged(nameof(DisplayFileName));
}

/// <summary>
/// Zero-WinUI RepairTask row representing either a paired Live Photo (photo + video) or a standalone image/video.
/// </summary>
public sealed partial class RepairTaskItem : ObservableObject
{
    private static readonly IBrush PhotoIconBrush = new SolidColorBrush(Color.Parse("#F97316"));
    private static readonly IBrush VideoIconBrush = new SolidColorBrush(Color.Parse("#A855F7"));

    private RepairFileEntryItem? _file1Entry;
    private RepairFileEntryItem? _file2Entry;
    private ProcessStatus? _operationStatus;

    public RepairFileEntryItem? File1Entry
    {
        get => _file1Entry;
        private set
        {
            if (_file1Entry != null) _file1Entry.PropertyChanged -= OnFile1PropertyChanged;
            _file1Entry = value;
            if (_file1Entry != null) _file1Entry.PropertyChanged += OnFile1PropertyChanged;
            SyncAllBindings();
        }
    }

    public RepairFileEntryItem? File2Entry
    {
        get => _file2Entry;
        private set
        {
            if (_file2Entry != null) _file2Entry.PropertyChanged -= OnFile2PropertyChanged;
            _file2Entry = value;
            if (_file2Entry != null) _file2Entry.PropertyChanged += OnFile2PropertyChanged;
            SyncAllBindings();
        }
    }

    public List<RepairFileEntryItem> Entries { get; }

    public bool IsConfirmedLivePhoto => IsPaired || Entries.Any(e => e.AnalysisResult?.IsSamsungMotionPhoto == true);

    [ObservableProperty] private int _index;
    [ObservableProperty] private int _file1Index;
    [ObservableProperty] private int _file2Index;
    [ObservableProperty] private string _baseName = string.Empty;
    [ObservableProperty] private bool _isPaired;

    [ObservableProperty] private string _file1Name = string.Empty;
    [ObservableProperty] private string _file1Path = string.Empty;
    [ObservableProperty] private bool _file1IsImage = true;
    [ObservableProperty] private string _file1IssueDescription = string.Empty;
    [ObservableProperty] private string _file1Details = string.Empty;
    [ObservableProperty] private ProcessStatus _file1Status = ProcessStatus.Pending;
    [ObservableProperty] private ProcessStatus _file1DisplayStatus = ProcessStatus.Success;

    [ObservableProperty] private string _file2Name = string.Empty;
    [ObservableProperty] private string _file2Path = string.Empty;
    [ObservableProperty] private bool _file2IsImage;
    [ObservableProperty] private string _file2IssueDescription = string.Empty;
    [ObservableProperty] private string _file2Details = string.Empty;
    [ObservableProperty] private ProcessStatus _file2Status = ProcessStatus.Pending;
    [ObservableProperty] private ProcessStatus _file2DisplayStatus = ProcessStatus.Success;

    public RepairTaskItem(int index1, int index2, string baseName, bool isPaired, RepairFileEntryItem file1, RepairFileEntryItem? file2 = null)
    {
        _index = index1;
        _file1Index = index1;
        _file2Index = index2;
        _baseName = baseName;
        _isPaired = isPaired;
        Entries = file2 != null ? [file1, file2] : [file1];
        File1Entry = file1;
        File2Entry = file2;
    }

    public Symbol File1Symbol => File1IsImage ? Symbol.Image : Symbol.VideoClip;
    public IBrush File1IconBrush => File1IsImage ? PhotoIconBrush : VideoIconBrush;
    public Symbol File2Symbol => File2IsImage ? Symbol.Image : Symbol.VideoClip;
    public IBrush File2IconBrush => File2IsImage ? PhotoIconBrush : VideoIconBrush;

    public IBrush File1StatusBrush => BatchVisualSemantics.StatusBrush(File1DisplayStatus);
    public IBrush File2StatusBrush => BatchVisualSemantics.StatusBrush(File2DisplayStatus);

    public string File1DisplayStatusText => GetDisplayStatusText(File1Entry, File1Status);
    public string File2DisplayStatusText => GetDisplayStatusText(File2Entry, File2Status);

    public string PreviewMediaPath =>
        File1Entry?.IsImage == true ? File1Entry.FilePath
        : File2Entry?.IsImage == true ? File2Entry.FilePath
        : File1Entry?.FilePath ?? string.Empty;

    public string? PreviewVideoPath =>
        IsPaired
            ? (File1Entry?.IsImage == false ? File1Entry.FilePath : File2Entry?.IsImage == false ? File2Entry.FilePath : null)
            : null;

    public ProcessStatus Status => _operationStatus ?? (File2Entry != null
        ? AggregateStatus(EntryStatus(File1Entry), EntryStatus(File2Entry))
        : EntryStatus(File1Entry));

    public void RemoveSlot(int slot)
    {
        if (!IsPaired) return;

        if (slot == 2)
        {
            if (_file2Entry != null)
            {
                _file2Entry.PropertyChanged -= OnFile2PropertyChanged;
                Entries.Remove(_file2Entry);
                _file2Entry = null;
            }
            File2Index = 0;
            IsPaired = false;
            _operationStatus = null;
            SyncAllBindings();
        }
        else if (slot == 1)
        {
            if (_file1Entry != null)
            {
                _file1Entry.PropertyChanged -= OnFile1PropertyChanged;
                Entries.Remove(_file1Entry);
            }

            RepairFileEntryItem? oldFile2 = _file2Entry;
            if (oldFile2 != null)
            {
                oldFile2.PropertyChanged -= OnFile2PropertyChanged;
                _file2Entry = null;
            }

            _file1Entry = oldFile2;
            if (_file1Entry != null)
                _file1Entry.PropertyChanged += OnFile1PropertyChanged;

            File2Index = 0;
            IsPaired = false;
            _operationStatus = null;
            SyncAllBindings();
        }
    }

    internal void ResetOperationResult()
    {
        _operationStatus = null;
        foreach (var entry in Entries)
        {
            entry.PublishedOutputs = [];
            entry.ExecutionOutcomeKey = null;
        }
        OnPropertyChanged(nameof(Status));
    }

    internal void ApplyRepairResult(LivePhotoRepairService.RepairResult result)
    {
        foreach (var entry in Entries)
        {
            string outcome = RepairQueuePolicy.OutcomeForFile(result, entry.IsImage, entry.IsImageRepairDisabled);
            entry.ExecutionStatus = outcome;
            entry.Status = new LivePhotoRepairService.RepairResult(outcome, string.Empty).ProcessStatus;
            entry.PublishedOutputs = result.PublishedOutputs
                .Where(x => x.Role == (entry.IsImage ? "image" : "video"))
                .ToArray();
            entry.ExecutionOutcomeKey = outcome;
            entry.Details = LivePhotoRepairService.DescribeResult(result) + Environment.NewLine +
                            ResourceService.Format("Repair_PairOutcome", ResourceService.GetString("Repair_Outcome_" + result.OutcomeKey));
        }

        _operationStatus = result.ProcessStatus;
        OnPropertyChanged(nameof(Status));
    }

    private static ProcessStatus EntryStatus(RepairFileEntryItem? entry) =>
        entry?.IsCancelled == true ? ProcessStatus.Cancelled : entry?.Status ?? ProcessStatus.Pending;

    private static ProcessStatus AggregateStatus(ProcessStatus a, ProcessStatus b)
    {
        if (a == ProcessStatus.Processing || b == ProcessStatus.Processing) return ProcessStatus.Processing;
        if (a == ProcessStatus.Failed || b == ProcessStatus.Failed) return ProcessStatus.Failed;
        if (a == ProcessStatus.Warning || b == ProcessStatus.Warning) return ProcessStatus.Warning;
        if (a == ProcessStatus.Cancelled || b == ProcessStatus.Cancelled) return ProcessStatus.Cancelled;
        if (a == ProcessStatus.Pending || b == ProcessStatus.Pending) return ProcessStatus.Pending;
        return ProcessStatus.Success;
    }

    private static string GetDisplayStatusText(RepairFileEntryItem? entry, ProcessStatus status)
    {
        if (entry?.IsCancelled == true)
            return ResourceService.GetString("Repair_Status_Cancelled");
        if (status == ProcessStatus.Processing)
            return ResourceService.GetString("Repair_Status_Processing");

        if (entry?.ExecutionStatus is { } outcome)
        {
            if (status == ProcessStatus.Failed || outcome == "failed")
                return ResourceService.GetString("Repair_Status_Failed");
            if (outcome is "healthy" or "not_needed" or "copied" or "skipped" ||
                (!entry.NeedsRepair && entry.AnalysisResult?.IssueType == RepairIssueType.Perfect) ||
                entry.NeedsRepair == false)
                return ResourceService.GetString("Repair_Status_NoRepairNeeded");
            return ResourceService.GetString("Repair_Status_Completed");
        }

        if (entry?.IsDiagnosisError == true || status == ProcessStatus.Failed)
            return ResourceService.GetString("Repair_Status_Failed");

        if (status == ProcessStatus.Success)
        {
            return entry?.NeedsRepair == true
                ? ResourceService.GetString("Repair_Status_Completed")
                : ResourceService.GetString("Repair_Status_NoRepairNeeded");
        }

        if (entry?.NeedsRepair == false || entry?.AnalysisResult?.IssueType == RepairIssueType.Perfect)
            return ResourceService.GetString("Repair_Status_NoRepairNeeded");

        return ResourceService.GetString("Repair_Status_Waiting");
    }

    private void OnFile1PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RepairFileEntryItem.DisplayFileName):
            case nameof(RepairFileEntryItem.FileName):
                File1Name = File1Entry?.FileName ?? string.Empty;
                break;
            case nameof(RepairFileEntryItem.FilePath):
                File1Path = File1Entry?.FilePath ?? string.Empty;
                OnPropertyChanged(nameof(PreviewMediaPath));
                OnPropertyChanged(nameof(PreviewVideoPath));
                break;
            case nameof(RepairFileEntryItem.IsImage):
                File1IsImage = File1Entry?.IsImage ?? true;
                OnPropertyChanged(nameof(File1Symbol));
                OnPropertyChanged(nameof(File1IconBrush));
                break;
            case nameof(RepairFileEntryItem.IssueDescription):
                File1IssueDescription = File1Entry?.IssueDescription ?? string.Empty;
                break;
            case nameof(RepairFileEntryItem.Details):
                File1Details = File1Entry?.Details ?? string.Empty;
                OnPropertyChanged(nameof(File1DisplayStatusText));
                break;
            case nameof(RepairFileEntryItem.Status):
                File1Status = File1Entry?.Status ?? ProcessStatus.Pending;
                OnPropertyChanged(nameof(File1DisplayStatusText));
                OnPropertyChanged(nameof(Status));
                break;
            case nameof(RepairFileEntryItem.ExecutionStatus):
            case nameof(RepairFileEntryItem.IsCancelled):
                OnPropertyChanged(nameof(File1DisplayStatusText));
                OnPropertyChanged(nameof(Status));
                break;
            case nameof(RepairFileEntryItem.DisplayStatus):
                File1DisplayStatus = File1Entry?.DisplayStatus ?? ProcessStatus.Success;
                OnPropertyChanged(nameof(File1StatusBrush));
                break;
        }
    }

    private void OnFile2PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RepairFileEntryItem.DisplayFileName):
            case nameof(RepairFileEntryItem.FileName):
                File2Name = File2Entry?.FileName ?? string.Empty;
                break;
            case nameof(RepairFileEntryItem.FilePath):
                File2Path = File2Entry?.FilePath ?? string.Empty;
                OnPropertyChanged(nameof(PreviewMediaPath));
                OnPropertyChanged(nameof(PreviewVideoPath));
                break;
            case nameof(RepairFileEntryItem.IsImage):
                File2IsImage = File2Entry?.IsImage ?? false;
                OnPropertyChanged(nameof(File2Symbol));
                OnPropertyChanged(nameof(File2IconBrush));
                break;
            case nameof(RepairFileEntryItem.IssueDescription):
                File2IssueDescription = File2Entry?.IssueDescription ?? string.Empty;
                break;
            case nameof(RepairFileEntryItem.Details):
                File2Details = File2Entry?.Details ?? string.Empty;
                OnPropertyChanged(nameof(File2DisplayStatusText));
                break;
            case nameof(RepairFileEntryItem.Status):
                File2Status = File2Entry?.Status ?? ProcessStatus.Pending;
                OnPropertyChanged(nameof(File2DisplayStatusText));
                OnPropertyChanged(nameof(Status));
                break;
            case nameof(RepairFileEntryItem.ExecutionStatus):
            case nameof(RepairFileEntryItem.IsCancelled):
                OnPropertyChanged(nameof(File2DisplayStatusText));
                OnPropertyChanged(nameof(Status));
                break;
            case nameof(RepairFileEntryItem.DisplayStatus):
                File2DisplayStatus = File2Entry?.DisplayStatus ?? ProcessStatus.Success;
                OnPropertyChanged(nameof(File2StatusBrush));
                break;
        }
    }

    private void SyncAllBindings()
    {
        if (File1Entry != null)
        {
            File1Name = File1Entry.FileName;
            File1Path = File1Entry.FilePath;
            File1IsImage = File1Entry.IsImage;
            File1IssueDescription = File1Entry.IssueDescription;
            File1Details = File1Entry.Details;
            File1Status = File1Entry.Status;
            File1DisplayStatus = File1Entry.DisplayStatus;
        }

        if (File2Entry != null)
        {
            File2Name = File2Entry.FileName;
            File2Path = File2Entry.FilePath;
            File2IsImage = File2Entry.IsImage;
            File2IssueDescription = File2Entry.IssueDescription;
            File2Details = File2Entry.Details;
            File2Status = File2Entry.Status;
            File2DisplayStatus = File2Entry.DisplayStatus;
        }
        else
        {
            File2Name = string.Empty;
            File2Path = string.Empty;
            File2IsImage = false;
            File2IssueDescription = string.Empty;
            File2Details = string.Empty;
            File2Status = ProcessStatus.Pending;
            File2DisplayStatus = ProcessStatus.Success;
        }

        OnPropertyChanged(nameof(File1Symbol));
        OnPropertyChanged(nameof(File1IconBrush));
        OnPropertyChanged(nameof(File2Symbol));
        OnPropertyChanged(nameof(File2IconBrush));
        OnPropertyChanged(nameof(File1StatusBrush));
        OnPropertyChanged(nameof(File2StatusBrush));
        OnPropertyChanged(nameof(File1DisplayStatusText));
        OnPropertyChanged(nameof(File2DisplayStatusText));
        OnPropertyChanged(nameof(PreviewMediaPath));
        OnPropertyChanged(nameof(PreviewVideoPath));
        OnPropertyChanged(nameof(IsConfirmedLivePhoto));
        OnPropertyChanged(nameof(Status));
    }
}
