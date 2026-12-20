using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public sealed record SegmentThumbnailItem(long PtsUs, WriteableBitmap Bitmap)
{
    public string TimeLabel => VideoSegmentTimecode.Format(PtsUs);
}

public sealed partial class SegmentViewModel : BatchWorkViewModelBase
{
    private const int TimelineThumbnailMaxDimension = 160;
    private const int TimelineThumbnailCount = 12;
    private const int TimelineThumbnailRefreshDelayMs = 100;
    private const int CoverPreviewMaxDimension = 720;
    private const int DefaultOutputProtocolIndex = 7; // ProductSelectionAdapter merge protocol ordinal (Apple Live Photo)
    private const int DefaultOutputFormatIndex = ProtocolFormatMatrix.FormatJpgMov;
    private const int GoogleMotionPhotoV2ProtocolIndex = 2;
    private const int AppleLivePhotoProtocolIndex = 7;

    private CancellationTokenSource? _thumbnailCts;
    private CancellationTokenSource? _coverPreviewCts;
    private int _thumbnailVersion;
    private string? _requestedThumbnailKey;
    private int _coverPreviewVersion;
    private readonly List<CommittedVideoSegmentLivePhoto> _runCompleted = [];
    private bool _applyingSegmentTimes;
    private bool _refreshingSliderState;
    private string _statusResourceKey = "SegmentPage_Status_Ready.Text";
    private object[] _statusResourceArgs = [];
    private string _loadedSourceVideoPath = string.Empty;
    private int _protocolIndex = DefaultOutputProtocolIndex;
    private int _outputFormatIndex = DefaultOutputFormatIndex;
    private BatchSelectOption? _selectedOutputFormat;

    [ObservableProperty]
    private string _sourceVideoPath = string.Empty;

    [ObservableProperty]
    private string _outputDirectory = string.Empty;

    [ObservableProperty]
    private long _sourceDurationUs;

    [ObservableProperty]
    private string _videoInfoText = string.Empty;

    [ObservableProperty]
    private bool _isVideoLoaded;

    [ObservableProperty]
    private bool _isProbingVideo;

    [ObservableProperty]
    private SegmentItemViewModel? _selectedSegment;

    [ObservableProperty]
    private Bitmap? _coverPreview;

    [ObservableProperty]
    private bool _hasCoverPreview;

    [ObservableProperty]
    private bool _hasTimelineThumbnails;

    [ObservableProperty]
    private bool _hasValidationErrors;

    [ObservableProperty]
    private string _validationSummary = string.Empty;

    public SegmentViewModel(
        IUiDispatcher? uiDispatcher = null,
        IDialogService? dialogService = null,
        INotificationService? notificationService = null,
        IFilePickerService? filePickerService = null)
        : base(uiDispatcher, dialogService, notificationService, filePickerService)
    {
        SetStatus("SegmentPage_Status_Ready.Text");
        RebuildProtocolOptions();
        RefreshAvailableOutputFormats(_protocolIndex);
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public ObservableCollection<SegmentItemViewModel> Segments { get; } = [];
    public ObservableCollection<SegmentThumbnailItem> TimelineThumbnails { get; } = [];
    public ObservableCollection<BatchSelectOption> ProtocolOptions { get; } = [];
    public ObservableCollection<BatchSelectOption> AvailableOutputFormats { get; } = [];

    public bool HasNoCoverPreview => !HasCoverPreview;
    public bool HasNoTimelineThumbnails => !HasTimelineThumbnails;
    public bool CanEditInputs => !IsProcessing && !IsProbingVideo && !BatchWorkCoordinator.Instance.IsClosing;

    public bool HasSelectedSegment => SelectedSegment is not null;

    public bool CanAdjustSelectedStart =>
        CanEditInputs && TryGetSelectedStartState(out _, out _, out _, out _, out _, out _);

    public bool CanAdjustSelectedCover =>
        CanEditInputs && TryGetSelectedCoverState(out _, out _, out _, out _, out _, out _);

    public double SelectedStartMinimumMs =>
        TryGetSelectedStartState(out _, out _, out _, out _, out long minStartMs, out _) ? minStartMs : 0;

    public double SelectedStartMaximumMs =>
        TryGetSelectedStartState(out _, out _, out _, out _, out _, out long maxStartMs) ? maxStartMs : 0;

    public double SelectedStartValueMs =>
        TryGetSelectedStartState(out _, out long startUs, out _, out _, out long minStartMs, out long maxStartMs)
            ? Math.Clamp(startUs / 1000d, minStartMs, maxStartMs)
            : 0;

    public double SelectedCoverMinimumMs =>
        TryGetSelectedCoverState(out _, out _, out _, out long minCoverMs, out _, out _) ? minCoverMs : 0;

    public double SelectedCoverMaximumMs =>
        TryGetSelectedCoverState(out _, out _, out _, out _, out long maxCoverMs, out _) ? maxCoverMs : 0;

    public double SelectedCoverValueMs =>
        TryGetSelectedCoverState(out _, out _, out _, out _, out _, out double coverMs) ? coverMs : 0;

    public string SelectedStartDisplay
    {
        get
        {
            if (!TryGetSelectedStartState(out _, out long startUs, out _, out _, out long minStartMs, out long maxStartMs))
                return string.Empty;

            double startedMs = Math.Clamp(startUs / 1000d, minStartMs, maxStartMs);
            return VideoSegmentTimecode.Format((long)Math.Round(startedMs * 1000d, MidpointRounding.AwayFromZero));
        }
    }

    public string SelectedCoverDisplay
    {
        get
        {
            if (!TryGetSelectedCoverState(out _, out _, out _, out _, out _, out double coverMs))
                return string.Empty;

            return VideoSegmentTimecode.Format((long)Math.Round(coverMs * 1000d, MidpointRounding.AwayFromZero));
        }
    }

    public override bool IsProcessingAllowed =>
        !IsScanning
        && IsVideoLoaded
        && !IsProbingVideo
        && !HasValidationErrors
        && Segments.Count > 0
        && !string.IsNullOrWhiteSpace(OutputDirectory)
        && HasMatchingLoadedSourcePath();

    public int ProtocolIndex
    {
        get => _protocolIndex;
        set
        {
            if (value == _protocolIndex) return;
            if (ProtocolFormatMatrix.GetAvailableFormats(value).Length == 0) return;
            _protocolIndex = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedProtocolOption));
            RefreshAvailableOutputFormats(value);
        }
    }

    public BatchSelectOption? SelectedProtocolOption
    {
        get => ProtocolOptions.FirstOrDefault(o => o.Id == _protocolIndex) ?? ProtocolOptions.FirstOrDefault();
        set
        {
            if (value is not null && value.Id != _protocolIndex)
                ProtocolIndex = value.Id;
        }
    }

    public int OutputFormatIndex
    {
        get => _outputFormatIndex;
        set
        {
            if (value == _outputFormatIndex) return;
            if (!ProtocolFormatMatrix.IsAvailable(_protocolIndex, value)) return;
            _outputFormatIndex = value;
            OnPropertyChanged();
            SelectedOutputFormat = AvailableOutputFormats.FirstOrDefault(f => f.Id == value);
        }
    }

    public BatchSelectOption? SelectedOutputFormat
    {
        get => _selectedOutputFormat;
        set
        {
            if (ReferenceEquals(_selectedOutputFormat, value)) return;
            _selectedOutputFormat = value;
            OnPropertyChanged();
            if (value is not null && value.Id != _outputFormatIndex)
            {
                _outputFormatIndex = value.Id;
                OnPropertyChanged(nameof(OutputFormatIndex));
            }
            OnPropertyChanged(nameof(SelectedOutputProfile));
        }
    }

    public OutputProfile SelectedOutputProfile => ProductSelectionAdapter.Merge(_protocolIndex, _outputFormatIndex);

    private new void SetStatus(string resourceKey, params object[] args)
    {
        _statusResourceKey = resourceKey;
        _statusResourceArgs = args ?? [];
        base.SetStatus(resourceKey, _statusResourceArgs);
    }

    private void RestoreStatus()
    {
        base.SetStatus(_statusResourceKey, _statusResourceArgs);
    }

    private bool HasMatchingLoadedSourcePath()
    {
        if (string.IsNullOrWhiteSpace(_loadedSourceVideoPath) || string.IsNullOrWhiteSpace(SourceVideoPath))
        {
            return false;
        }

        try
        {
            string current = Path.GetFullPath(SourceVideoPath.Trim());
            return string.Equals(current, _loadedSourceVideoPath, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public override string ActionBtnText => IsProcessing
        ? (_cancelledByUser ? ResourceService.GetString("Btn_Stopping") : ResourceService.GetString("Btn_Stop"))
        : ResourceService.GetString("SegmentPage_ActionBtn.Text");

    protected override string ProcessingStatusKey => "SegmentPage_Status_Running.Text";

    partial void OnIsProbingVideoChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditInputs));
        OnPropertyChanged(nameof(IsProcessingAllowed));
    }

    partial void OnHasCoverPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(HasNoCoverPreview));
    }

    partial void OnHasTimelineThumbnailsChanged(bool value)
    {
        OnPropertyChanged(nameof(HasNoTimelineThumbnails));
    }

    partial void OnOutputDirectoryChanged(string value)
    {
        OnPropertyChanged(nameof(IsProcessingAllowed));
    }

    partial void OnSourceVideoPathChanged(string value)
    {
        OnPropertyChanged(nameof(IsProcessingAllowed));
        OnPropertyChanged(nameof(ActionBtnText));
    }

    partial void OnIsVideoLoadedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsProcessingAllowed));
        OnPropertyChanged(nameof(ActionBtnText));
    }

    partial void OnSelectedSegmentChanged(SegmentItemViewModel? value)
    {
        RefreshTimelineThumbnails();
        _ = RefreshCoverPreviewAsync();
        RefreshSelectedSliderState();
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(IsProcessing) or nameof(IsProbingVideo) or nameof(HasValidationErrors) or nameof(OutputDirectory))
        {
            OnPropertyChanged(nameof(CanEditInputs));
            OnPropertyChanged(nameof(IsProcessingAllowed));
            OnPropertyChanged(nameof(ActionBtnText));
            OnPropertyChanged(nameof(CanAdjustSelectedStart));
            OnPropertyChanged(nameof(CanAdjustSelectedCover));
        }
    }

    public async Task SetSourceVideoAsync(string path)
    {
        if (IsProcessing) return;
        CancelPreviewLoads();

        ClearPreviewCollections();
        ClearSegments();

        SourceVideoPath = path ?? string.Empty;
        _loadedSourceVideoPath = string.Empty;
        SourceDurationUs = 0;
        VideoInfoText = string.Empty;
        IsVideoLoaded = false;
        HasValidationErrors = false;
        ValidationSummary = string.Empty;
        SetStatus("SegmentPage_Status_Ready.Text");

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        IsProbingVideo = true;
        SetStatus("SegmentPage_Status_Probing.Text");
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            await DialogService.ShowInfoAsync(
                ResourceService.GetString("SegmentPage_Msg_ProbeFailedTitle.Text"),
                ResourceService.Format("SegmentPage_Msg_ProbeFailedFormat.Text", ex.Message),
                ResourceService.GetString("Msg_GotIt"));
            SetStatus("SegmentPage_Status_Ready.Text");
            IsProbingVideo = false;
            return;
        }

        if (!File.Exists(fullPath))
        {
            await DialogService.ShowInfoAsync(
                ResourceService.GetString("SegmentPage_Msg_ProbeFailedTitle.Text"),
                ResourceService.Format("SegmentPage_Msg_ProbeFailedFormat.Text", "File not found."),
                ResourceService.GetString("Msg_GotIt"));
            SetStatus("SegmentPage_Status_Ready.Text");
            IsProbingVideo = false;
            return;
        }

        try
        {
            var attempt = await NativeMediaService.TryProbeVideoAsync(fullPath, CancellationToken.None).ConfigureAwait(true);
            var facts = attempt.Facts;
            if (!attempt.Succeeded || facts is null || facts.Width == 0 || facts.Height == 0 || facts.DurationSeconds <= 0)
            {
                await DialogService.ShowInfoAsync(
                    ResourceService.GetString("SegmentPage_Msg_ProbeFailedTitle.Text"),
                    ResourceService.Format("SegmentPage_Msg_ProbeFailedFormat.Text", attempt.Diagnostic ?? fullPath),
                    ResourceService.GetString("Msg_GotIt"));
                SetStatus("SegmentPage_Status_Ready.Text");
                return;
            }

            SourceVideoPath = fullPath;
            _loadedSourceVideoPath = fullPath;
            SourceDurationUs = (long)Math.Round(facts.DurationSeconds * 1_000_000d, MidpointRounding.AwayFromZero);
            IsVideoLoaded = true;
            VideoInfoText = ResourceService.Format(
                "SegmentPage_VideoInfo.Text",
                VideoSegmentTimecode.Format(SourceDurationUs),
                facts.Width,
                facts.Height,
                facts.Fps);

            if (string.IsNullOrWhiteSpace(OutputDirectory))
            {
                string? dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    OutputDirectory = Path.Combine(dir, "LivePhotoSegments");
                }
            }

            var defaultSegment = VideoSegmentRules.CreateDefault(SourceDurationUs, 0);
            if (defaultSegment is not null)
            {
                AddSegmentInternal(defaultSegment);
                SelectedSegment = Segments.FirstOrDefault();
            }

            Validate();
            SetStatus("SegmentPage_Status_Ready.Text");

            RefreshTimelineThumbnails();
            await RefreshCoverPreviewAsync();
        }
        catch (Exception ex)
        {
            await DialogService.ShowInfoAsync(
                ResourceService.GetString("SegmentPage_Msg_ProbeFailedTitle.Text"),
                ResourceService.Format("SegmentPage_Msg_ProbeFailedFormat.Text", ex.Message),
                ResourceService.GetString("Msg_GotIt"));
            SetStatus("SegmentPage_Status_Ready.Text");
        }
        finally
        {
            IsProbingVideo = false;
            OnPropertyChanged(nameof(CanEditInputs));
            OnPropertyChanged(nameof(IsProcessingAllowed));
        }
    }

    public async Task CommitSourcePathAsync()
    {
        if (IsProcessing || IsProbingVideo) return;

        string path = SourceVideoPath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            // Cleared source commit must reset stale loaded state.
            if (IsVideoLoaded || Segments.Count > 0 || TimelineThumbnails.Count > 0 || CoverPreview is not null || !string.IsNullOrWhiteSpace(_loadedSourceVideoPath))
            {
                await SetSourceVideoAsync(string.Empty);
            }
            return;
        }

        // Avoid redundant probe when the current path already matches the loaded source.
        if (IsVideoLoaded && HasMatchingLoadedSourcePath())
        {
            return;
        }

        await SetSourceVideoAsync(path);
    }

    public void AddSegment()
    {
        if (!IsVideoLoaded || IsProcessing) return;

        long preferredStart = 0;
        var last = Segments.LastOrDefault();
        if (last is not null && VideoSegmentTimecode.TryParseUs(last.EndText, out long endUs))
        {
            preferredStart = endUs;
        }

        var spec = VideoSegmentRules.CreateDefault(SourceDurationUs, preferredStart);
        if (spec is null) return;

        var item = AddSegmentInternal(spec);
        SelectedSegment = item;
        Validate();
    }

    private SegmentItemViewModel AddSegmentInternal(VideoSegmentSpec spec)
    {
        var item = new SegmentItemViewModel(spec)
        {
            DisplayIndex = Segments.Count + 1
        };
        item.Changed += OnSegmentChanged;
        Segments.Add(item);
        RenumberSegments();
        return item;
    }

    public void RemoveSegment(SegmentItemViewModel item)
    {
        if (IsProcessing || item is null) return;
        int index = Segments.IndexOf(item);
        if (index < 0) return;

        item.Changed -= OnSegmentChanged;
        Segments.RemoveAt(index);
        RenumberSegments();

        if (Segments.Count == 0)
        {
            SelectedSegment = null;
        }
        else
        {
            int nextIndex = Math.Min(index, Segments.Count - 1);
            SelectedSegment = Segments[nextIndex];
        }

        Validate();
        _ = RefreshCoverPreviewAsync();
    }

    public void SetSelectedCover(long ptsUs)
    {
        if (SelectedSegment is null)
        {
            SelectedSegment = Segments.FirstOrDefault();
            if (SelectedSegment is null) return;
        }

        SelectedSegment.CoverText = VideoSegmentTimecode.Format(ptsUs);
        // CoverText setter triggers change -> validate/preview refresh.
    }

    public void SetSelectedStartValueMs(double valueMs)
    {
        if (_refreshingSliderState || !CanEditInputs) return;
        if (!TryGetSelectedStartState(out var segment, out long startUs, out long endUs, out long coverUs,
                out long minStartMs, out long maxStartMs))
        {
            return;
        }
        if (double.IsNaN(valueMs) || double.IsInfinity(valueMs)) return;

        long newStartMs = (long)Math.Round(
            Math.Clamp(valueMs, minStartMs, maxStartMs), MidpointRounding.AwayFromZero);
        newStartMs = Math.Clamp(newStartMs, minStartMs, maxStartMs);
        long newStartUs = newStartMs * 1000;
        if (newStartUs == startUs) return;

        var shifted = VideoSegmentRules.ShiftStart(
            new VideoSegmentSpec(startUs, endUs, coverUs), newStartUs);
        ApplySegmentTimes(segment, shifted);
    }

    public void SetSelectedCoverValueMs(double valueMs)
    {
        if (_refreshingSliderState || !CanEditInputs) return;
        if (!TryGetSelectedCoverState(out var segment, out long startUs, out long endUs,
                out long minCoverMs, out long maxCoverMs, out _))
        {
            return;
        }
        if (double.IsNaN(valueMs) || double.IsInfinity(valueMs)) return;

        long newCoverMs = (long)Math.Round(
            Math.Clamp(valueMs, minCoverMs, maxCoverMs), MidpointRounding.AwayFromZero);
        newCoverMs = Math.Clamp(newCoverMs, minCoverMs, maxCoverMs);
        long newCoverUs = newCoverMs * 1000;
        if (VideoSegmentTimecode.TryParseUs(segment.CoverText, out long oldCoverUs) && oldCoverUs == newCoverUs)
            return;

        segment.CoverText = VideoSegmentTimecode.Format(newCoverUs);
        // CoverText setter triggers change -> validate/preview refresh.
    }

    private bool TryGetSelectedStartState(
        out SegmentItemViewModel segment,
        out long startUs,
        out long endUs,
        out long coverUs,
        out long minStartMs,
        out long maxStartMs)
    {
        segment = null!;
        startUs = 0;
        endUs = 0;
        coverUs = 0;
        minStartMs = 0;
        maxStartMs = 0;

        var row = SelectedSegment;
        if (row is null || !IsVideoLoaded || SourceDurationUs <= 0) return false;
        int index = Segments.IndexOf(row);
        if (index < 0) return false;

        if (!VideoSegmentTimecode.TryParseUs(row.StartText, out startUs)
            || !VideoSegmentTimecode.TryParseUs(row.EndText, out endUs)
            || !VideoSegmentTimecode.TryParseUs(row.CoverText, out coverUs))
        {
            return false;
        }

        long durationUs = endUs - startUs;
        long previousEndUs = 0;
        if (index > 0
            && !VideoSegmentTimecode.TryParseUs(Segments[index - 1].EndText, out previousEndUs))
        {
            return false;
        }

        if (!VideoSegmentRules.TryGetStartRange(
                SourceDurationUs, previousEndUs, durationUs, out long minUs, out long maxUs))
        {
            return false;
        }

        minStartMs = (minUs + 999) / 1000;
        maxStartMs = maxUs / 1000;
        if (minStartMs > maxStartMs) return false;

        segment = row;
        return true;
    }

    private bool TryGetSelectedCoverState(
        out SegmentItemViewModel segment,
        out long startUs,
        out long endUs,
        out long minCoverMs,
        out long maxCoverMs,
        out double currentCoverMs)
    {
        segment = null!;
        startUs = 0;
        endUs = 0;
        minCoverMs = 0;
        maxCoverMs = 0;
        currentCoverMs = 0;

        var row = SelectedSegment;
        if (row is null || !IsVideoLoaded) return false;

        if (!VideoSegmentTimecode.TryParseUs(row.StartText, out startUs)
            || !VideoSegmentTimecode.TryParseUs(row.EndText, out endUs))
        {
            return false;
        }

        if (!VideoSegmentRules.TryGetCoverRange(startUs, endUs, out long minUs, out long maxUs))
            return false;

        // Slider values are whole milliseconds. Maximum stays strictly below the segment end.
        minCoverMs = (minUs + 999) / 1000;
        maxCoverMs = maxUs / 1000;
        if (minCoverMs > maxCoverMs) return false;

        if (VideoSegmentTimecode.TryParseUs(row.CoverText, out long coverUs))
        {
            currentCoverMs = Math.Clamp(coverUs / 1000d, minCoverMs, maxCoverMs);
        }
        else
        {
            currentCoverMs = minCoverMs;
        }

        segment = row;
        return true;
    }

    private void ApplySegmentTimes(SegmentItemViewModel segment, VideoSegmentSpec spec)
    {
        _applyingSegmentTimes = true;
        try
        {
            segment.StartText = VideoSegmentTimecode.Format(spec.StartUs);
            segment.EndText = VideoSegmentTimecode.Format(spec.EndUs);
            segment.CoverText = VideoSegmentTimecode.Format(spec.CoverUs);
        }
        finally
        {
            _applyingSegmentTimes = false;
        }

        OnSegmentChanged(segment);
    }

    private void RefreshSelectedSliderState()
    {
        // Range changes can make RangeBase coerce Slider.Value and raise ValueChanged.
        // Those source-driven events must not feed back into the selected segment.
        _refreshingSliderState = true;
        try
        {
            OnPropertyChanged(nameof(HasSelectedSegment));
            OnPropertyChanged(nameof(CanAdjustSelectedStart));
            OnPropertyChanged(nameof(CanAdjustSelectedCover));
            OnPropertyChanged(nameof(SelectedStartMinimumMs));
            OnPropertyChanged(nameof(SelectedStartMaximumMs));
            OnPropertyChanged(nameof(SelectedStartValueMs));
            OnPropertyChanged(nameof(SelectedCoverMinimumMs));
            OnPropertyChanged(nameof(SelectedCoverMaximumMs));
            OnPropertyChanged(nameof(SelectedCoverValueMs));
            OnPropertyChanged(nameof(SelectedStartDisplay));
            OnPropertyChanged(nameof(SelectedCoverDisplay));
        }
        finally
        {
            _refreshingSliderState = false;
        }
    }

    public void Validate()
    {
        if (!IsVideoLoaded || SourceDurationUs <= 0)
        {
            foreach (var segment in Segments)
            {
                segment.SetError(null);
            }

            if (Segments.Count == 0)
            {
                HasValidationErrors = true;
                ValidationSummary = ResourceService.GetString("SegmentPage_Validation_NoSegments.Text");
            }
            else
            {
                HasValidationErrors = false;
                ValidationSummary = string.Empty;
            }

            OnPropertyChanged(nameof(IsProcessingAllowed));
            return;
        }

        var parsedSpecs = new VideoSegmentSpec?[Segments.Count];
        bool allParsed = true;

        for (int i = 0; i < Segments.Count; i++)
        {
            var row = Segments[i];
            bool startOk = VideoSegmentTimecode.TryParseUs(row.StartText, out long startUs);
            bool endOk = VideoSegmentTimecode.TryParseUs(row.EndText, out long endUs);
            bool coverOk = VideoSegmentTimecode.TryParseUs(row.CoverText, out long coverUs);

            if (!startOk || !endOk || !coverOk)
            {
                row.SetError(ResourceService.GetString("SegmentPage_Validation_InvalidTime.Text"));
                allParsed = false;
                continue;
            }

            row.SetError(null);
            parsedSpecs[i] = new VideoSegmentSpec(startUs, endUs, coverUs);
        }

        if (allParsed)
        {
            var specs = parsedSpecs.Select(s => s!).ToArray();
            var issues = VideoSegmentRules.Validate(specs, SourceDurationUs);
            var issueByIndex = new Dictionary<int, VideoSegmentIssueCode>();
            foreach (var issue in issues)
            {
                if (issue.SegmentIndex >= 0 && !issueByIndex.ContainsKey(issue.SegmentIndex))
                {
                    issueByIndex[issue.SegmentIndex] = issue.Code;
                }
            }

            for (int i = 0; i < Segments.Count; i++)
            {
                if (issueByIndex.TryGetValue(i, out var code))
                {
                    Segments[i].SetError(ResourceService.GetString($"SegmentPage_Validation_{code}.Text"));
                }
                else
                {
                    Segments[i].SetError(null);
                }
            }

            if (issues.Any(i => i.SegmentIndex < 0 && i.Code == VideoSegmentIssueCode.NoSegments))
            {
                ValidationSummary = ResourceService.GetString("SegmentPage_Validation_NoSegments.Text");
            }
            else
            {
                string? firstRowError = Segments.Select(s => s.ErrorMessage).FirstOrDefault(e => !string.IsNullOrEmpty(e));
                if (!string.IsNullOrEmpty(firstRowError))
                {
                    ValidationSummary = firstRowError;
                }
                else if (SourceDurationUs < VideoSegmentRules.MinDurationUs)
                {
                    ValidationSummary = ResourceService.GetString("SegmentPage_Validation_VideoTooShort.Text");
                }
                else
                {
                    ValidationSummary = string.Empty;
                }
            }
        }
        else
        {
            string? firstRowError = Segments.Select(s => s.ErrorMessage).FirstOrDefault(e => !string.IsNullOrEmpty(e));
            ValidationSummary = firstRowError ?? string.Empty;
        }

        if (Segments.Count == 0 && string.IsNullOrEmpty(ValidationSummary))
        {
            ValidationSummary = ResourceService.GetString("SegmentPage_Validation_NoSegments.Text");
        }

        HasValidationErrors = !string.IsNullOrEmpty(ValidationSummary) || Segments.Any(s => s.HasError);
        OnPropertyChanged(nameof(IsProcessingAllowed));
    }

    public async Task ToggleProcessingAsync()
    {
        if (IsProcessing)
        {
            CancelProcessing();
            SetStatus("SegmentPage_Status_Cancelling.Text");
            return;
        }

        if (!IsVideoLoaded || IsProbingVideo) return;

        // Enforce loaded-source identity: do not generate against a stale/edited/blanked path.
        if (!HasMatchingLoadedSourcePath())
        {
            return;
        }

        Validate();
        if (HasValidationErrors) return;

        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            await DialogService.ShowInfoAsync(
                ResourceService.GetString("SegmentPage_Msg_NoOutputFolderTitle.Text"),
                ResourceService.GetString("SegmentPage_Msg_NoOutputFolder.Text"),
                ResourceService.GetString("Msg_GotIt"));
            return;
        }

        if (BatchWorkCoordinator.Instance.IsAnyOtherWorkbenchProcessing(this))
        {
            await ShowOtherPageProcessingDialogAsync();
            return;
        }

        var specs = new List<VideoSegmentSpec>(Segments.Count);
        foreach (var row in Segments)
        {
            if (!VideoSegmentTimecode.TryParseUs(row.StartText, out long startUs)
                || !VideoSegmentTimecode.TryParseUs(row.EndText, out long endUs)
                || !VideoSegmentTimecode.TryParseUs(row.CoverText, out long coverUs))
            {
                Validate();
                return;
            }

            specs.Add(new VideoSegmentSpec(startUs, endUs, coverUs));
        }

        _cancelledByUser = false;
        InitializeRunState();
        _runCompleted.Clear();
        _runStopwatch.Restart();
        Progress = 0;
        ProgressText = $"0/{specs.Count}";
        foreach (var row in Segments)
        {
            row.SetError(null);
            row.SetState(SegmentItemState.Pending, null);
        }
        SetStatus("SegmentPage_Status_Running.Text", 1, specs.Count);

        var request = new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = SourceVideoPath,
            OutputDirectory = OutputDirectory,
            OutputProfile = SelectedOutputProfile,
            Segments = specs
        };

        var progress = new CallbackProgress<VideoSegmentProgress>(p => UiDispatcher.Post(() => ApplyProgress(p, specs.Count)));

        try
        {
            VideoSegmentLivePhotoResult result = await VideoSegmentLivePhotoService.GenerateAsync(request, progress, GetProcessingToken()).ConfigureAwait(true);

            if (result.IsSuccess)
            {
                Progress = 100;
                ProgressText = $"{result.CompletedSegments.Count}/{result.CompletedSegments.Count}";
                SetStatus("SegmentPage_Status_Done.Text", result.CompletedSegments.Count);

                foreach (var completed in result.CompletedSegments)
                {
                    if (completed.SegmentIndex >= 0 && completed.SegmentIndex < Segments.Count)
                    {
                        Segments[completed.SegmentIndex].SetState(SegmentItemState.Completed, completed.SegmentDirectory);
                        Segments[completed.SegmentIndex].SetError(null);
                    }
                }

                NotificationService.ShowBatchCompleted("LivePhotoBox", result.CompletedSegments.Count, 0, _runStopwatch.Elapsed.TotalSeconds, OutputDirectory);
            }
            else
            {
                if (result.FailedSegmentIndex >= 0 && result.FailedSegmentIndex < Segments.Count)
                {
                    Segments[result.FailedSegmentIndex].SetState(SegmentItemState.Failed, null);
                    Segments[result.FailedSegmentIndex].SetError(result.ErrorMessage);
                }

                foreach (var completed in result.CompletedSegments)
                {
                    if (completed.SegmentIndex >= 0 && completed.SegmentIndex < Segments.Count)
                    {
                        Segments[completed.SegmentIndex].SetState(SegmentItemState.Completed, completed.SegmentDirectory);
                    }
                }

                SetStatus("SegmentPage_Status_Failed.Text", result.FailedSegmentIndex + 1, result.ErrorMessage ?? string.Empty);
                NotificationService.ShowBatchCompleted("LivePhotoBox", result.CompletedSegments.Count, 1, _runStopwatch.Elapsed.TotalSeconds, OutputDirectory);
                await DialogService.ShowInfoAsync(
                    ResourceService.GetString("SegmentPage_Msg_FailedTitle.Text"),
                    ResourceService.Format("SegmentPage_Msg_FailedFormat.Text", result.FailedSegmentIndex + 1, result.ErrorMessage ?? string.Empty),
                    ResourceService.GetString("Msg_GotIt"));
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("SegmentPage_Status_Cancelled.Text");
            foreach (var row in Segments)
            {
                if (row.State is SegmentItemState.Processing or SegmentItemState.Pending && row.OutputDirectory is null)
                {
                    // Keep completed rows; reset non-completed rows to pending.
                    if (row.State != SegmentItemState.Completed)
                    {
                        row.SetState(SegmentItemState.Pending, row.OutputDirectory);
                    }
                }
            }
            // Ensure rows not completed are pending
            foreach (var row in Segments)
            {
                if (row.State != SegmentItemState.Completed)
                {
                    row.SetState(SegmentItemState.Pending, row.OutputDirectory);
                }
            }
            NotificationService.ShowBatchCompleted("LivePhotoBox", _runCompleted.Count, 0, _runStopwatch.Elapsed.TotalSeconds, OutputDirectory);
        }
        catch (Exception ex)
        {
            SetStatus("SegmentPage_Status_FailedGeneric.Text", ex.Message);
            NotificationService.ShowBatchCompleted("LivePhotoBox", _runCompleted.Count, 1, _runStopwatch.Elapsed.TotalSeconds, OutputDirectory);
            await DialogService.ShowInfoAsync(
                ResourceService.GetString("SegmentPage_Msg_FailedTitle.Text"),
                ResourceService.Format("SegmentPage_Status_FailedGeneric.Text", ex.Message),
                ResourceService.GetString("Msg_GotIt"));
        }
        finally
        {
            _runStopwatch.Stop();
            FinalizeRunState();
            OnPropertyChanged(nameof(IsProcessingAllowed));
            OnPropertyChanged(nameof(CanEditInputs));
            OnPropertyChanged(nameof(ActionBtnText));
        }
    }

    public Task OpenOutputFolderAsync()
    {
        if (!string.IsNullOrWhiteSpace(OutputDirectory) && Directory.Exists(OutputDirectory))
        {
            FilePickerService.OpenFolderInExplorer(OutputDirectory);
        }

        return Task.CompletedTask;
    }

    public void CancelPreviewLoads()
    {
        CancelThumbnailLoad();
        _requestedThumbnailKey = null;

        try { _coverPreviewCts?.Cancel(); } catch { }
        _coverPreviewCts?.Dispose();
        _coverPreviewCts = null;
        _coverPreviewVersion++;
    }

    private void CancelThumbnailLoad()
    {
        try { _thumbnailCts?.Cancel(); } catch { }
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;
        _thumbnailVersion++;
    }

    public void RefreshLocalization()
    {
        foreach (var row in Segments)
        {
            row.RefreshLocalizedState();
        }

        RebuildProtocolOptions();
        RefreshAvailableOutputFormats(_protocolIndex);
        OnPropertyChanged(nameof(ActionBtnText));

        // Re-render the current status in the new language without discarding terminal/run context.
        RestoreStatus();

        Validate();
        RefreshSelectedSliderState();
    }

    protected override void OnBeginScanSession() { }
    protected override void OnApplyScanProgress(Models.WorkProgressSnapshot snapshot) { }
    protected override void OnCompleteScanSnapshot() { }
    protected override void OnInitializeRunState() { }
    protected override void OnFinalizeRunState() { }
    protected override void OnClearState()
    {
        CancelPreviewLoads();
        ClearPreviewCollections();
        ClearSegments();
        SourceVideoPath = string.Empty;
        _loadedSourceVideoPath = string.Empty;
        OutputDirectory = string.Empty;
        ResetOutputSelection();
        SourceDurationUs = 0;
        VideoInfoText = string.Empty;
        IsVideoLoaded = false;
        IsProbingVideo = false;
        HasValidationErrors = false;
        ValidationSummary = string.Empty;
        SetStatus("SegmentPage_Status_Ready.Text");
    }

    protected override void ResetScanResults() { }

    private void ResetOutputSelection()
    {
        _protocolIndex = DefaultOutputProtocolIndex;
        _outputFormatIndex = DefaultOutputFormatIndex;
        OnPropertyChanged(nameof(ProtocolIndex));
        OnPropertyChanged(nameof(SelectedProtocolOption));
        RefreshAvailableOutputFormats(_protocolIndex);
    }

    private void RebuildProtocolOptions()
    {
        ProtocolOptions.Clear();
        (int Id, string NameKey, string HintKey)[] specs =
        [
            (1, "MergePage_Protocol_V1.Content", "MergePage_Protocol_V1_Hint"),
            (2, "MergePage_Protocol_V2.Content", "MergePage_Protocol_V2_Hint"),
            (3, "MergePage_Protocol_Oppo.Content", "MergePage_Protocol_Oppo_Hint"),
            (4, "MergePage_Protocol_Vivo.Content", "MergePage_Protocol_Vivo_Hint"),
            (5, "MergePage_Protocol_Samsung.Content", "MergePage_Protocol_Samsung_Hint"),
            (6, "MergePage_Protocol_Huawei.Content", "MergePage_Protocol_Huawei_Hint"),
            (AppleLivePhotoProtocolIndex, "MergePage_Protocol_Apple.Content", "MergePage_Protocol_Apple_Hint"),
        ];
        foreach (var (id, nameKey, hintKey) in specs)
        {
            ProtocolOptions.Add(new BatchSelectOption
            {
                Id = id,
                DisplayName = ResourceService.GetString(nameKey),
                Hint = ResolveHint(hintKey)
            });
        }

        OnPropertyChanged(nameof(SelectedProtocolOption));
    }

    public void RefreshAvailableOutputFormats(int protocolIndex)
    {
        int[] available = ProtocolFormatMatrix.GetAvailableFormats(protocolIndex);
        AvailableOutputFormats.Clear();
        foreach (int formatIndex in available)
            AvailableOutputFormats.Add(CreateSegmentFormatOption(formatIndex, protocolIndex));

        int targetFormat = available.Contains(_outputFormatIndex)
            ? _outputFormatIndex
            : ProtocolFormatMatrix.GetDefaultFormat(protocolIndex);
        _outputFormatIndex = targetFormat;
        _selectedOutputFormat = AvailableOutputFormats.FirstOrDefault(f => f.Id == targetFormat)
            ?? AvailableOutputFormats.FirstOrDefault();

        OnPropertyChanged(nameof(OutputFormatIndex));
        OnPropertyChanged(nameof(SelectedOutputFormat));
        OnPropertyChanged(nameof(SelectedOutputProfile));
    }

    private static BatchSelectOption CreateSegmentFormatOption(int formatIndex, int protocolIndex)
    {
        string nameKey = formatIndex switch
        {
            ProtocolFormatMatrix.FormatJpgMp4 => "SegmentPage_OutputFormat_JpgMp4.Content",
            ProtocolFormatMatrix.FormatJpgMov => "SegmentPage_OutputFormat_JpgMov.Content",
            ProtocolFormatMatrix.FormatHeicMp4 => "SegmentPage_OutputFormat_HeicMp4.Content",
            ProtocolFormatMatrix.FormatHeicMov => "SegmentPage_OutputFormat_HeicMov.Content",
            ProtocolFormatMatrix.FormatHeicMp4H265 => "SegmentPage_OutputFormat_HeicMp4Hevc.Content",
            _ => string.Empty
        };
        string name = nameKey.Length == 0 ? string.Empty : ResourceService.GetString(nameKey);
        if (string.IsNullOrWhiteSpace(name) || name == nameKey)
            name = formatIndex >= 0 && formatIndex < ProtocolFormatMatrix.FormatNames.Length
                ? ProtocolFormatMatrix.FormatNames[formatIndex]
                : string.Empty;

        bool isApple = protocolIndex == AppleLivePhotoProtocolIndex;
        bool hasWarning = protocolIndex == GoogleMotionPhotoV2ProtocolIndex
            && formatIndex == ProtocolFormatMatrix.FormatHeicMov;
        string hintKey = formatIndex switch
        {
            ProtocolFormatMatrix.FormatJpgMp4 => "SegmentPage_FormatHint_Compatible",
            ProtocolFormatMatrix.FormatJpgMov => isApple
                ? "SegmentPage_FormatHint_AppleDualFile"
                : "SegmentPage_FormatHint_Balanced",
            ProtocolFormatMatrix.FormatHeicMp4 => "SegmentPage_FormatHint_Efficient",
            ProtocolFormatMatrix.FormatHeicMov => isApple
                ? "SegmentPage_FormatHint_AppleDualFile"
                : "SegmentPage_FormatHint_GoogleOnly",
            ProtocolFormatMatrix.FormatHeicMp4H265 => "SegmentPage_FormatHint_HevcEfficient",
            _ => string.Empty
        };

        return new BatchSelectOption
        {
            Id = formatIndex,
            DisplayName = name,
            Hint = ResolveHint(hintKey),
            HasWarning = hasWarning
        };
    }

    private static string ResolveHint(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return string.Empty;
        string value = ResourceService.GetString(key);
        return value == key ? string.Empty : value;
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        UiDispatcher.Post(RefreshLocalization);
    }

    private void OnSegmentChanged(SegmentItemViewModel item)
    {
        if (_applyingSegmentTimes) return;

        Validate();
        RefreshSelectedSliderState();
        RefreshTimelineThumbnails();
        if (ReferenceEquals(item, SelectedSegment) && VideoSegmentTimecode.TryParseUs(item.CoverText, out _))
        {
            _ = RefreshCoverPreviewAsync();
        }
    }

    private void RenumberSegments()
    {
        for (int i = 0; i < Segments.Count; i++)
        {
            Segments[i].DisplayIndex = i + 1;
        }
    }

    private void ClearSegments()
    {
        foreach (var row in Segments)
        {
            row.Changed -= OnSegmentChanged;
        }
        Segments.Clear();
        SelectedSegment = null;
    }

    private void ClearPreviewCollections()
    {
        ClearTimelineThumbnails();
        _requestedThumbnailKey = null;

        CoverPreview?.Dispose();
        CoverPreview = null;
        HasCoverPreview = false;
    }

    private void ClearTimelineThumbnails()
    {
        var oldItems = TimelineThumbnails.ToList();
        TimelineThumbnails.Clear();
        HasTimelineThumbnails = false;

        foreach (var thumb in oldItems)
        {
            thumb.Bitmap.Dispose();
        }
    }

    private void RefreshTimelineThumbnails()
    {
        if (!TryGetSelectedThumbnailRange(out string videoPath, out long startUs, out long endUs))
        {
            CancelThumbnailLoad();
            ClearTimelineThumbnails();
            _requestedThumbnailKey = null;
            return;
        }

        string key = $"{videoPath}\n{startUs}\n{endUs}";
        if (string.Equals(key, _requestedThumbnailKey, StringComparison.Ordinal))
            return;

        CancelThumbnailLoad();
        ClearTimelineThumbnails();
        _requestedThumbnailKey = key;

        int version = ++_thumbnailVersion;
        _thumbnailCts = new CancellationTokenSource();
        CancellationToken token = _thumbnailCts.Token;
        _ = LoadThumbnailsAsync(videoPath, startUs, endUs, version, token);
    }

    private bool TryGetSelectedThumbnailRange(out string videoPath, out long startUs, out long endUs)
    {
        videoPath = string.Empty;
        startUs = 0;
        endUs = 0;

        var row = SelectedSegment;
        if (!IsVideoLoaded || row is null || string.IsNullOrWhiteSpace(SourceVideoPath))
            return false;

        if (!VideoSegmentTimecode.TryParseUs(row.StartText, out startUs)
            || !VideoSegmentTimecode.TryParseUs(row.EndText, out endUs))
        {
            return false;
        }

        if (startUs < 0 || endUs <= startUs)
            return false;

        videoPath = SourceVideoPath;
        return true;
    }

    private async Task LoadThumbnailsAsync(
        string videoPath, long startUs, long endUs, int version, CancellationToken token)
    {
        List<ExtractedBgraFrame>? frames = null;
        List<SegmentThumbnailItem>? newItems = null;
        bool published = false;
        try
        {
            if (TimelineThumbnailRefreshDelayMs > 0)
            {
                await Task.Delay(TimelineThumbnailRefreshDelayMs, token).ConfigureAwait(true);
            }

            if (version != _thumbnailVersion || token.IsCancellationRequested)
            {
                return;
            }

            frames = await Task.Run(() =>
            {
                var extracted = new List<ExtractedBgraFrame>(TimelineThumbnailCount);
                using var session = NativeVideoFrameSession.TryOpen(videoPath);
                if (session is null || token.IsCancellationRequested)
                {
                    return extracted;
                }

                int[] sampleIndices = VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
                    session.Probe.FramePtsUs, startUs, endUs, TimelineThumbnailCount);
                if (sampleIndices.Length == 0)
                {
                    return extracted;
                }

                session.ExtractIndicesBgra32(
                    sampleIndices,
                    TimelineThumbnailMaxDimension,
                    (_, frame) =>
                    {
                        if (token.IsCancellationRequested)
                        {
                            frame.Bitmap.Dispose();
                            return false;
                        }

                        extracted.Add(frame);
                        return true;
                    },
                    token);
                return extracted;
            }, token).ConfigureAwait(true);

            if (version != _thumbnailVersion || token.IsCancellationRequested)
            {
                return;
            }

            // Build new items first so bitmap ownership is explicit. Ownership of each
            // frame.Bitmap transfers to its SegmentThumbnailItem when it is added here.
            newItems = new List<SegmentThumbnailItem>(frames.Count);
            foreach (var frame in frames.OrderBy(f => f.PtsUs))
            {
                newItems.Add(new SegmentThumbnailItem(frame.PtsUs, frame.Bitmap));
            }

            if (version != _thumbnailVersion || token.IsCancellationRequested)
            {
                return;
            }

            var oldItems = TimelineThumbnails.ToList();
            try
            {
                TimelineThumbnails.Clear();
                foreach (var item in newItems)
                {
                    TimelineThumbnails.Add(item);
                }

                published = true;
                HasTimelineThumbnails = TimelineThumbnails.Count > 0;

                // Dispose previous thumbnails only after a successful swap.
                foreach (var item in oldItems)
                {
                    item.Bitmap.Dispose();
                }
            }
            catch
            {
                // Roll back to previous thumbnails if the swap fails mid-way.
                try
                {
                    TimelineThumbnails.Clear();
                    foreach (var item in oldItems)
                    {
                        TimelineThumbnails.Add(item);
                    }
                    HasTimelineThumbnails = TimelineThumbnails.Count > 0;
                }
                catch
                {
                    // Best-effort rollback; ownership cleanup below will avoid disposing published items.
                }

                throw;
            }
        }
        catch (OperationCanceledException)
        {
            // Ownership-tracked cleanup happens in finally.
        }
        catch
        {
            if (version == _thumbnailVersion && !published)
            {
                HasTimelineThumbnails = TimelineThumbnails.Count > 0;
            }
        }
        finally
        {
            if (!published)
            {
                // Dispose only bitmaps that were not transferred to published items.
                var publishedSet = new HashSet<SegmentThumbnailItem>(ReferenceEqualityComparer.Instance);
                foreach (var item in TimelineThumbnails)
                {
                    publishedSet.Add(item);
                }

                if (newItems is not null)
                {
                    foreach (var item in newItems)
                    {
                        if (!publishedSet.Contains(item))
                        {
                            item.Bitmap.Dispose();
                        }
                    }
                }
                else if (frames is not null)
                {
                    foreach (var frame in frames)
                    {
                        frame.Bitmap.Dispose();
                    }
                }
            }
        }
    }

    private async Task RefreshCoverPreviewAsync()
    {
        if (!IsVideoLoaded || SelectedSegment is null || string.IsNullOrWhiteSpace(SourceVideoPath))
        {
            var old = CoverPreview;
            CoverPreview = null;
            old?.Dispose();
            HasCoverPreview = false;
            return;
        }

        if (!VideoSegmentTimecode.TryParseUs(SelectedSegment.CoverText, out long coverUs))
        {
            var old = CoverPreview;
            CoverPreview = null;
            old?.Dispose();
            HasCoverPreview = false;
            return;
        }

        int version = ++_coverPreviewVersion;
        _coverPreviewCts?.Dispose();
        _coverPreviewCts = new CancellationTokenSource();
        CancellationToken token = _coverPreviewCts.Token;
        string videoPath = SourceVideoPath;

        try
        {
            var frame = await Task.Run(() =>
                NativeVideoFrameExtractor.TryExtractFrameBgra32(videoPath, coverUs, -1, CoverPreviewMaxDimension, exactSeek: true, token),
                token).ConfigureAwait(true);

            if (version != _coverPreviewVersion || token.IsCancellationRequested)
            {
                frame?.Bitmap.Dispose();
                return;
            }

            var old = CoverPreview;
            CoverPreview = frame?.Bitmap;
            old?.Dispose();
            HasCoverPreview = CoverPreview is not null;
        }
        catch (OperationCanceledException)
        {
            // ignore
        }
        catch
        {
            if (version == _coverPreviewVersion)
            {
                var old = CoverPreview;
                CoverPreview = null;
                old?.Dispose();
                HasCoverPreview = false;
            }
        }
    }

    private void ApplyProgress(VideoSegmentProgress progress, int total)
    {
        if (progress.SegmentIndex < 0 || progress.SegmentIndex >= Segments.Count) return;
        var row = Segments[progress.SegmentIndex];

        switch (progress.Kind)
        {
            case VideoSegmentProgressKind.SegmentStarted:
                row.SetState(SegmentItemState.Processing, null);
                row.SetError(null);
                SetStatus("SegmentPage_Status_Running.Text", progress.SegmentIndex + 1, total);
                break;
            case VideoSegmentProgressKind.SegmentCompleted:
                if (progress.Result is not null)
                {
                    row.SetState(SegmentItemState.Completed, progress.Result.SegmentDirectory);
                    row.SetError(null);
                    if (!_runCompleted.Any(x => x.SegmentIndex == progress.Result.SegmentIndex))
                    {
                        _runCompleted.Add(progress.Result);
                    }
                    Progress = 100.0 * _runCompleted.Count / total;
                    ProgressText = $"{_runCompleted.Count}/{total}";
                }
                break;
            case VideoSegmentProgressKind.SegmentFailed:
                row.SetState(SegmentItemState.Failed, null);
                row.SetError(progress.ErrorMessage);
                break;
        }

        OnPropertyChanged(nameof(ActionBtnText));
        OnPropertyChanged(nameof(IsProcessingAllowed));
    }

    private readonly Stopwatch _runStopwatch = new();
}
