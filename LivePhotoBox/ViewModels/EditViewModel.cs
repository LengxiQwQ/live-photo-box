using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Helpers;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;

namespace LivePhotoBox.ViewModels;

public enum EditDiagnosticSeverity
{
    None = 0,
    Warning = 1,
    Success = 2,
    Error = 3
}

public enum CanvasPreviewKind
{
    None = 0,
    StaticImagePath = 1,
    VideoFrameIndex = 2,
    OppoOriginalPhoto = 3,
    ExternalVideoFrame = 4
}

public sealed record CanvasPreviewRequest(
    CanvasPreviewKind Kind,
    string? ImagePath = null,
    int FrameIndex = -1,
    bool ResetTransform = false,
    long TimestampUs = 0L);

/// <summary>
/// 单张实况照片精修工作台 ViewModel（零旧壳依赖，严格三层解耦 + 三类帧分离）。
/// </summary>
public sealed partial class EditViewModel : ObservableObject, IEditExportProgressNotifier, IDisposable
{
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".jpg", ".jpeg", ".png", ".webp", ".bmp"
    };

    private static readonly HashSet<string> SupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mov", ".mp4"
    };

    public static bool IsSupportedImageExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && SupportedImageExtensions.Contains(ext);

    public static bool IsSupportedVideoExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && SupportedVideoExtensions.Contains(ext);

    public static bool IsSupportedMediaExtension(string? ext) =>
        IsSupportedImageExtension(ext) || IsSupportedVideoExtension(ext);

    private readonly IUiDispatcher _dispatcher;
    private readonly EditOpenPipeline _openPipeline;
    private readonly EditExportService _exportService = new();
    private readonly TimelineFrameCacheService _frameCache = new();
    private readonly object _playableTempLock = new();
    private string? _playableTempVideoPath;
    private string? _playableTempVideoOwnerPath;
    private int _playableTempVideoGeneration;
    private string? _activePlayableVideoPath;
    private CancellationTokenSource? _timelineCts;
    private BitmapLease? _coverThumbLease;
    private BitmapLease? _videoThumbLease;
    private TimelineFrameCacheService.FilmstripBitmapLease? _filmstripThumbLease;
    private BitmapLease? _originalCoverThumbLease;
    private string? _lastCoverThumbPath;
    private string? _lastVideoThumbPath;
    private bool _suppressTimelineCollectionNotifications;
    private volatile bool _disposed;
    private readonly Action<EditDocument?> _onOpenDocumentChanged;
    private readonly Action<EditSessionState> _onOpenSessionStateChanged;
    private readonly Action _onFilmstripUpdated;
    private readonly Action<IReadOnlyList<float>> _onWaveformUpdated;

    public TimelineFrameCacheService FrameCache => _frameCache;
    public ObservableCollection<PocSampleItem> QuickSamples { get; } = new();
    public ObservableCollection<TimelineFrame> TimelineFrames { get; } = new();

    public event Action? TimelineVisualStateChanged;
    public event Action<TimelineFrame>? RequestScrollToFrame;
    public event Action<CanvasPreviewRequest>? CanvasPreviewRequested;
    public event Action? VideoPlaybackSourceInvalidated;
    public event Action? StopPlaybackRequested;

    public EditViewModel(IUiDispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? UiDispatcher.Instance;
        _isMuted = AppSettingsService.GetValue("IsLivePhotoMuted", false);
        _progressPrefixText = ResourceService.GetString("EditPage_ExportProgressPrefixLabel");

        foreach (var sample in PocSampleResolver.DiscoverSamples())
            QuickSamples.Add(sample);

        _openPipeline = new EditOpenPipeline();
        _onOpenDocumentChanged = doc =>
        {
            int capturedGen = _openPipeline.CurrentGeneration;
            var stateSnapshot = _openPipeline.SessionState;
            RunOnUi(() =>
            {
                if (_disposed || capturedGen != _openPipeline.CurrentGeneration)
                    return;
                SessionState = stateSnapshot;
                CurrentDocument = doc;
            });
        };
        _onOpenSessionStateChanged = state =>
        {
            int capturedGen = _openPipeline.CurrentGeneration;
            RunOnUi(() =>
            {
                if (_disposed || capturedGen != _openPipeline.CurrentGeneration)
                    return;
                SessionState = state;
            });
        };
        _onFilmstripUpdated = () =>
            RunOnUi(() =>
            {
                RefreshFilmstripThumbnail();
                RefreshCoverFrameThumbnail();
                NotifyTimelineVisualChanged();
            });
        _onWaveformUpdated = _ =>
            RunOnUi(() =>
            {
                AudioWaveformUpdated?.Invoke();
                NotifyTimelineVisualChanged();
            });
        _openPipeline.DocumentChanged += _onOpenDocumentChanged;
        _openPipeline.SessionStateChanged += _onOpenSessionStateChanged;
        _frameCache.FilmstripUpdated += _onFilmstripUpdated;
        _frameCache.WaveformUpdated += _onWaveformUpdated;

        TimelineFrames.CollectionChanged += (_, _) =>
        {
            if (_suppressTimelineCollectionNotifications)
                return;
            OnPropertyChanged(nameof(HasOriginalPhotoFrame));
            OnPropertyChanged(nameof(CanNavigatePreviousFrame));
            OnPropertyChanged(nameof(CanNavigateNextFrame));
            OnPropertyChanged(nameof(HasSelectedTimelineFrame));
            OnPropertyChanged(nameof(IsMaximizedFramePositionVisible));
            OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
            NotifyTimelineVisualChanged();
        };

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        SettingsViewModel.Instance.PropertyChanged += OnGlobalSettingsPropertyChanged;
        InitializePhotoInfoRows();
        InitializeDraftSupport();
    }

    private void OnGlobalSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsTestToolsVisible))
        {
            RunOnUi(() => OnPropertyChanged(nameof(IsDebugSamplesVisible)));
        }
        else if (e.PropertyName == nameof(SettingsViewModel.ShowTimelineButtonLabels))
        {
            RunOnUi(() => OnPropertyChanged(nameof(ShowTimelineButtonLabels)));
        }
        else if (e.PropertyName is nameof(SettingsViewModel.IsGeoLocationEnabled) or nameof(SettingsViewModel.GeoLocationRegionIndex))
        {
            RunOnUi(() => RefreshPhotoAddress(force: true));
        }
    }

    public bool IsDebugSamplesVisible => SettingsViewModel.Instance.IsTestToolsVisible && QuickSamples.Count > 0;
    public bool ShowTimelineButtonLabels => SettingsViewModel.Instance.ShowTimelineButtonLabels;

    private void OnLanguageChanged(object? sender, string language)
    {
        RunOnUi(() =>
        {
            RebuildLocalizedTargetSelectors();
            NotifyTimingLanguageChanged();
            _infoDraft = null;
            RefreshAllDraftBindings();
            RefreshTimelineAndCanvasBindings();
            OnPropertyChanged(nameof(ShortProtocolBadgeText));
            OnPropertyChanged(nameof(ProtocolMorphologyBadgeText));
            OnPropertyChanged(nameof(ProtocolLine));
            OnPropertyChanged(nameof(DiagnosticBadgeShortLabel));
            NotifyTimelineVisualChanged();
        });
    }

    private void RunOnUi(Action action)
    {
        if (_disposed) return;
        if (_dispatcher.CheckAccess())
        {
            if (!_disposed) action();
        }
        else
        {
            _dispatcher.Post(() =>
            {
                if (!_disposed) action();
            });
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  工作台布局状态（检查器展开/折叠、3 Tab、画布最大化、缩放展示）
    // ══════════════════════════════════════════════════════════════

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditTabVisible))]
    [NotifyPropertyChangedFor(nameof(IsInfoTabVisible))]
    [NotifyPropertyChangedFor(nameof(IsOutputTabVisible))]
    private int _selectedInspectorTabIndex;

    public bool IsEditTabVisible
    {
        get => SelectedInspectorTabIndex == 0;
        set { if (value) SelectedInspectorTabIndex = 0; }
    }

    public bool IsInfoTabVisible
    {
        get => SelectedInspectorTabIndex == 1;
        set { if (value) SelectedInspectorTabIndex = 1; }
    }

    public bool IsOutputTabVisible
    {
        get => SelectedInspectorTabIndex == 2;
        set { if (value) SelectedInspectorTabIndex = 2; }
    }

    [ObservableProperty]
    private bool _isInspectorOpen = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMaximizedFramePositionVisible))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineWorkspace))]
    private bool _isCanvasMaximized;

    private bool _inspectorOpenBeforeMaximize = true;

    public bool IsMaximizedFramePositionVisible => IsCanvasMaximized && HasSelectedTimelineFrame;
    public bool ShowTimelineWorkspace => !IsCanvasMaximized;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanvasZoomPercentText))]
    private double _canvasZoomScale = 1.0;

    public string CanvasZoomPercentText => $"{Math.Round(CanvasZoomScale * 100.0):F0}%";

    [RelayCommand]
    private void ToggleInspector()
    {
        IsInspectorOpen = !IsInspectorOpen;
        if (!IsCanvasMaximized)
            _inspectorOpenBeforeMaximize = IsInspectorOpen;
    }

    [RelayCommand]
    private void ToggleCanvasMaximize()
    {
        if (!IsCanvasMaximized)
        {
            _inspectorOpenBeforeMaximize = IsInspectorOpen;
            IsCanvasMaximized = true;
            IsInspectorOpen = false;
        }
        else
        {
            IsCanvasMaximized = false;
            IsInspectorOpen = _inspectorOpenBeforeMaximize;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  当前文档领域模型
    // ══════════════════════════════════════════════════════════════

    [ObservableProperty]
    private EditDocument? _currentDocument;

    public bool HasDocument => CurrentDocument != null;
    public bool ShowEmptyState => !HasDocument;

    [ObservableProperty]
    private EditSessionState _sessionState = EditSessionState.Closed;

    [ObservableProperty]
    private bool _isOpeningMedia;

    [ObservableProperty]
    private bool _isPreviewLoading;

    public bool IsOriginalCoverAvailable =>
        CurrentDocument is { SourceProtocol: SourceProtocol.OppoLivePhoto, OriginalKeyPhoto.TimestampUs: >= 0 } &&
        CurrentDraft.ReplacedVideoPath == null && _cachedOriginalCoverFrameIndex >= 0;

    public string? ActivePlayableVideoPath => _activePlayableVideoPath;

    partial void OnCurrentDocumentChanged(EditDocument? value)
    {
        if (_disposed) return;
        if (IsExporting && !IsExportInProgress)
        {
            IsExporting = false;
            IsShowingSaveComplete = IsShowingSaveError = IsShowingSaveWarning = false;
            LastExportOutputDir = LastExportError = null;
            ExportProgressText = string.Empty;
        }
        _timelineCts?.Cancel();
        _timelineCts?.Dispose();
        _timelineCts = null;

        if (value != null && SessionState == EditSessionState.Loading)
        {
            NotifyAllDocumentPropertiesChanged();
            return;
        }

        _showingCover = false;
        var previousOriginal = _originalCoverThumbLease;
        _originalCoverThumbLease = null;
        OnPropertyChanged(nameof(OriginalCoverThumbnail));
        OnPropertyChanged(nameof(HasOriginalCoverThumbnail));
        previousOriginal?.Dispose();
        _selectedFrameSliceIndices.Clear();
        _primarySelectedSliceIndex = _anchorSelectedSliceIndex = -1;
        SyncDraftForDocument(value);
        ResetClipSelectionForNewDocument();
        IsFrameGridMode = value?.MediaKind == EditMediaKind.ImageSequence;
        _isLoopPlaybackEnabled = IsFrameGridMode || AppSettingsService.GetValue("IsLivePhotoLoopPlayback", true);
        OnPropertyChanged(nameof(IsLoopPlaybackEnabled));

        if (value != null && value.MediaKind == EditMediaKind.ImageSequence)
        {
            LoadTimelineForImageSequence(value);
        }
        else if (value != null && ((value.IsLivePhoto && value.PairState != EditPairState.MissingVideo) || value.MediaKind == EditMediaKind.Video))
        {
            _timelineCts = new CancellationTokenSource();
            _ = LoadTimelineForDocumentAsync(value, overrideVideoPath: null, _timelineCts.Token);
        }
        else
        {
            ResetTimelineCollections();
        }

        NotifyAllDocumentPropertiesChanged();
        StartDocumentDiagnostic(value);
        RefreshSlotThumbnails();

        if (value != null && SessionState == EditSessionState.Ready && value.MediaKind != EditMediaKind.Video &&
            string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
        {
            _showingCover = true;
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, value.PrimaryPath, ResetTransform: true));
            NotifyPreviewKind();
        }

        NotifyTimelineVisualChanged();
    }

    partial void OnSessionStateChanged(EditSessionState value)
    {
        if (_disposed) return;
        NotifyAllDocumentPropertiesChanged();
        RefreshAllDraftBindings();
        if (value == EditSessionState.Ready && CurrentDocument != null)
        {
            RefreshSlotThumbnails();
        }
    }

    private void NotifyAllDocumentPropertiesChanged()
    {
        RefreshPhotoInfo();
        OnPropertyChanged(nameof(CoverTimingDetail));
        OnPropertyChanged(nameof(OriginalCoverDetail));
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(IsOriginalCoverAvailable));
        OnPropertyChanged(nameof(IsSelectedFileVideo));
        OnPropertyChanged(nameof(IsImageSequenceDocument));
        OnPropertyChanged(nameof(HasOriginalMotion));
        OnPropertyChanged(nameof(ExtractOriginalLabel));
        OnPropertyChanged(nameof(ExportAssetsLabel));
        OnPropertyChanged(nameof(ReplaceNumberedLabel));
        OnPropertyChanged(nameof(IsSelectedLivePhoto));
        OnPropertyChanged(nameof(ShowCanvasFitModeOption));
        OnPropertyChanged(nameof(IsSelectedPairIncomplete));
        OnPropertyChanged(nameof(HasExplicitCoverImage));
        OnPropertyChanged(nameof(IsUsingVideoFrameAsCover));
        OnPropertyChanged(nameof(HasEffectiveCoverPhoto));
        OnPropertyChanged(nameof(HasEffectiveMotionVideo));
        OnPropertyChanged(nameof(HasEffectiveLivePhoto));
        OnPropertyChanged(nameof(IsComposingLivePhoto));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        OnPropertyChanged(nameof(IsExportMenuEnabled));
        OnPropertyChanged(nameof(IsPhotoRowVisible));
        OnPropertyChanged(nameof(IsVideoRowVisible));
        OnPropertyChanged(nameof(CanPlayLivePhoto));
        OnPropertyChanged(nameof(CanExportCurrentFrame));
        OnPropertyChanged(nameof(CanExportMultiFrame));
        OnPropertyChanged(nameof(PhotoFileName));
        OnPropertyChanged(nameof(FullPhotoFileName));
        OnPropertyChanged(nameof(ShortProtocolBadgeText));
        OnPropertyChanged(nameof(ProtocolMorphologyBadgeText));
        OnPropertyChanged(nameof(TotalFileSizeDisplay));
        OnPropertyChanged(nameof(PhotoResolutionDetail));
        OnPropertyChanged(nameof(PhotoPixelCountDetail));
        OnPropertyChanged(nameof(PhotoFormatAndSizeDetail));
        OnPropertyChanged(nameof(VideoResolutionAndCodecDetail));
        OnPropertyChanged(nameof(VideoTimingAndRateDetail));
        OnPropertyChanged(nameof(VideoSizeAndBitrateDetail));
        OnPropertyChanged(nameof(VideoAudioFormatDetail));
        OnPropertyChanged(nameof(MotionAudioTrackDetail));
        OnPropertyChanged(nameof(MotionDurationDetail));
        OnPropertyChanged(nameof(HasAudioTrack));
        OnPropertyChanged(nameof(HasNoAudioNotice));
        OnPropertyChanged(nameof(ContainerStructureDetail));
        OnPropertyChanged(nameof(PhotoInfoLine));
        OnPropertyChanged(nameof(VideoInfoLine));
        OnPropertyChanged(nameof(ProtocolLine));
        OnPropertyChanged(nameof(TimelineInfo));
        OnPropertyChanged(nameof(FpsDisplayText));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(FormattedTotalDuration));
        OnPropertyChanged(nameof(EditCaptureDateTimeSummaryText));
        OnPropertyChanged(nameof(HasCaptureDateTimeDraft));
    }

    // ══════════════════════════════════════════════════════════════
    //  文档信息派生属性（严格对齐 master EditViewModel）
    // ══════════════════════════════════════════════════════════════

    public bool IsSelectedFileVideo => CurrentDocument?.MediaKind == EditMediaKind.Video;
    public bool IsImageSequenceDocument => CurrentDocument?.MediaKind == EditMediaKind.ImageSequence && CurrentDraft.ReplacedVideoPath == null;
    public bool IsSelectedLivePhoto => CurrentDocument?.IsLivePhoto == true;
    public bool IsSelectedPairIncomplete => CurrentDocument?.PairState == EditPairState.MissingVideo;

    public bool HasExplicitCoverImage =>
        HasDocument && (!IsSelectedFileVideo || (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath)));

    public bool IsUsingVideoFrameAsCover =>
        HasDocument && IsSelectedFileVideo &&
        string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
        (CurrentDraft.SelectedCoverFrameIndex.HasValue || CurrentDraft.SelectedCoverTimestampUs.HasValue);

    public bool HasEffectiveCoverPhoto => HasExplicitCoverImage || IsUsingVideoFrameAsCover;

    public bool HasEffectiveMotionVideo =>
        HasDocument &&
        (IsSelectedFileVideo ||
         IsImageSequenceDocument ||
         (IsSelectedLivePhoto && !IsSelectedPairIncomplete) ||
         (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath)) ||
         CurrentDraft.VideoClips.Count > 0);

    public bool HasEffectiveLivePhoto => HasEffectiveCoverPhoto && HasEffectiveMotionVideo;
    public bool IsComposingLivePhoto => HasEffectiveLivePhoto && !IsSelectedLivePhoto;
    public bool CanUseVideoFrameAsCover => IsSelectedFileVideo && CanPickPicture;
    public bool IsExportMenuEnabled => HasDocument && (HasEffectiveLivePhoto || HasTimelineFrames || HasEffectiveCoverPhoto);
    public bool IsPhotoRowVisible => HasEffectiveCoverPhoto;
    public bool IsVideoRowVisible => HasEffectiveMotionVideo;
    public bool CanPlayLivePhoto => HasEffectiveMotionVideo;
    public bool CanExportCurrentFrame => !IsExportInProgress && HasDocument && (HasEffectiveLivePhoto || HasTimelineFrames || HasEffectiveCoverPhoto);
    public bool CanExportMultiFrame => !IsExportInProgress && HasEffectiveMotionVideo && HasTimelineFrames;

    public string PhotoFileName
    {
        get
        {
            if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath))
                return string.Empty;
            string fileName = Path.GetFileName(CurrentDocument.PrimaryPath);
            bool isDual = CurrentDocument.LivePhotoType == LivePhotoType.DualFile;
            string? vidExt = !string.IsNullOrEmpty(CurrentDocument.MotionPath)
                ? Path.GetExtension(CurrentDocument.MotionPath)
                : null;
            return isDual && !string.IsNullOrEmpty(vidExt)
                ? $"{fileName} + {vidExt.ToUpperInvariant()}"
                : fileName;
        }
    }

    public string FullPhotoFileName
    {
        get
        {
            if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath))
                return string.Empty;
            string fileName = Path.GetFileName(CurrentDocument.PrimaryPath);
            bool isDual = CurrentDocument.LivePhotoType == LivePhotoType.DualFile;
            string? vidName = !string.IsNullOrEmpty(CurrentDocument.MotionPath)
                ? Path.GetFileName(CurrentDocument.MotionPath)
                : null;
            return isDual && !string.IsNullOrEmpty(vidName)
                ? $"{fileName} + {vidName}"
                : fileName;
        }
    }

    public string ShortProtocolBadgeText
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;

            if (IsImageSequenceDocument)
                return GetLocalizedOrFallback("EditPage_ImageSequenceBadge", "多图序列");

            if (IsComposingLivePhoto)
                return GetLocalizedOrFallback("EditPage_ComposingLiveBadge", "实况合成中");

            if (IsSelectedFileVideo || !IsSelectedLivePhoto)
                return Path.GetExtension(CurrentDocument.PrimaryPath).TrimStart('.').ToUpperInvariant();

            string vendor = CurrentDocument.SourceProtocol switch
            {
                SourceProtocol.AppleLivePhoto => "Apple Live Photo",
                SourceProtocol.OppoLivePhoto => "OPPO Live Photo",
                SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile => "vivo Live Photo",
                SourceProtocol.SamsungMotionPhotoJpeg or SourceProtocol.SamsungMotionPhotoHeic => "Samsung Motion Photo",
                SourceProtocol.HuaweiMovingPhoto => "HUAWEI Moving Photo",
                SourceProtocol.HonorMovingPhoto => "HONOR Moving Photo",
                SourceProtocol.GoogleMicroVideoV1 => "Micro Video (V1)",
                SourceProtocol.GoogleMotionPhotoV2 => "Motion Photo (V2)",
                _ => "Live Photo"
            };

            string form = CurrentDocument.LivePhotoType == LivePhotoType.DualFile
                ? GetLocalizedOrFallback("EditPage_BadgeDualFile", "双文件")
                : GetLocalizedOrFallback("EditPage_BadgeSingleFile", "单文件");

            return $"{vendor} · {form}";
        }
    }

    public string ProtocolMorphologyBadgeText
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;
            if (IsComposingLivePhoto)
                return GetLocalizedOrFallback("EditPage_MorphologyComposed", "双轨合成");
            if (IsSelectedFileVideo)
                return GetLocalizedOrFallback("EditPage_MorphologyVideo", "独立视频");
            if (!IsSelectedLivePhoto)
                return GetLocalizedOrFallback("EditPage_MorphologyPhoto", "静态照片");
            return CurrentDocument.LivePhotoType == LivePhotoType.DualFile
                ? GetLocalizedOrFallback("EditPage_BadgeDualFile", "双文件")
                : GetLocalizedOrFallback("EditPage_BadgeSingleFile", "单文件");
        }
    }

    public string TotalFileSizeDisplay
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;
            long totalBytes = 0;
            try
            {
                if (File.Exists(CurrentDocument.PrimaryPath))
                    totalBytes += new FileInfo(CurrentDocument.PrimaryPath).Length;
                if (!string.IsNullOrEmpty(CurrentDocument.MotionPath) && File.Exists(CurrentDocument.MotionPath))
                    totalBytes += new FileInfo(CurrentDocument.MotionPath).Length;
                if (!string.IsNullOrEmpty(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath))
                    totalBytes += new FileInfo(CurrentDraft.ReplacedCoverPath).Length;
                if (!string.IsNullOrEmpty(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath))
                    totalBytes += new FileInfo(CurrentDraft.ReplacedVideoPath).Length;
            }
            catch { }
            return totalBytes > 0 ? FileSizeFormatter.Format(totalBytes) : string.Empty;
        }
    }

    private (uint Width, uint Height) EffectivePhotoDimensions =>
        !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) ? _infoReplacementSize :
        CurrentDraft.SelectedCoverFrameIndex.HasValue ? (_probedVideoWidth, _probedVideoHeight) :
            (CurrentDocument?.Width is > 0 and uint width ? width : _probedCoverWidth,
             CurrentDocument?.Height is > 0 and uint height ? height : _probedCoverHeight);

    public string PhotoResolutionDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || !HasEffectiveCoverPhoto)
                return string.Empty;
            var (w, h) = EffectivePhotoDimensions;
            if (w == 0 || h == 0)
                return ResourceService.GetString("EditPage_InfoUnknown");
            string ratio = FormatAspectRatio(w, h);
            return $"{w} × {h} · {ratio}";
        }
    }

    public string PhotoPixelCountDetail
    {
        get
        {
            var (width, height) = EffectivePhotoDimensions;
            double pixels = (double)width * height;
            return pixels > 0 ? LocalizationService.Instance.Format("EditPage_InfoPhotoPixels",
                pixels / 1_000_000d, pixels / 10_000d) : "";
        }
    }

    public string PhotoFormatAndSizeDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || !HasEffectiveCoverPhoto)
                return string.Empty;
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath))
            {
                string repExt = Path.GetExtension(CurrentDraft.ReplacedCoverPath).TrimStart('.').ToUpperInvariant();
                string repSize = "—";
                try { repSize = FileSizeFormatter.Format(new FileInfo(CurrentDraft.ReplacedCoverPath).Length); } catch { }
                return $"{repExt} · {repSize}";
            }
            if (CurrentDraft.SelectedCoverFrameIndex.HasValue || IsSelectedFileVideo)
                return GetLocalizedOrFallback("EditPage_VideoFrameCoverHint", "保存副本时从当前视频帧生成");
            string ext = Path.GetExtension(CurrentDocument.PrimaryPath).TrimStart('.').ToUpperInvariant();
            return $"{ext} · {GetPhotoSizeDisplay(CurrentDocument)}";
        }
    }

    public string VideoResolutionAndCodecDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                return string.Empty;
            var parts = new List<string>();
            uint vw = _replacedVideoFacts?.Width > 0
                ? _replacedVideoFacts.Width
                : (CurrentDocument.VideoWidth > 0
                    ? CurrentDocument.VideoWidth
                    : (_probedVideoWidth > 0 ? _probedVideoWidth : (IsSelectedFileVideo ? CurrentDocument.Width : 0)));
            uint vh = _replacedVideoFacts?.Height > 0
                ? _replacedVideoFacts.Height
                : (CurrentDocument.VideoHeight > 0
                    ? CurrentDocument.VideoHeight
                    : (_probedVideoHeight > 0 ? _probedVideoHeight : (IsSelectedFileVideo ? CurrentDocument.Height : 0)));
            if (vw > 0 && vh > 0) parts.Add($"{vw} × {vh}");
            var codec = _replacedVideoFacts != null ? _replacedVideoFacts.Codec : CurrentDocument.VideoCodec;
            if (codec != VideoCodec.Unknown)
                parts.Add(codec switch { VideoCodec.H264 => "H.264", VideoCodec.Hevc => "H.265", _ => codec.ToString() });
            var container = _replacedVideoFacts != null ? _replacedVideoFacts.Container : CurrentDocument.VideoContainer;
            if (container != VideoContainer.Unknown)
                parts.Add(container.ToString().ToUpperInvariant());
            return parts.Count > 0 ? string.Join(" · ", parts) : "—";
        }
    }

    public string VideoTimingAndRateDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                return string.Empty;
            var parts = new List<string>();
            double fps = EffectiveVideoFps;
            if (fps > 0) parts.Add($"{fps:0.##} fps");
            int frameCount = TimelineFrames.Count > 0 ? TimelineFrames.Count : CurrentDocument.TotalFrames;
            if (frameCount > 0)
            {
                string fmt = GetLocalizedOrFallback("EditPage_FramesCountFmt", "{0} 帧");
                parts.Add(string.Format(fmt, frameCount));
            }
            return parts.Count > 0 ? string.Join(" · ", parts) : "—";
        }
    }

    public string VideoSizeAndBitrateDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                return string.Empty;
            long bytes = ResolveMotionVideoByteLength(CurrentDocument);
            if (bytes <= 0) return "—";
            string sizeText = FileSizeFormatter.Format(bytes);
            double dur = EffectiveVideoDurationSeconds;
            if (dur > 0.05)
                return $"{sizeText} · {(bytes * 8.0) / dur / 1_000_000.0:F1} Mbps";
            return sizeText;
        }
    }

    public string VideoAudioFormatDetail => EffectiveEditorVideoMetadata?.AudioFormats ?? "";

    public bool HasAudioTrack =>
        !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath)
            ? (_replacedVideoFacts?.HasAudio == true)
            : (CurrentDocument?.HasAudio == true || _probedHasAudio);

    public bool HasNoAudioNotice => HasDocument && IsVideoRowVisible && !HasAudioTrack;

    public string ContainerStructureDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;
            if (CurrentDocument.LivePhotoType == LivePhotoType.DualFile)
            {
                return CurrentDocument.IsPairComplete
                    ? GetLocalizedOrFallback("EditPage_ContainerDualComplete", "双文件配对完整")
                    : GetLocalizedOrFallback("EditPage_ContainerDualMissing", "缺失配对视频");
            }
            return CurrentDocument.HasEmbeddedMotionVideo
                ? ResourceService.GetString("EditPage_PairingSingleEmbedded")
                : string.Empty;
        }
    }

    public string PhotoInfoLine
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || IsSelectedFileVideo)
                return string.Empty;
            string resolution = CurrentDocument.Width > 0 && CurrentDocument.Height > 0
                ? $"{CurrentDocument.Width} × {CurrentDocument.Height}"
                : string.Empty;
            string ext = Path.GetExtension(CurrentDocument.PrimaryPath).TrimStart('.').ToUpperInvariant();
            string size = GetPhotoSizeDisplay(CurrentDocument);
            return string.IsNullOrEmpty(resolution) ? $"{size} · {ext}" : $"{resolution} · {size} · {ext}";
        }
    }

    public string VideoInfoLine
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || !IsVideoRowVisible)
                return string.Empty;
            var parts = new List<string>();
            uint vw = _replacedVideoFacts?.Width > 0
                ? _replacedVideoFacts.Width
                : (CurrentDocument.VideoWidth > 0
                    ? CurrentDocument.VideoWidth
                    : (_probedVideoWidth > 0 ? _probedVideoWidth : (IsSelectedFileVideo ? CurrentDocument.Width : 0)));
            uint vh = _replacedVideoFacts?.Height > 0
                ? _replacedVideoFacts.Height
                : (CurrentDocument.VideoHeight > 0
                    ? CurrentDocument.VideoHeight
                    : (_probedVideoHeight > 0 ? _probedVideoHeight : (IsSelectedFileVideo ? CurrentDocument.Height : 0)));
            if (vw > 0 && vh > 0) parts.Add($"{vw} × {vh}");
            long bytes = ResolveMotionVideoByteLength(CurrentDocument);
            if (bytes > 0) parts.Add(FileSizeFormatter.Format(bytes));
            var codec = _replacedVideoFacts != null ? _replacedVideoFacts.Codec : CurrentDocument.VideoCodec;
            if (codec != VideoCodec.Unknown)
                parts.Add(codec switch { VideoCodec.H264 => "H.264", VideoCodec.Hevc => "H.265", _ => codec.ToString() });
            double dur = EffectiveVideoDurationSeconds;
            if (!ShowPlaybackRate && dur > 0) parts.Add($"{dur:F2}s");
            return string.Join(" · ", parts);
        }
    }

    public string ProtocolLine =>
        CurrentDocument != null && SessionState == EditSessionState.Ready
            ? (IsImageSequenceDocument
                ? GetLocalizedOrFallback("EditPage_ProtocolImageSequenceLine", "多图序列（可保存为任意实况协议或导出 GIF）")
                : (IsComposingLivePhoto
                    ? GetLocalizedOrFallback("EditPage_ProtocolComposedLine", "待合成实况照片（可自由选择输出协议）")
                    : (IsSelectedFileVideo
                        ? GetLocalizedOrFallback("EditPage_ProtocolStandaloneVideo", "独立视频（补充封面或选帧可制作实况）")
                        : GetRebuiltProtocolName(CurrentDocument.SourceProtocol))))
            : string.Empty;

    private double EffectiveVideoDurationSeconds =>
        _replacedVideoFacts is { DurationSeconds: > 0 } rf
            ? rf.DurationSeconds
            : (_probedDurationUs > 0 ? _probedDurationUs / 1_000_000.0 : (CurrentDocument?.DurationSeconds ?? 0.0));

    private double EffectiveVideoFps =>
        _replacedVideoFacts is { Fps: > 0 } rf
            ? rf.Fps
            : (_probedFps > 0 ? _probedFps : (CurrentDocument?.FrameRate ?? 0.0));

    public string TimelineInfo =>
        CurrentDocument != null && SessionState == EditSessionState.Ready && EffectiveVideoDurationSeconds > 0
            ? $"{EffectiveVideoDurationSeconds:F2}s"
            : string.Empty;

    public string FpsDisplayText =>
        CurrentDocument != null && SessionState == EditSessionState.Ready && EffectiveVideoFps > 0
            ? $"{EffectiveVideoFps:F0} fps"
            : string.Empty;

    public string FormattedCurrentTimecode
    {
        get
        {
            double sec = IsTimelinePlaying
                ? PlaybackCurrentSeconds
                : (EffectiveTimelineDurationUs > 0
                    ? Math.Max(0L, _playheadEffectiveUs) / 1_000_000.0
                    : (_playheadFrameIndex >= 0 ? Math.Max(0L, _playheadTimestampUs) / 1_000_000.0 : 0.0));
            return FormatTabularSeconds(sec);
        }
    }

    public string FormattedTotalDuration
    {
        get
        {
            long effUs = EffectiveTimelineDurationUs;
            double totalSec = effUs > 0
                ? effUs / 1_000_000.0
                : EffectiveVideoDurationSeconds;
            return FormatTabularSeconds(totalSec);
        }
    }

    public static string FormatTabularSeconds(double totalSeconds)
    {
        if (!double.IsFinite(totalSeconds) || totalSeconds < 0)
            totalSeconds = 0;
        int mins = (int)(totalSeconds / 60.0);
        double secs = totalSeconds - (mins * 60.0);
        return $"{mins:D2}:{secs:00.00}";
    }

    [ObservableProperty] private string _currentFramePositionText = string.Empty;

    // ══════════════════════════════════════════════════════════════
    //  时间轴状态与选帧导航
    // ══════════════════════════════════════════════════════════════

    private long _probedDurationUs;
    private double _probedFps;
    private bool _probedHasAudio;
    private int _probedVideoRotation;
    private uint _probedVideoWidth;
    private uint _probedVideoHeight;
    private uint _probedCoverWidth;
    private uint _probedCoverHeight;

    private int _playheadFrameIndex = -1;
    private long _playheadTimestampUs;
    private readonly HashSet<int> _selectedFrameIndices = new();
    private int _primarySelectedFrameIndex = -1;
    private int _selectionAnchorFrameIndex = -1;
    private TimelineAudioRange _selectedAudioRange = TimelineAudioRange.Empty;
    private long[] _cachedFrameStartUs = Array.Empty<long>();
    private int _cachedCurrentCoverFrameIndex = -1;
    private int _cachedOriginalCoverFrameIndex = -1;
    private bool _cachedHasOriginalPhotoFrame;

    public int PlayheadFrameIndex => _playheadFrameIndex;
    public long PlayheadTimestampUs => _playheadTimestampUs;
    public IReadOnlySet<int> SelectedFrameIndices => _selectedFrameIndices;
    public int PrimarySelectedFrameIndex => _primarySelectedFrameIndex;
    public int SelectionAnchorFrameIndex => _selectionAnchorFrameIndex;
    public TimelineAudioRange SelectedAudioRange => _selectedAudioRange;
    public bool HasSelectedAudioRange => !_selectedAudioRange.IsEmpty;

    public bool HasExplicitFrameSelection =>
        _selectedFrameIndices.Count > 0 &&
        _primarySelectedFrameIndex >= 0 &&
        _primarySelectedFrameIndex < TimelineFrames.Count;

    public bool HasAnyExplicitTimelineSelection => HasExplicitFrameSelection || HasSelectedAudioRange;

    public int SelectedFrameCount => _selectedFrameIndices.Count;
    public bool IsMultiFrameSelection => _selectedFrameIndices.Count > 1;

    public TimelineFrame? PlayheadTimelineFrame =>
        _playheadFrameIndex >= 0 && _playheadFrameIndex < TimelineFrames.Count
            ? TimelineFrames[_playheadFrameIndex]
            : null;

    public TimelineFrame? PrimarySelectedTimelineFrame =>
        HasExplicitFrameSelection
            ? TimelineFrames[_primarySelectedFrameIndex]
            : null;

    public double EffectiveVideoAspectRatio
    {
        get
        {
            uint vw = _replacedVideoFacts?.Width > 0
                ? _replacedVideoFacts.Width
                : (_probedVideoWidth > 0
                    ? _probedVideoWidth
                    : (CurrentDocument?.VideoWidth > 0 ? CurrentDocument.VideoWidth : (CurrentDocument?.Width ?? 0)));
            uint vh = _replacedVideoFacts?.Height > 0
                ? _replacedVideoFacts.Height
                : (_probedVideoHeight > 0
                    ? _probedVideoHeight
                    : (CurrentDocument?.VideoHeight > 0 ? CurrentDocument.VideoHeight : (CurrentDocument?.Height ?? 0)));
            if (vw > 0 && vh > 0)
                return Math.Clamp((double)vw / vh, 0.5, 2.4);
            return 4.0 / 3.0;
        }
    }

    public long[] GetCachedTimelineFrameStartUs() => _cachedFrameStartUs;

    /// <summary>切页返回 EditPage 时重新推送当前播放头所在画布帧，避免离树释放后出现空白画布。</summary>
    public void RefreshCurrentCanvasPreview()
    {
        if (!HasDocument || IsTimelinePlaying)
            return;
        if ((_showingCover || !HasTimelineFrames) && HasEffectiveCoverPhoto) PreviewCover();
        else if (HasTimelineFrames) ShowPlayheadFrame();
    }

    [ObservableProperty] private TimelineState _timelineState = TimelineState.NotLoaded;
    [ObservableProperty] private bool _hasTimelineFrames;
    [ObservableProperty] private bool _isTimelineLoading;
    [ObservableProperty] private TimelineFrame? _selectedTimelineFrame;

    public bool HasSelectedTimelineFrame => SelectedTimelineFrame != null;
    public bool HasOriginalPhotoFrame => _cachedHasOriginalPhotoFrame;
    public bool IsGoToOriginalPhotoEnabled => HasOriginalPhotoFrame && HasTimelineFrames;

    public bool CanNavigatePreviousFrame
    {
        get
        {
            var slices = CurrentTimelineProjection.ComputeEffectiveFrameSlices(
                GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
            if (slices.Count <= 1) return false;
            int curSliceIdx = FindCurrentEffectiveSliceIndex(slices);
            return curSliceIdx > 0;
        }
    }

    public bool CanNavigateNextFrame
    {
        get
        {
            var slices = CurrentTimelineProjection.ComputeEffectiveFrameSlices(
                GetCachedTimelineFrameStartUs(), TotalDurationUs, EffectiveTimelineFps);
            if (slices.Count <= 1) return false;
            int curSliceIdx = FindCurrentEffectiveSliceIndex(slices);
            return curSliceIdx >= 0 && curSliceIdx < slices.Count - 1;
        }
    }

    private int FindCurrentEffectiveSliceIndex(
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> slices)
    {
        if (slices.Count == 0) return -1;
        for (int i = 0; i < slices.Count; i++)
        {
            if (_playheadEffectiveUs < slices[i].TimelineEndUs || i == slices.Count - 1)
                return i;
        }
        return slices.Count - 1;
    }

    partial void OnHasTimelineFramesChanged(bool value)
    {
        NotifyPreviewKind();
        OnPropertyChanged(nameof(CanExportMultiFrame));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        NotifyTimelineVisualChanged();
    }

    partial void OnSelectedTimelineFrameChanged(TimelineFrame? value)
    {
        RefreshSelectionAndPlayheadBindings();
    }

    private void UpdateFramePositionSummaryText()
    {
        int total = TimelineFrames.Count;
        if (total <= 0)
        {
            CurrentFramePositionText = string.Empty;
            return;
        }

        var ph = PlayheadTimelineFrame;
        string playheadPart;
        if (ph == null)
        {
            playheadPart = $"#1 / {total}";
        }
        else if (ph.IsOriginalPhoto)
        {
            playheadPart = ResourceService.Format("EditPage_TimelineFrameOriginalPhoto", total);
        }
        else if (IsPlayheadOnEffectiveCover && _selectedFrameIndices.Count == 0)
        {
            playheadPart = ResourceService.Format("EditPage_TimelineFrameKeyPhoto", total);
        }
        else
        {
            playheadPart = $"#{ph.FrameIndex + 1} / {total}";
        }

        if (HasSelectedAudioRange)
        {
            double sSec = _selectedAudioRange.StartUs / 1_000_000.0;
            double eSec = _selectedAudioRange.EndUs / 1_000_000.0;
            bool isZh = LocalizationService.Instance.IsChineseUi;
            string prefix = isZh ? "音频" : "Audio";
            CurrentFramePositionText = $"#{Math.Max(1, (ph?.FrameIndex ?? 0) + 1)}/{total} · {prefix} {sSec:F2}s–{eSec:F2}s";
            return;
        }

        if (_selectedFrameIndices.Count > 1)
        {
            string selCountFmt = GetLocalizedOrFallback("EditPage_TimelineSelectionSuffixMultiFmt", " · 已选 {0} 帧");
            CurrentFramePositionText = playheadPart + string.Format(selCountFmt, _selectedFrameIndices.Count);
            return;
        }

        if (_selectedFrameIndices.Count == 1 && PrimarySelectedTimelineFrame is { } singleSel)
        {
            string selSingleFmt = GetLocalizedOrFallback("EditPage_TimelineSelectionSuffixSingleFmt", " · 已选 #{0}");
            CurrentFramePositionText = $"#{Math.Max(1, (ph?.FrameIndex ?? 0) + 1)}/{total}" + string.Format(selSingleFmt, singleSel.FrameIndex + 1);
            return;
        }

        CurrentFramePositionText = playheadPart;
    }

    private void SetSelectedFrameIndicesDiff(IReadOnlyCollection<int>? desiredIndices)
    {
        if (desiredIndices == null || desiredIndices.Count == 0)
        {
            if (_selectedFrameIndices.Count == 0)
                return;
            foreach (int oldIdx in _selectedFrameIndices)
            {
                if (oldIdx >= 0 && oldIdx < TimelineFrames.Count)
                    TimelineFrames[oldIdx].IsSelected = false;
            }
            _selectedFrameIndices.Clear();
            return;
        }

        var nextSet = desiredIndices as HashSet<int> ?? new HashSet<int>(desiredIndices);
        var toRemove = new List<int>();
        foreach (int oldIdx in _selectedFrameIndices)
        {
            if (!nextSet.Contains(oldIdx))
            {
                toRemove.Add(oldIdx);
                if (oldIdx >= 0 && oldIdx < TimelineFrames.Count)
                    TimelineFrames[oldIdx].IsSelected = false;
            }
        }
        foreach (int rem in toRemove)
            _selectedFrameIndices.Remove(rem);

        foreach (int addIdx in nextSet)
        {
            if (addIdx >= 0 && addIdx < TimelineFrames.Count && _selectedFrameIndices.Add(addIdx))
                TimelineFrames[addIdx].IsSelected = true;
        }
    }

    /// <summary>同步操作目标引用与 UI 绑定；仅当 emitPlayheadPreview == true（即时间指针 Playhead 发生移动）时才驱动中央主舞台更新！</summary>
    private void SyncStateAfterPlayheadOrSelectionChange(
        bool emitPlayheadPreview,
        bool requestScrollToTarget = false,
        TimelineFrame? scrollTargetOverride = null)
    {
        TimelineFrame? effectiveActionTarget = PrimarySelectedTimelineFrame ?? PlayheadTimelineFrame;
        if (!ReferenceEquals(SelectedTimelineFrame, effectiveActionTarget))
        {
            SelectedTimelineFrame = effectiveActionTarget;
        }
        else
        {
            RefreshSelectionAndPlayheadBindings();
        }

        UpdateFramePositionSummaryText();

        if (requestScrollToTarget)
        {
            var scrollTarget = scrollTargetOverride ?? PlayheadTimelineFrame ?? effectiveActionTarget;
            if (scrollTarget != null)
                RequestScrollToFrame?.Invoke(scrollTarget);
        }

        if (emitPlayheadPreview && !IsTimelinePlaying && PlayheadTimelineFrame is { } playheadFrame)
        {
            _showingCover = false;
            NotifyPreviewKind();
            EmitCanvasPreviewForFrame(playheadFrame);
        }

        NotifyTimelineVisualChanged();
    }

    /// <summary>移动时间轴指针（Playhead）：驱动中央主舞台预览与时间码；保留多帧/音频批量选区，自动清理陈旧单帧选中以防“设封面/删帧”打偏。</summary>
    public void ScrubPlayheadToFrame(int frameIndex, long targetTimeUs = -1L, bool requestScroll = false)
    {
        if (TimelineFrames.Count == 0) return;
        int clamped = Math.Clamp(frameIndex, 0, TimelineFrames.Count - 1);
        var frame = TimelineFrames[clamped];

        if (_selectedFrameIndices.Count == 1)
        {
            SetSelectedFrameIndicesDiff(null);
            _primarySelectedFrameIndex = -1;
        }

        _playheadFrameIndex = clamped;
        _playheadTimestampUs = targetTimeUs >= 0 ? Math.Clamp(targetTimeUs, 0L, Math.Max(0L, TotalDurationUs)) : frame.TimestampUs;
        if (!HasExplicitFrameSelection)
            _selectionAnchorFrameIndex = clamped;

        SyncStateAfterPlayheadOrSelectionChange(
            emitPlayheadPreview: true,
            requestScrollToTarget: requestScroll,
            scrollTargetOverride: frame);
    }

    /// <summary>音频声波轨连续微秒选区：自动收起视频帧选区，播放头与中央画面保持不动。</summary>
    public void SelectTimelineAudioRange(TimelineAudioRange range)
    {
        if (range.IsEmpty)
        {
            ClearAudioSelection();
            return;
        }

        long maxUs = Math.Max(DesktopTimelineMath.MinValidAudioRangeSpanUs, TotalDurationUs);
        long s = Math.Clamp(range.StartUs, 0L, maxUs);
        long e = Math.Clamp(range.EndUs, s, maxUs);
        if (e - s < DesktopTimelineMath.MinValidAudioRangeSpanUs)
            return;

        if (_selectedFrameIndices.Count > 0)
        {
            SetSelectedFrameIndicesDiff(null);
            _primarySelectedFrameIndex = -1;
        }

        _selectedAudioRange = new TimelineAudioRange(s, e);
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: false, requestScrollToTarget: false);
    }

    public void ClearAudioSelection()
    {
        if (_selectedAudioRange.IsEmpty)
            return;
        _selectedAudioRange = TimelineAudioRange.Empty;
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: false, requestScrollToTarget: false);
    }

    /// <summary>胶片轨单击：仅选择目标帧供操作（删帧/设封面/插帧/导出），绝不移动播放头、绝不改变中央主画面、绝不打断播放！</summary>
    public void SelectSingleTimelineFrame(int frameIndex, bool requestScroll = false)
    {
        if (frameIndex < 0 || frameIndex >= TimelineFrames.Count) return;
        _selectedAudioRange = TimelineAudioRange.Empty;
        SetSelectedFrameIndicesDiff([frameIndex]);
        _primarySelectedFrameIndex = frameIndex;
        _selectionAnchorFrameIndex = frameIndex;
        SyncStateAfterPlayheadOrSelectionChange(
            emitPlayheadPreview: false,
            requestScrollToTarget: requestScroll,
            scrollTargetOverride: TimelineFrames[frameIndex]);
    }

    /// <summary>Ctrl+单击：切换目标帧的多选状态，绝不移动播放头或改变中央主画面。</summary>
    public void ToggleTimelineFrameSelection(int frameIndex)
    {
        if (frameIndex < 0 || frameIndex >= TimelineFrames.Count) return;
        _selectedAudioRange = TimelineAudioRange.Empty;
        var next = new HashSet<int>(_selectedFrameIndices);
        if (!next.Remove(frameIndex))
        {
            next.Add(frameIndex);
            _primarySelectedFrameIndex = frameIndex;
            _selectionAnchorFrameIndex = frameIndex;
        }
        else if (next.Count > 0)
        {
            if (_primarySelectedFrameIndex == frameIndex)
                _primarySelectedFrameIndex = next.Max();
        }
        else
        {
            _primarySelectedFrameIndex = -1;
        }

        SetSelectedFrameIndicesDiff(next);
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: false, requestScrollToTarget: false);
    }

    /// <summary>Shift+单击或胶片框选拖拽：连续区间多选，绝不移动播放头或改变中央主画面。</summary>
    public void SelectTimelineFrameRange(int anchorIndex, int currentIndex, bool requestScroll = false)
    {
        if (TimelineFrames.Count == 0) return;
        _selectedAudioRange = TimelineAudioRange.Empty;
        int fallbackAnchor = _selectionAnchorFrameIndex >= 0
            ? _selectionAnchorFrameIndex
            : (_primarySelectedFrameIndex >= 0 ? _primarySelectedFrameIndex : Math.Max(0, _playheadFrameIndex));
        int resolvedAnchor = Math.Clamp(anchorIndex >= 0 ? anchorIndex : fallbackAnchor, 0, TimelineFrames.Count - 1);
        int resolvedCurrent = Math.Clamp(currentIndex, 0, TimelineFrames.Count - 1);

        int lo = Math.Min(resolvedAnchor, resolvedCurrent);
        int hi = Math.Max(resolvedAnchor, resolvedCurrent);
        var next = new HashSet<int>(hi - lo + 1);
        for (int i = lo; i <= hi; i++)
            next.Add(i);

        SetSelectedFrameIndicesDiff(next);
        _selectionAnchorFrameIndex = resolvedAnchor;
        _primarySelectedFrameIndex = resolvedCurrent;
        SyncStateAfterPlayheadOrSelectionChange(
            emitPlayheadPreview: false,
            requestScrollToTarget: requestScroll,
            scrollTargetOverride: TimelineFrames[resolvedCurrent]);
    }

    /// <summary>Ctrl+A：全选有效裁剪区间内的所有帧，绝不移动播放头或改变中央主画面。</summary>
    [RelayCommand]
    public void SelectAllActiveTimelineFrames()
    {
        if (TimelineFrames.Count == 0) return;
        _selectedAudioRange = TimelineAudioRange.Empty;
        var next = new HashSet<int>();
        int first = -1;
        int last = -1;
        for (int i = 0; i < TimelineFrames.Count; i++)
        {
            if (!TimelineFrames[i].IsTrimmedOut)
            {
                next.Add(i);
                if (first < 0) first = i;
                last = i;
            }
        }
        if (next.Count == 0)
        {
            for (int i = 0; i < TimelineFrames.Count; i++)
                next.Add(i);
            first = 0;
            last = TimelineFrames.Count - 1;
        }

        SetSelectedFrameIndicesDiff(next);
        _selectionAnchorFrameIndex = first;
        _primarySelectedFrameIndex = last;
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: false, requestScrollToTarget: false);
    }

    /// <summary>Esc / 顶栏关闭小叉：清除显式帧选择或音频连续选区（播放头与中央主画面全程保持不动）。</summary>
    [RelayCommand]
    public void ClearExplicitFrameSelection()
    {
        if (!HasExplicitFrameSelection && _selectedFrameIndices.Count == 0 && _selectedAudioRange.IsEmpty)
            return;
        _selectedAudioRange = TimelineAudioRange.Empty;
        SetSelectedFrameIndicesDiff(null);
        _primarySelectedFrameIndex = -1;
        _selectionAnchorFrameIndex = Math.Max(0, _playheadFrameIndex);
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: false, requestScrollToTarget: false);
    }

    /// <summary>双击胶片帧或右键“对齐播放头到此帧”：显式将播放头（Playhead）移至指定帧并更新主画面。</summary>
    [RelayCommand]
    public void AlignPlayheadToFrame(TimelineFrame? frame = null)
    {
        var target = frame ?? SelectedTimelineFrame;
        if (target == null || TimelineFrames.Count == 0) return;
        int idx = Math.Clamp(target.FrameIndex, 0, TimelineFrames.Count - 1);
        _playheadFrameIndex = idx;
        _playheadTimestampUs = TimelineFrames[idx].TimestampUs;
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: true, requestScrollToTarget: false);
    }

    public void AlignPlayheadToFrameIndex(int frameIndex)
    {
        if (frameIndex < 0 || frameIndex >= TimelineFrames.Count) return;
        AlignPlayheadToFrame(TimelineFrames[frameIndex]);
    }

    /// <summary>按步移动播放头（方向键 / 播控栏逐帧按钮 / Alt+方向键），完整保留当前帧多选集合。</summary>
    public void StepPlayheadOnly(int delta)
    {
        if (TimelineFrames.Count == 0 || delta == 0) return;
        int baseIdx = _playheadFrameIndex >= 0 ? _playheadFrameIndex : 0;
        int nextIdx = Math.Clamp(baseIdx + delta, 0, TimelineFrames.Count - 1);
        if (nextIdx == _playheadFrameIndex && _playheadTimestampUs == TimelineFrames[nextIdx].TimestampUs)
            return;
        _playheadFrameIndex = nextIdx;
        _playheadTimestampUs = TimelineFrames[nextIdx].TimestampUs;
        if (!HasExplicitFrameSelection)
            _selectionAnchorFrameIndex = nextIdx;
        SyncStateAfterPlayheadOrSelectionChange(
            emitPlayheadPreview: true,
            requestScrollToTarget: true,
            scrollTargetOverride: TimelineFrames[nextIdx]);
    }

    /// <summary>Shift+Left/Right：按步扩展连续多选区间（不移动播放头）。</summary>
    public void ExtendFrameSelectionByStep(int delta)
    {
        if (TimelineFrames.Count == 0 || delta == 0) return;
        int anchor = HasExplicitFrameSelection
            ? (_selectionAnchorFrameIndex >= 0 ? _selectionAnchorFrameIndex : _primarySelectedFrameIndex)
            : Math.Clamp(_playheadFrameIndex, 0, TimelineFrames.Count - 1);
        int current = HasExplicitFrameSelection
            ? _primarySelectedFrameIndex
            : anchor;
        int nextCurrent = Math.Clamp(current + delta, 0, TimelineFrames.Count - 1);
        SelectTimelineFrameRange(anchor, nextCurrent, requestScroll: true);
    }

    public void NavigateToFirstFrame()
    {
        if (TimelineFrames.Count == 0) return;
        ScrubPlayheadToFrame(0, requestScroll: true);
    }

    public void NavigateToLastFrame()
    {
        if (TimelineFrames.Count == 0) return;
        ScrubPlayheadToFrame(TimelineFrames.Count - 1, requestScroll: true);
    }

    public void SelectTimelineFrameProgrammatically(TimelineFrame frame)
    {
        if (frame == null || TimelineFrames.Count == 0) return;
        int idx = Math.Clamp(frame.FrameIndex, 0, TimelineFrames.Count - 1);
        _playheadFrameIndex = idx;
        _playheadTimestampUs = TimelineFrames[idx].TimestampUs;
        SetSelectedFrameIndicesDiff(null);
        _primarySelectedFrameIndex = -1;
        _selectionAnchorFrameIndex = idx;

        EnsureProjectionUpToDate();
        var proj = CurrentTimelineProjection;
        long[] pts = GetCachedTimelineFrameStartUs();
        double fps = EffectiveTimelineFps;
        var coverMap = proj.MapSourceFrameToTimeline(idx, pts, TotalDurationUs, CurrentDraft.SelectedCoverClipId);
        long targetEffUs = coverMap.HasValue ? coverMap.Value.TimelineUs : 0L;
        if (proj.TrySnapEffectiveUsToFrameSpan(targetEffUs, pts, TotalDurationUs, fps, out long fStart, out long fEnd, out _))
        {
            _playheadEffectiveUs = fStart;
            _playheadEffectiveFrameEndUs = fEnd;
        }
        else
        {
            long maxUs = Math.Max(0L, proj.EffectiveVideoDurationUs > 0L ? proj.EffectiveVideoDurationUs : TotalDurationUs);
            _playheadEffectiveUs = Math.Clamp(targetEffUs, 0L, maxUs);
            long stepUs = Math.Max(16_667L, (long)Math.Round(1_000_000.0 / fps));
            _playheadEffectiveFrameEndUs = Math.Min(maxUs, _playheadEffectiveUs + stepUs);
        }

        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        OnPropertyChanged(nameof(PlayheadEffectiveFrameEndUs));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(CanSplitAtPlayhead));
        OnPropertyChanged(nameof(CanTrimClipStartToPlayhead));
        OnPropertyChanged(nameof(CanTrimClipEndToPlayhead));
        OnPropertyChanged(nameof(CanNavigatePreviousFrame));
        OnPropertyChanged(nameof(CanNavigateNextFrame));
        NotifyTimelineTelemetryChanged();

        SyncStateAfterPlayheadOrSelectionChange(
            emitPlayheadPreview: true,
            requestScrollToTarget: true,
            scrollTargetOverride: TimelineFrames[idx]);
    }

    public void SelectTimelineFrameInteractively(TimelineFrame frame)
    {
        if (frame == null) return;
        SelectSingleTimelineFrame(frame.FrameIndex, requestScroll: false);
    }

    public void SelectTimelineFrameByIndex(int index, bool interactive = true)
    {
        if (index < 0 || index >= TimelineFrames.Count) return;
        if (interactive) SelectSingleTimelineFrame(index, requestScroll: false);
        else SelectTimelineFrameProgrammatically(TimelineFrames[index]);
    }

    [RelayCommand]
    public void NavigatePreviousFrame()
    {
        if (!CanNavigatePreviousFrame) return;
        if (_selectedFrameIndices.Count == 1)
        {
            SetSelectedFrameIndicesDiff(null);
            _primarySelectedFrameIndex = -1;
        }
        StepEffectiveFrame(-1);
    }

    [RelayCommand]
    public void NavigateNextFrame()
    {
        if (!CanNavigateNextFrame) return;
        if (_selectedFrameIndices.Count == 1)
        {
            SetSelectedFrameIndicesDiff(null);
            _primarySelectedFrameIndex = -1;
        }
        StepEffectiveFrame(1);
    }

    [RelayCommand]
    public void GoToKeyPhoto()
    {
        if (GetEffectiveCoverMapping() is { } covMap)
        {
            SeekEffectiveTimelineUs(covMap.TimelineUs, emitPreview: true, snapToFrameBoundary: true);
            if (IsFrameGridMode)
                EnsurePlayheadSliceSelected();
            RequestScrollToPlayhead?.Invoke();
            return;
        }
    }

    [RelayCommand]
    public void GoToOriginalPhoto()
    {
        if (CurrentTimelineProjection.MapSourceFrameToTimeline(OriginalCoverFrameIndex,
            GetCachedTimelineFrameStartUs(), TotalDurationUs) is not { } target) return;
        StopPlaybackRequested?.Invoke();
        SeekEffectiveTimelineUs(target.TimelineUs);
        RequestScrollToPlayhead?.Invoke();
    }

    internal void NotifyTimelineVisualChanged() => TimelineVisualStateChanged?.Invoke();

    private void RequestCanvasPreview(CanvasPreviewRequest request) =>
        CanvasPreviewRequested?.Invoke(request);

    public bool IsFrameRenderedViaVideoMonitor(TimelineFrame? frame)
    {
        if (frame == null || _showingCover || PlayheadPicture is { } picture &&
            CurrentTimelineProjection.VideoClips[picture.ClipIndex].Clip.DisplayImagePath != null) return false;
        if (IsComparingOriginalCover && CurrentDocument != null && !IsSelectedFileVideo && File.Exists(CurrentDocument.PrimaryPath))
            return false;
        if (CurrentDraft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out string? extPath) &&
            !string.IsNullOrWhiteSpace(extPath) && File.Exists(extPath))
            return false;
        return true;
    }

    public void EmitCanvasPreviewForFrame(TimelineFrame frame)
    {
        if (IsComparingOriginalCover && CurrentDocument != null && !IsSelectedFileVideo && File.Exists(CurrentDocument.PrimaryPath))
        {
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDocument.PrimaryPath, ResetTransform: false));
            return;
        }

        if (CurrentDraft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out string? extPath) &&
            !string.IsNullOrWhiteSpace(extPath) && File.Exists(extPath))
        {
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, extPath, frame.FrameIndex, ResetTransform: false));
            return;
        }

        RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.VideoFrameIndex, null, frame.FrameIndex, ResetTransform: false));
    }

    private void ResetTimelineCollections()
    {
        _coverFrameThumbnail?.Dispose();
        _coverFrameThumbnail = null;
        _frameCache.ResetSession();
        _activePlayableVideoPath = null;
        _probedDurationUs = 0;
        _probedFps = 0;
        _playheadFrameIndex = -1;
        _playheadTimestampUs = 0;
        _selectedFrameIndices.Clear();
        _primarySelectedFrameIndex = -1;
        _selectionAnchorFrameIndex = -1;
        _selectedAudioRange = TimelineAudioRange.Empty;
        _cachedFrameStartUs = Array.Empty<long>();
        _sourceCoverIndex = -1;
        _cachedCurrentCoverFrameIndex = -1;
        _cachedOriginalCoverFrameIndex = -1;
        _cachedHasOriginalPhotoFrame = false;

        _suppressTimelineCollectionNotifications = true;
        try
        {
            TimelineFrames.Clear();
        }
        finally
        {
            _suppressTimelineCollectionNotifications = false;
        }

        HasTimelineFrames = false;
        TimelineState = TimelineState.NotLoaded;
        IsTimelineLoading = false;
        SelectedTimelineFrame = null;
        CurrentFramePositionText = string.Empty;
        RefreshSelectionAndPlayheadBindings();
        VideoPlaybackSourceInvalidated?.Invoke();
    }

    /// <summary>
    /// 单次打开常驻原生抽帧会话 + 探测全帧时间戳与关键帧骨架，零重复 avformat_open_input，批量填充无通知风暴。
    /// </summary>
    private async Task LoadTimelineForDocumentAsync(EditDocument doc, string? overrideVideoPath, CancellationToken token)
    {
        void Publish(Action update) => RunOnUi(() =>
        {
            if (!token.IsCancellationRequested && ReferenceEquals(CurrentDocument, doc)) update();
        });

        Publish(() =>
        {
            TimelineState = TimelineState.Loading;
            IsTimelineLoading = true;
            _suppressTimelineCollectionNotifications = true;
            try { TimelineFrames.Clear(); }
            finally { _suppressTimelineCollectionNotifications = false; }
            _cachedFrameStartUs = Array.Empty<long>();
            _selectedFrameIndices.Clear();
            _primarySelectedFrameIndex = -1;
            _selectionAnchorFrameIndex = -1;
            _playheadFrameIndex = -1;
            _playheadTimestampUs = 0;
            HasTimelineFrames = false;
            SelectedTimelineFrame = null;
        });

        try
        {
            string? videoPath = !string.IsNullOrWhiteSpace(overrideVideoPath) && File.Exists(overrideVideoPath)
                ? overrideVideoPath
                : await GetPlayableMotionVideoAsync(doc, token).ConfigureAwait(false);

            if (token.IsCancellationRequested || string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            {
                Publish(() =>
                {
                    TimelineState = TimelineState.NotLoaded;
                    IsTimelineLoading = false;
                });
                return;
            }

            VideoFrameIndexProbeResult? probe = await Task.Run(
                () => _frameCache.OpenAndBeginVideoSession(videoPath, loadWaveform: true, cancellationToken: token),
                token).ConfigureAwait(false);

            if (token.IsCancellationRequested)
                return;

            if (probe == null || probe.FramePtsUs.Length == 0)
            {
                Publish(() =>
                {
                    TimelineState = TimelineState.Failed;
                    IsTimelineLoading = false;
                });
                return;
            }

            // Locate cover and OPPO original cover frame indices
            int sourceCoverIdx = -1;
            int originalCoverIdx = -1;

            if (doc.CurrentKeyPhoto is { TimestampUs: >= 0 } && doc.MediaKind != EditMediaKind.Video && string.IsNullOrWhiteSpace(overrideVideoPath))
            {
                long coverPtsUs = doc.CurrentKeyPhoto?.TimestampUs ?? 0L;
                sourceCoverIdx = EditTimelineMetrics.FindNearestFrameIndex(probe.FramePtsUs, Math.Max(0L, coverPtsUs));
                if (doc.SourceProtocol == SourceProtocol.OppoLivePhoto && doc.OriginalKeyPhoto is { TimestampUs: >= 0 } origKey)
                {
                    originalCoverIdx = EditTimelineMetrics.FindNearestFrameIndex(probe.FramePtsUs, Math.Max(0L, origKey.TimestampUs));
                }
            }

            bool[] keyFlags = probe.KeyframeFlags ?? Array.Empty<bool>();
            var builtFrames = new List<TimelineFrame>(probe.FramePtsUs.Length);
            for (int i = 0; i < probe.FramePtsUs.Length; i++)
            {
                bool isSrcCover = i == sourceCoverIdx;
                bool isOrig = originalCoverIdx >= 0 && i == originalCoverIdx && originalCoverIdx != sourceCoverIdx;
                bool isKey = i < keyFlags.Length && keyFlags[i];
                builtFrames.Add(new TimelineFrame
                {
                    FrameIndex = i,
                    TimestampUs = probe.FramePtsUs[i],
                    IsKeyframe = isKey,
                    IsSourceStillFrame = isSrcCover,
                    IsOriginalPhoto = isOrig,
                    IsStillPhoto = isSrcCover
                });
            }

            long[] ptsCopy = probe.FramePtsUs.ToArray();
            var (coverWidth, coverHeight) = doc.MediaKind != EditMediaKind.Video &&
                (doc.Width == 0 || doc.Height == 0) && File.Exists(doc.PrimaryPath)
                ? MediaImageDecoder.TryProbeImageDimensions(doc.PrimaryPath) : (doc.Width, doc.Height);

            Publish(() =>
            {
                _activePlayableVideoPath = videoPath;
                _probedDurationUs = probe.DurationUs;
                _probedFps = probe.Fps;
                _probedHasAudio = probe.HasAudio;
                _probedVideoRotation = probe.RotationDegrees;
                _probedVideoWidth = probe.DisplayWidth > 0 ? (uint)probe.DisplayWidth : 0u;
                _probedVideoHeight = probe.DisplayHeight > 0 ? (uint)probe.DisplayHeight : 0u;
                _probedCoverWidth = coverWidth;
                _probedCoverHeight = coverHeight;

                _suppressTimelineCollectionNotifications = true;
                try
                {
                    TimelineFrames.Clear();
                    foreach (var f in builtFrames)
                        TimelineFrames.Add(f);
                }
                finally
                {
                    _suppressTimelineCollectionNotifications = false;
                }

                _cachedFrameStartUs = ptsCopy;
                _sourceCoverIndex = sourceCoverIdx;
                _cachedHasOriginalPhotoFrame = builtFrames.Any(f => f.IsOriginalPhoto || f.IsSourceStillFrame);
                _cachedOriginalCoverFrameIndex = -1;
                for (int i = 0; i < builtFrames.Count; i++)
                {
                    if (builtFrames[i].IsOriginalPhoto)
                    {
                        _cachedOriginalCoverFrameIndex = i;
                        break;
                    }
                }
                if (_cachedOriginalCoverFrameIndex < 0)
                {
                    for (int i = 0; i < builtFrames.Count; i++)
                    {
                        if (builtFrames[i].IsSourceStillFrame)
                        {
                            _cachedOriginalCoverFrameIndex = i;
                            break;
                        }
                    }
                }

                HasTimelineFrames = TimelineFrames.Count > 0;
                TimelineState = HasTimelineFrames ? TimelineState.Ready : TimelineState.NotLoaded;
                IsTimelineLoading = false;

                SyncTimelineCoverMarkersFromDraft();
                UpdateTimelineFrameTrimStates();
                SyncTimelineFrameEditsFromDraft();

                _hasUserMovedPlayheadSinceOpen = false;
                var initialFrame = (_cachedCurrentCoverFrameIndex >= 0 && _cachedCurrentCoverFrameIndex < TimelineFrames.Count)
                    ? TimelineFrames[_cachedCurrentCoverFrameIndex]
                    : TimelineFrames[0];
                SelectTimelineFrameProgrammatically(initialFrame);
                if (HasEffectiveCoverPhoto && !IsFrameGridMode) PreviewCover();
                if (IsOriginalCoverAvailable && _originalCoverThumbLease == null)
                    _ = LoadOriginalCoverThumbnailAsync(doc, token);
                NotifyAllDocumentPropertiesChanged();
                RefreshAllDraftBindings();
                VideoPlaybackSourceInvalidated?.Invoke();
                RefreshSlotThumbnails();
            });
        }
        catch (OperationCanceledException)
        {
            Publish(() =>
            {
                TimelineState = TimelineState.NotLoaded;
                IsTimelineLoading = false;
            });
        }
        catch (Exception ex)
        {
            LogService.FileOp($"LoadTimelineForDocumentAsync failed: {ex.Message}", LogLevel.Warning);
            InsightsUpload.QueueException("Editor", "TimelineLoad", ex);
            Publish(() =>
            {
                TimelineState = TimelineState.Failed;
                IsTimelineLoading = false;
            });
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  单文件 / 双文件配对打开与关闭
    // ══════════════════════════════════════════════════════════════

    [RelayCommand]
    public async Task PickAndOpenFilesAsync()
    {
        IReadOnlyList<string> picked = await FilePickerService.Instance.PickFilesAsync(
            ResourceService.GetString("EditPage_OpenFilesLabel.Text"),
            [
                new FilePickerFileType("Live Photo / Image / Video")
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp", "*.mov", "*.mp4"]
                }
            ]);

        if (picked.Count > 0)
            await OpenFilesAsync(picked);
    }

    [RelayCommand]
    public async Task CreateFromImagesAsync()
    {
        bool isZh = LocalizationService.Instance.IsChineseUi;
        IReadOnlyList<string> picked = await FilePickerService.Instance.PickFilesAsync(
            isZh ? "选择多张图片制作实况 / GIF" : "Select Multiple Images for Live Photo / GIF",
            [
                new FilePickerFileType("Images")
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"]
                }
            ]);

        if (picked.Count > 0)
            await OpenFilesAsync(picked);
    }

    public async Task<bool> OpenFilesAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default)
    {
        if (filePaths == null || filePaths.Count == 0)
            return false;

        if (IsOpeningMedia || IsExportInProgress) return false;
        var rejected = filePaths.FirstOrDefault(path => !Directory.Exists(path) && !EditOpenPipeline.IsSupportedMedia(Path.GetExtension(path)));
        if (rejected != null) { ShowFrameImageUnavailable(rejected); return false; }
        StopPlaybackRequested?.Invoke();
        IsOpeningMedia = true;
        try
        {
            var candidates = await Task.Run(() => _openPipeline.DiscoverCandidatesAsync(filePaths, ct), ct);
            if (candidates.Count == 0)
            {
                ShowExportGuardError(LocalizationService.Instance.IsChineseUi ? "没有找到可编辑的素材" : "No supported media found");
                return false;
            }

            if (candidates.Count > 1)
            {
                bool zh = LocalizationService.Instance.IsChineseUi;
                var list = new Avalonia.Controls.ComboBox
                {
                    ItemsSource = candidates.Select(x => Path.GetFileName(x.PrimaryPath)).ToArray(),
                    SelectedIndex = 0, MinWidth = 260
                };
                var dialog = new FluentAvalonia.UI.Controls.FAContentDialog
                {
                    Title = zh ? "选择要编辑的作品" : "Choose a work to edit",
                    Content = list, PrimaryButtonText = zh ? "打开" : "Open", CloseButtonText = zh ? "取消" : "Cancel"
                };
                if (await DialogService.Instance.ShowCustomAsync(dialog) != FluentAvalonia.UI.Controls.FAContentDialogResult.Primary || list.SelectedIndex < 0)
                    return false;
                candidates = new[] { candidates[list.SelectedIndex] };
            }
            var first = candidates[0];
            if (first.SequenceImagePaths is { Count: > 0 } images && !await ValidateIncomingImagesAsync(images))
                return false;
            if (!await CanLeaveEditorAsync()) return false;
            var request = new EditOpenRequest(first.PrimaryPath, first.MotionPath)
            {
                PreInspectedFacts = first.PreInspectedFacts,
                SequenceImagePaths = first.SequenceImagePaths
            };

            SuggestedCompanionPath = null;
            _openingNewWork = true;
            bool ok = await OpenMediaAsync(request, ct);
            if (ok)
            {
                if (!string.IsNullOrWhiteSpace(first.ComposedVideoPath) && File.Exists(first.ComposedVideoPath))
                {
                    RunOnUi(() => _historyStack.Commit(CurrentDraft.WithReplacedVideo(first.ComposedVideoPath)));
                }
                else if (!string.IsNullOrWhiteSpace(first.SuggestedCompanionPath) && File.Exists(first.SuggestedCompanionPath))
                {
                    RunOnUi(() => SuggestedCompanionPath = first.SuggestedCompanionPath);
                }
            }
            return ok;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            InsightsUpload.QueueException("Editor", "Import", ex);
            throw;
        }
        finally
        {
            RunOnUi(() => IsOpeningMedia = false);
        }
    }

    public Task<bool> OpenMediaAsync(string filePath, CancellationToken ct = default) =>
        OpenMediaAsync(new EditOpenRequest(filePath), ct);

    public async Task<bool> OpenMediaAsync(EditOpenRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        StopPlaybackRequested?.Invoke();
        CleanupPlayableTempVideo();

        string ext = Path.GetExtension(request.PrimaryPath);
        if (!IsSupportedImageExtension(ext))
        {
            RunOnUi(() => RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.None)));
        }

        return await _openPipeline.OpenMediaAsync(request, ct).ConfigureAwait(false);
    }

    private bool _openingNewWork;
    private EditDraftState? _savedDraft;
    private async Task<bool> CanLeaveEditorAsync()
    {
        if (IsExportInProgress) return false;
        if (!IsDraftDirty) return true;
        bool zh = LocalizationService.Instance.IsChineseUi;
        return await DialogService.Instance.ShowConfirmAsync(
            zh ? "放弃未保存的编辑？" : "Discard unsaved edits?",
            zh ? "继续后将关闭当前作品。选择取消可以返回保存副本。" : "Cancel to return and save a copy first.");
    }

    [RelayCommand]
    private async Task CloseMediaAsync()
    {
        if (await CanLeaveEditorAsync()) CloseMedia();
    }

    public void CloseMedia()
    {
        StopPlaybackRequested?.Invoke();
        _openPipeline.Close();
        _previewProxyService.ResetSession();
        _timelineCts?.Cancel();
        _timelineCts?.Dispose();
        _timelineCts = null;

        ResetTimelineCollections();
        CleanupPlayableTempVideo();
        ResetPlaybackAndCompareStateOnClose();
        ReleaseSlotThumbnails();

        CurrentDocument = null;
        SessionState = EditSessionState.Closed;
        SuggestedCompanionPath = null;
        if (IsCanvasMaximized)
        {
            IsCanvasMaximized = false;
            IsInspectorOpen = _inspectorOpenBeforeMaximize;
        }
        ResetDraftOnClose();
        RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.None));
        NotifyAllDocumentPropertiesChanged();
        NotifyTimelineVisualChanged();
    }

    public async Task<string?> GetPlayableMotionVideoAsync(EditDocument? doc = null, CancellationToken ct = default)
    {
        doc ??= CurrentDocument;
        if (doc == null) return null;

        if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath))
            return File.Exists(CurrentDraft.ReplacedVideoPath) ? CurrentDraft.ReplacedVideoPath : null;

        return await GetOriginalMotionAsync(doc, ct);
    }

    private async Task<string?> GetOriginalMotionAsync(EditDocument doc, CancellationToken ct)
    {
        if (doc.MediaKind == EditMediaKind.Video)
            return File.Exists(doc.PrimaryPath) ? doc.PrimaryPath : null;

        if (doc.LivePhotoType == LivePhotoType.DualFile)
            return !string.IsNullOrEmpty(doc.PairedVideoPath) && File.Exists(doc.PairedVideoPath) ? doc.PairedVideoPath : null;

        int capturedGen;
        lock (_playableTempLock)
        {
            if (!string.IsNullOrEmpty(_playableTempVideoPath) &&
                string.Equals(_playableTempVideoOwnerPath, doc.PrimaryPath, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(_playableTempVideoPath))
            {
                return _playableTempVideoPath;
            }
            capturedGen = _playableTempVideoGeneration;
        }

        if (doc.HasEmbeddedMotionVideo || doc.LivePhotoType is LivePhotoType.SingleFileJpeg or LivePhotoType.SingleFileHeic)
        {
            try
            {
                string? tempPath = doc.MotionVideoByteOffset > 0 && doc.MotionVideoByteLength > 0
                    ? await LivePhotoVideoExtractor.ExtractVideoWithVerifiedRangeAsync(
                        doc.PrimaryPath,
                        doc.MotionVideoByteOffset,
                        doc.MotionVideoByteLength,
                        doc.VideoContainer,
                        ct).ConfigureAwait(false)
                    : await LivePhotoVideoExtractor.ExtractVideoAutoAsync(
                        doc.PrimaryPath,
                        doc.MotionVideoByteLength,
                        ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
                {
                    bool accepted = false;
                    string? displacedPath = null;
                    lock (_playableTempLock)
                    {
                        if (!_disposed && !ct.IsCancellationRequested &&
                            capturedGen == _playableTempVideoGeneration &&
                            ReferenceEquals(doc, CurrentDocument))
                        {
                            displacedPath = _playableTempVideoPath;
                            _playableTempVideoPath = tempPath;
                            _playableTempVideoOwnerPath = doc.PrimaryPath;
                            accepted = true;
                        }
                    }

                    if (!accepted)
                    {
                        _ = Task.Run(() => { try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { } });
                        return null;
                    }
                    if (!string.IsNullOrEmpty(displacedPath) && !string.Equals(displacedPath, tempPath, StringComparison.OrdinalIgnoreCase))
                        _ = Task.Run(() => { try { if (File.Exists(displacedPath)) File.Delete(displacedPath); } catch { } });
                    return tempPath;
                }
            }
            catch (Exception ex)
            {
                LogService.FileOp($"GetPlayableMotionVideoAsync failed: {ex.Message}", LogLevel.Warning);
                InsightsUpload.QueueException("Editor", "MotionPreview", ex);
            }
        }

        return null;
    }

    private void CleanupPlayableTempVideo()
    {
        string? path;
        lock (_playableTempLock)
        {
            _playableTempVideoGeneration++;
            path = _playableTempVideoPath;
            _playableTempVideoPath = null;
            _playableTempVideoOwnerPath = null;
        }
        if (!string.IsNullOrEmpty(path))
        {
            _ = Task.Run(() =>
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            });
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  槽位缩略图（严格 BitmapLease 生命周期管理）
    // ══════════════════════════════════════════════════════════════

    public Bitmap? CurrentCoverThumbnail => _coverFrameThumbnail?.Bitmap ??
        (_coverThumbLease is { IsDisposed: false } ? _coverThumbLease.Bitmap : null);
    public bool HasCurrentCoverThumbnail => CurrentCoverThumbnail != null;

    public Bitmap? OriginalCoverThumbnail => _originalCoverThumbLease is { IsDisposed: false }
        ? _originalCoverThumbLease.Bitmap
        : null;
    public bool HasOriginalCoverThumbnail => OriginalCoverThumbnail != null;

    public Bitmap? CurrentVideoThumbnail
    {
        get
        {
            if (!HasEffectiveMotionVideo) return null;
            if (_videoThumbLease is { IsDisposed: false }) return _videoThumbLease.Bitmap;
            return _filmstripThumbLease?.Bitmap;
        }
    }
    public bool HasCurrentVideoThumbnail => CurrentVideoThumbnail != null;

    private void RefreshFilmstripThumbnail()
    {
        if (_disposed)
            return;

        var previous = _filmstripThumbLease;
        _filmstripThumbLease = HasEffectiveMotionVideo && TimelineFrames.Count > 0
            ? _frameCache.TryAcquireFilmstripBitmap(TimelineFrames.Count / 2) ?? _frameCache.TryAcquireFilmstripBitmap(0)
            : null;
        OnPropertyChanged(nameof(CurrentVideoThumbnail));
        OnPropertyChanged(nameof(HasCurrentVideoThumbnail));
        previous?.Dispose();
    }

    private void RefreshSlotThumbnails()
    {
        var doc = CurrentDocument;
        if (doc == null)
        {
            ReleaseSlotThumbnails();
            return;
        }

        RefreshCoverFrameThumbnail();
        if (CurrentDraft.SelectedCoverFrameIndex is int index && _coverFrameThumbnail == null &&
            index >= 0 && index < TimelineFrames.Count)
            _frameCache.RequestFilmstripRange(new TimelineFrameRange(index, index));
        string? coverPath = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath)
            ? CurrentDraft.ReplacedCoverPath
            : ResolveSelectedCoverClipImagePath()
              ?? (CurrentDraft.SelectedCoverFrameIndex == null && doc.MediaKind != EditMediaKind.Video && File.Exists(doc.PrimaryPath) ? doc.PrimaryPath : null);

        if (!string.Equals(_lastCoverThumbPath, coverPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastCoverThumbPath = coverPath;
            var previous = _coverThumbLease;
            _coverThumbLease = null;
            OnPropertyChanged(nameof(CurrentCoverThumbnail));
            OnPropertyChanged(nameof(HasCurrentCoverThumbnail));
            OnPropertyChanged(nameof(OriginalCoverThumbnail));
            OnPropertyChanged(nameof(HasOriginalCoverThumbnail));
            previous?.Dispose();

            if (!string.IsNullOrWhiteSpace(coverPath))
            {
                _ = LoadSlotLeaseAsync(coverPath, isCover: true);
            }
        }

        string? videoPath = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath)
            ? CurrentDraft.ReplacedVideoPath
            : _activePlayableVideoPath;

        BitmapLease? previousVideo = null;
        if (!string.Equals(_lastVideoThumbPath, videoPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastVideoThumbPath = videoPath;
            previousVideo = _videoThumbLease;
            _videoThumbLease = null;
        }

        RefreshFilmstripThumbnail();
        previousVideo?.Dispose();
    }

    private async Task LoadSlotLeaseAsync(string path, bool isCover)
    {
        try
        {
            BitmapLease? lease = await ThumbnailCacheService.Instance
                .AcquireAsync(path, ThumbnailBuckets.ListThumb)
                .ConfigureAwait(false);
            if (lease == null) return;

            RunOnUi(() =>
            {
                string? expected = isCover ? _lastCoverThumbPath : _lastVideoThumbPath;
                if (_disposed || !string.Equals(expected, path, StringComparison.OrdinalIgnoreCase))
                {
                    lease.Dispose();
                    return;
                }

                if (isCover)
                {
                    var previous = _coverThumbLease;
                    _coverThumbLease = lease;
                    OnPropertyChanged(nameof(CurrentCoverThumbnail));
                    OnPropertyChanged(nameof(HasCurrentCoverThumbnail));
                    OnPropertyChanged(nameof(OriginalCoverThumbnail));
                    OnPropertyChanged(nameof(HasOriginalCoverThumbnail));
                    previous?.Dispose();
                }
                else
                {
                    var previous = _videoThumbLease;
                    _videoThumbLease = lease;
                    OnPropertyChanged(nameof(CurrentVideoThumbnail));
                    OnPropertyChanged(nameof(HasCurrentVideoThumbnail));
                    previous?.Dispose();
                }
            });
        }
        catch { }
    }

    private void ReleaseSlotThumbnails()
    {
        _coverFrameThumbnail?.Dispose();
        _coverFrameThumbnail = null;
        _lastCoverThumbPath = null;
        _lastVideoThumbPath = null;
        var filmstripThumb = _filmstripThumbLease;
        _filmstripThumbLease = null;
        var coverThumb = _coverThumbLease;
        _coverThumbLease = null;
        var videoThumb = _videoThumbLease;
        _videoThumbLease = null;
        var originalCoverThumb = _originalCoverThumbLease;
        _originalCoverThumbLease = null;
        OnPropertyChanged(nameof(CurrentCoverThumbnail));
        OnPropertyChanged(nameof(HasCurrentCoverThumbnail));
        OnPropertyChanged(nameof(OriginalCoverThumbnail));
        OnPropertyChanged(nameof(HasOriginalCoverThumbnail));
        OnPropertyChanged(nameof(CurrentVideoThumbnail));
        OnPropertyChanged(nameof(HasCurrentVideoThumbnail));
        coverThumb?.Dispose();
        videoThumb?.Dispose();
        originalCoverThumb?.Dispose();
        filmstripThumb?.Dispose();
    }

    // ══════════════════════════════════════════════════════════════
    //  保存副本 / 另存为 / 导出命令
    // ══════════════════════════════════════════════════════════════

    [RelayCommand]
    public async Task SaveAsync()
    {
        var doc = CurrentDocument;
        if (doc == null || !CanSaveCopy || !await EnsureAssetsAvailableAsync()) return;
        if (doc.MediaKind != EditMediaKind.ImageSequence && !File.Exists(doc.PrimaryPath))
        {
            ShowFrameImageUnavailable(doc.PrimaryPath);
            return;
        }

        string sourceDir = Path.GetDirectoryName(doc.PrimaryPath)!;
        string stem = Path.GetFileNameWithoutExtension(doc.PrimaryPath);
        OutputProfile targetProfile = EditSavePipeline.ResolveEffectiveOutputProfile(doc, CurrentDraft);
        string ext = EditSavePipeline.GetRecommendedOutputExtension(targetProfile);
        string suffix = IsComposingLivePhoto ? "_live" : (DraftEvaluation.HasCoverChange ? "_cover" : "_edited");
        string? companionVideoExt = targetProfile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile
            ? (targetProfile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4")
            : null;
        string outputPath = PathHelper.FindAvailableFilePath(sourceDir, $"{stem}{suffix}{ext}", companionExtension: companionVideoExt);

        await SaveCopyToPathAsync(outputPath, overwriteExisting: false);
    }

    /// <summary>
    /// 直接将当前草稿安全保存为指定路径副本（绝不覆写源文件），同时供 UI 与自动化端到端验证调用。
    /// </summary>
    public async Task<EditSaveResult?> SaveCopyToPathAsync(string outputPath, bool overwriteExisting = false, CancellationToken ct = default)
    {
        var doc = CurrentDocument;
        if (doc == null || !CanSaveCopy)
            return null;

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("EditSave");
        if (lease == null) return null;
        using var stopping = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, work.Token)
            : null;
        ct = stopping?.Token ?? work.Token;

        string saveSelection = (CurrentDraft.TargetProtocol.HasValue || CurrentDraft.TargetMediaFormat.HasValue)
            ? "Explicit"
            : "Default";
        using var insights = LocalInsights.Begin("EditSave", selection: saveSelection);
        var saveStopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? camera = null;
        if (!CurrentDraft.StripCameraModel && InsightsUpload.IsDetailedEnabled)
        {
            string? make = null;
            string? model = null;
            doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraMake, out make);
            doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraModel, out model);
            camera = LocalInsights.NormalizeCameraModel(make, model);
        }
        string? outputDir = Path.GetDirectoryName(outputPath);
        var saving = CurrentDraft;
        var draftEval = saving.Evaluate(doc);
        int editFeaturesMask = 0;
        if (draftEval.HasCoverChange) editFeaturesMask |= 1;
        if (draftEval.HasTrimChange) editFeaturesMask |= 2;
        if (draftEval.HasTransformChange) editFeaturesMask |= 4;
        if (draftEval.HasAudioChange) editFeaturesMask |= 8;
        if (draftEval.HasFrameEdits) editFeaturesMask |= 16;
        if (draftEval.HasMetadataChange) editFeaturesMask |= 32;
        if (doc.MediaKind == EditMediaKind.ImageSequence) editFeaturesMask |= 64;
        if (IsComposingLivePhoto) editFeaturesMask |= 128;
        LocalInsights.SetEditFeaturesMask(editFeaturesMask);
        BeginExportProgress(ResourceService.GetString("EditPage_SaveCopyInProgress"));
        Func<ProductOperationOutcome?>? getCaptured = null;
        try
        {
            EditSaveResult result;
            using (LocalInsights.CaptureInnerOutcome(out getCaptured))
            {
                result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
                {
                    Document = doc,
                    Draft = CurrentDraft,
                    OutputImagePath = outputPath,
                    OverwriteExisting = overwriteExisting,
                    KeepVideoStabilizationEdges = AppSettingsService.GetValue("KeepVideoStabilizationEdges", false)
                }, ct).ConfigureAwait(false);
            }

            saveStopwatch.Stop();
            var saveItem = LocalInsights.BuildItemFromCapturedOutcome(
                operation: "EditSave",
                inner: getCaptured?.Invoke() ?? result.Outcome,
                target: result.AppliedProfile.TargetProtocol.ToString(),
                format: result.AppliedProfile.Format.ToString(),
                exported: 1,
                failed: 0,
                cancelled: 0,
                source: doc.SourceProtocol.ToString(),
                camera: camera,
                actualFormat: LocalInsights.ActualFormat(new[] { result.OutputImagePath, result.OutputVideoPath }.OfType<string>()),
                durationMs: saveStopwatch.ElapsedMilliseconds);
            if (result.VideoReencoded)
            {
                saveItem = saveItem with
                {
                    Reencoded = true,
                    RemuxUsed = false,
                    SelectedEncoder = !string.IsNullOrWhiteSpace(result.PreTranscodeEncoder)
                        ? result.PreTranscodeEncoder
                        : saveItem.SelectedEncoder,
                    HardwareFallback = saveItem.HardwareFallback || result.PreTranscodeHardwareFallback,
                    FallbackReason = saveItem.FallbackReason ?? result.PreTranscodeFallbackReason,
                    HdrDegraded = saveItem.HdrDegraded || result.PreTranscodeHdrDegraded
                };
            }
            else if (result.PreTranscodeHardwareFallback || result.PreTranscodeHdrDegraded)
            {
                saveItem = saveItem with
                {
                    HardwareFallback = saveItem.HardwareFallback || result.PreTranscodeHardwareFallback,
                    FallbackReason = saveItem.FallbackReason ?? result.PreTranscodeFallbackReason,
                    HdrDegraded = saveItem.HdrDegraded || result.PreTranscodeHdrDegraded
                };
            }
            LocalInsights.RecordItem(saveItem);
            RunOnUi(() =>
            {
                if (ReferenceEquals(doc, CurrentDocument))
                {
                    _savedDraft = saving;
                    OnPropertyChanged(nameof(IsDraftDirty));
                    OnPropertyChanged(nameof(IsDraftClean));
                }
            });
            NotifyShellFileCreated(result.OutputImagePath);
            if (!string.IsNullOrEmpty(result.OutputVideoPath))
                NotifyShellFileCreated(result.OutputVideoPath);

            LogService.FileOp($"SaveCopy -> '{result.OutputImagePath}'", LogLevel.Info);
            RunOnUi(() => CompleteExportProgress(
                ResourceService.GetString("EditPage_SaveCopyComplete"),
                Path.GetDirectoryName(result.OutputImagePath)));
            return result;
        }
        catch (Exception ex)
        {
            saveStopwatch.Stop();
            bool cancelled = ex is OperationCanceledException;
            string? targetProto = CurrentDraft.TargetProtocol?.ToString();
            string? targetFmt = CurrentDraft.TargetMediaFormat?.ToString();
            try
            {
                var planned = EditSavePipeline.ResolveOutputProfile(
                    doc.SourceProtocol, doc.ImageContainer, doc.VideoContainer,
                    CurrentDraft.TargetProtocol, CurrentDraft.TargetMediaFormat);
                targetProto = planned.TargetProtocol.ToString();
                targetFmt = planned.Format.ToString();
            }
            catch { /* fall back to draft selection */ }
            Dictionary<string, object>? mediaProfile = cancelled ? null : new(StringComparer.Ordinal)
            {
                ["imageContainer"] = doc.ImageContainer.ToString(),
                ["videoContainer"] = doc.VideoContainer.ToString(),
                ["isLivePhoto"] = doc.IsLivePhoto,
                ["hasReplacedCover"] = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath),
                ["hasReplacedVideo"] = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath)
            };
            LocalInsights.RecordItem(LocalInsights.BuildItemFromCapturedOutcome(
                operation: "EditSave",
                inner: getCaptured?.Invoke(),
                target: targetProto,
                format: targetFmt,
                exported: 0,
                failed: cancelled ? 0 : 1,
                cancelled: cancelled ? 1 : 0,
                fallbackError: cancelled ? null : LocalInsights.Describe(ex, "EditSave"),
                source: doc.SourceProtocol.ToString(),
                camera: camera,
                durationMs: saveStopwatch.ElapsedMilliseconds,
                extraMediaProfile: mediaProfile));
            LogService.FileOp($"SaveCopy failed: {ex.Message}", LogLevel.Error, ex);
            RunOnUi(() => FailExportProgress(ResourceService.GetString("EditPage_SaveCopyFailed"), ex.Message, outputDir));
            return null;
        }
        finally
        {
            RunOnUi(FinalizeExportProgress);
        }
    }

    [RelayCommand]
    public async Task SaveAsAsync()
    {
        var doc = CurrentDocument;
        if (doc == null || !CanSaveCopy || !await EnsureAssetsAvailableAsync()) return;
        if (doc.MediaKind != EditMediaKind.ImageSequence && !File.Exists(doc.PrimaryPath))
        {
            ShowFrameImageUnavailable(doc.PrimaryPath);
            return;
        }

        OutputProfile targetProfile = EditSavePipeline.ResolveEffectiveOutputProfile(doc, CurrentDraft);
        string ext = EditSavePipeline.GetRecommendedOutputExtension(targetProfile);
        string stem = Path.GetFileNameWithoutExtension(doc.PrimaryPath);
        string suffix = IsComposingLivePhoto ? "_live" : (DraftEvaluation.HasCoverChange ? "_cover" : "_edited");

        string? targetPath = await FilePickerService.Instance.SaveFileAsync(
            $"{stem}{suffix}{ext}",
            ResourceService.GetString("EditPage_SaveAs.Label"),
            [
                new FilePickerFileType($"Live Photo ({ext.ToUpperInvariant()})") { Patterns = [$"*{ext}"] }
            ]);
        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        await SaveCopyToPathAsync(targetPath, overwriteExisting: true);
    }

    [RelayCommand]
    public async Task ExportCoverPhotoAsync()
    {
        if (!HasEffectiveCoverPhoto || !await EnsureAssetsAvailableAsync()) return;
        string? videoPath = _activePlayableVideoPath ?? await GetPlayableMotionVideoAsync();
        if (ResolveSelectedCoverClipImagePath() is { } image && CurrentDraft.ReplacedCoverPath == null)
        {
            await _exportService.ExportCurrentFrameAsync(CurrentDocument, CurrentDraft.WithReplacedCover(image),
                null, videoPath, this);
            return;
        }
        TimelineFrame? coverFrame = ResolveCoverExportFrame();
        await _exportService.ExportCurrentFrameAsync(
            CurrentDocument, CurrentDraft, coverFrame, videoPath, this,
            positionMapping: null);
    }

    [RelayCommand]
    public async Task ExportCurrentFrameAsync()
    {
        if (IsExportInProgress) return;
        string? videoPath = _activePlayableVideoPath ?? await GetPlayableMotionVideoAsync();
        var mapped = CurrentTimelineProjection.MapTimelineToSource(
            _playheadEffectiveUs, GetCachedTimelineFrameStartUs(), TotalDurationUs);
        await _exportService.ExportCurrentFrameAsync(
            CurrentDocument, CurrentDraft, SelectedTimelineFrame, videoPath, this,
            positionMapping: mapped);
    }

    public async Task ExportCurrentFrameToPathAsync(string targetPath, CancellationToken ct = default)
    {
        string? videoPath = _activePlayableVideoPath ?? await GetPlayableMotionVideoAsync(ct: ct);
        var mapped = CurrentTimelineProjection.MapTimelineToSource(
            _playheadEffectiveUs, GetCachedTimelineFrameStartUs(), TotalDurationUs);
        await _exportService.ExportCurrentFrameAsync(
            CurrentDocument, CurrentDraft, SelectedTimelineFrame, videoPath, this,
            targetPath, ct, positionMapping: mapped);
    }

    [RelayCommand]
    public async Task ExportAllFramesAsync()
    {
        if (!await EnsureAssetsAvailableAsync()) return;
        string? videoPath = _activePlayableVideoPath ?? await GetPlayableMotionVideoAsync();
        var selection = _selectedFrameSliceIndices.Count > 1
            ? new EditExportService.FrameSliceSelection(
                CurrentTimelineProjection, GetCurrentEffectiveSlices(), _selectedFrameSliceIndices.Order().ToArray())
            : null;
        await _exportService.ExportBatchFramesAsync(
            CurrentDocument,
            CurrentDraft,
            TimelineFrames.ToList(),
            videoPath,
            this,
            selectedFrameIndices: selection == null ? _selectedFrameIndices.ToHashSet() : null,
            selection: selection);
    }

    [RelayCommand]
    public async Task ExportVideoAsync()
    {
        if (!await EnsureAssetsAvailableAsync()) return;
        string? videoPath = _activePlayableVideoPath ?? await GetPlayableMotionVideoAsync();
        await _exportService.ExportVideoAsync(CurrentDocument, CurrentDraft, videoPath, this);
    }

    public async Task ExportVideoToPathAsync(string targetPath, CancellationToken ct = default)
    {
        string? videoPath = _activePlayableVideoPath ?? await GetPlayableMotionVideoAsync(ct: ct);
        await _exportService.ExportVideoAsync(CurrentDocument, CurrentDraft, videoPath, this, targetPath, ct);
    }

    [RelayCommand]
    private async Task ExportGifAsync()
    {
        if (!await EnsureAssetsAvailableAsync()) return;
        await _exportService.ExportGifAsync(
            CurrentDocument,
            CurrentDraft,
            TimelineFrames,
            ActivePlayableVideoPath,
            this);
    }

    [RelayCommand]
    private void OpenExportOutputFolder()
    {
        if (!string.IsNullOrEmpty(LastExportOutputDir))
            FilePickerService.Instance.OpenFolderInExplorer(LastExportOutputDir);
    }

    [RelayCommand]
    private void LocateCurrentFileInExplorer()
    {
        string? path = CurrentDocument?.PrimaryPath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            FilePickerService.Instance.RevealFileInExplorer(path);
    }

    // ══════════════════════════════════════════════════════════════
    //  导出进度与 IEditExportProgressNotifier
    // ══════════════════════════════════════════════════════════════

    [ObservableProperty] private bool _isShowingSaveComplete;
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private string _exportProgressText = string.Empty;
    [ObservableProperty] private string _progressPrefixText = string.Empty;
    [ObservableProperty] private double _exportProgressPercent;
    [ObservableProperty] private string? _lastExportOutputDir;
    [ObservableProperty] private string? _lastExportError;
    [ObservableProperty] private bool _isShowingSaveError;
    [ObservableProperty] private bool _isShowingSaveWarning;

    public bool IsSpinnerVisible => IsExporting && !IsShowingSaveComplete && !IsShowingSaveError && !IsShowingSaveWarning;
    public bool IsExportInProgress => IsSpinnerVisible;
    public bool IsCompletionWithOutputDir => (IsShowingSaveComplete || IsShowingSaveError || IsShowingSaveWarning) && !string.IsNullOrEmpty(LastExportOutputDir);
    public bool IsCompletionWithError => (IsShowingSaveError || IsShowingSaveWarning) && !string.IsNullOrEmpty(LastExportError);

    partial void OnIsExportingChanged(bool value) => NotifyExportStateChanged();
    partial void OnIsShowingSaveCompleteChanged(bool value) => NotifyExportStateChanged();
    partial void OnIsShowingSaveErrorChanged(bool value) => NotifyExportStateChanged();
    partial void OnIsShowingSaveWarningChanged(bool value) => NotifyExportStateChanged();
    partial void OnLastExportOutputDirChanged(string? value) => OnPropertyChanged(nameof(IsCompletionWithOutputDir));
    partial void OnLastExportErrorChanged(string? value) => OnPropertyChanged(nameof(IsCompletionWithError));

    private void NotifyExportStateChanged()
    {
        OnPropertyChanged(nameof(IsSpinnerVisible));
        OnPropertyChanged(nameof(IsExportInProgress));
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(CanSetCoverPosition));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        NotifyTimelineAudioControls();
        OnPropertyChanged(nameof(IsCompletionWithOutputDir));
        OnPropertyChanged(nameof(IsCompletionWithError));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(CanSaveCopy));
    }

    private void BeginExportProgress(string progressText, string? progressPrefix = null)
    {
        IsShowingSaveComplete = false;
        IsShowingSaveError = false;
        IsShowingSaveWarning = false;
        LastExportOutputDir = null;
        LastExportError = null;
        ExportProgressPercent = 0.0;
        ProgressPrefixText = progressPrefix ?? string.Empty;
        ExportProgressText = progressText;
        IsExporting = true;
    }

    private void CompleteExportProgress(string completionText, string? outputDir)
    {
        IsShowingSaveComplete = true;
        IsShowingSaveError = false;
        IsShowingSaveWarning = false;
        ExportProgressText = completionText;
        ProgressPrefixText = string.Empty;
        LastExportOutputDir = outputDir;
    }

    private void FailExportProgress(string failureText, string errorMessage, string? outputDir = null)
    {
        IsShowingSaveError = true;
        IsShowingSaveWarning = false;
        IsShowingSaveComplete = false;
        IsExporting = true;
        ExportProgressText = failureText;
        ProgressPrefixText = string.Empty;
        LastExportError = errorMessage;
        LastExportOutputDir = outputDir;
    }

    private void ShowExportGuardError(string errorText)
    {
        IsShowingSaveError = true;
        IsShowingSaveWarning = false;
        IsShowingSaveComplete = false;
        IsExporting = true;
        ExportProgressText = errorText;
        ProgressPrefixText = string.Empty;
        LastExportError = null;
        LastExportOutputDir = null;
    }

    private void FinalizeExportProgress()
    {
        if (!IsShowingSaveComplete && !IsShowingSaveError && !IsShowingSaveWarning)
        {
            IsExporting = false;
            ExportProgressText = string.Empty;
            ProgressPrefixText = ResourceService.GetString("EditPage_ExportProgressPrefixLabel");
        }
        ExportProgressPercent = 0.0;
    }

    void IEditExportProgressNotifier.NotifyBegin(string progressText, string? progressPrefix) =>
        RunOnUi(() => BeginExportProgress(progressText, progressPrefix));

    void IEditExportProgressNotifier.NotifyProgress(int completed, int total) =>
        RunOnUi(() =>
        {
            if (!IsShowingSaveComplete)
            {
                ExportProgressText = $"{completed}/{total}";
                ExportProgressPercent = total > 0 ? (double)completed / total * 100.0 : 0.0;
            }
        });

    void IEditExportProgressNotifier.NotifyComplete(string completionText, string? outputDir) =>
        RunOnUi(() => CompleteExportProgress(completionText, outputDir));

    void IEditExportProgressNotifier.NotifyFailure(string failureText, string errorMessage, string? outputDir) =>
        RunOnUi(() => FailExportProgress(failureText, errorMessage, outputDir));

    void IEditExportProgressNotifier.NotifyWarning(string message, string? outputDir) =>
        RunOnUi(() =>
        {
            IsShowingSaveComplete = false;
            IsShowingSaveError = false;
            IsShowingSaveWarning = true;
            IsExporting = true;
            ExportProgressText = ResourceService.GetString("EditPage_ExportCleanupWarning");
            ProgressPrefixText = string.Empty;
            LastExportError = message;
            LastExportOutputDir = outputDir;
        });

    void IEditExportProgressNotifier.NotifyGuardError(string errorText) =>
        RunOnUi(() => ShowExportGuardError(errorText));

    void IEditExportProgressNotifier.NotifyFinalize() =>
        RunOnUi(FinalizeExportProgress);

    // ══════════════════════════════════════════════════════════════
    //  静音与辅助方法
    // ══════════════════════════════════════════════════════════════

    private bool _isMuted;
    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
                AppSettingsService.SetValue("IsLivePhotoMuted", value);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, int uFlags, string dwItem1, nint dwItem2);

    private static void NotifyShellFileCreated(string filePath)
    {
        try { SHChangeNotify(0x2, 0x0005 | 0x1000, filePath, nint.Zero); } catch { }
    }

    private long ResolveMotionVideoByteLength(EditDocument doc)
    {
        if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath))
        {
            try { return new FileInfo(CurrentDraft.ReplacedVideoPath).Length; } catch { }
        }
        if (doc.MotionVideoByteLength > 0)
            return doc.MotionVideoByteLength;
        string? vp = doc.MotionPath ?? (IsSelectedFileVideo ? doc.PrimaryPath : null);
        if (!string.IsNullOrEmpty(vp) && File.Exists(vp))
        {
            try { return new FileInfo(vp).Length; } catch { }
        }
        return 0L;
    }

    private static string GetPhotoSizeDisplay(EditDocument? doc)
    {
        if (doc == null || string.IsNullOrEmpty(doc.PrimaryPath) || !File.Exists(doc.PrimaryPath))
            return "—";
        if (doc.HasEmbeddedMotionVideo && doc.MotionVideoByteLength > 0)
        {
            try
            {
                long total = new FileInfo(doc.PrimaryPath).Length;
                long photo = total - doc.MotionVideoByteLength;
                if (photo > 0) return FileSizeFormatter.Format(photo);
            }
            catch { }
        }
        try { return FileSizeFormatter.Format(new FileInfo(doc.PrimaryPath).Length); }
        catch { return "—"; }
    }

    private static string FormatAspectRatio(uint width, uint height)
    {
        if (width == 0 || height == 0) return string.Empty;
        uint a = width, b = height;
        while (b != 0) { uint t = a % b; a = b; b = t; }
        uint rw = width / a, rh = height / a;
        if (rw <= 21 && rh <= 21) return $"{rw}:{rh}";
        double ratio = width / (double)height;
        return ratio >= 1.0 ? $"{ratio:F2}:1" : $"1:{(1.0 / ratio):F2}";
    }

    private static string GetRebuiltProtocolName(SourceProtocol protocol) => protocol switch
    {
        SourceProtocol.GoogleMicroVideoV1 => ResourceService.GetString("EditPage_Protocol_GoogleV1"),
        SourceProtocol.GoogleMotionPhotoV2 => ResourceService.GetString("EditPage_Protocol_GoogleV2"),
        SourceProtocol.OppoLivePhoto => ResourceService.GetString("EditPage_Protocol_OPPO"),
        SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile => ResourceService.GetString("EditPage_Protocol_Vivo"),
        SourceProtocol.SamsungMotionPhotoJpeg or SourceProtocol.SamsungMotionPhotoHeic => ResourceService.GetString("EditPage_Protocol_Samsung"),
        SourceProtocol.HuaweiMovingPhoto or SourceProtocol.HonorMovingPhoto => ResourceService.GetString("EditPage_Protocol_Huawei"),
        SourceProtocol.AppleLivePhoto => ResourceService.GetString("EditPage_Protocol_Apple"),
        _ => ResourceService.GetString("EditPage_Protocol_NonLive")
    };

    private static string GetLocalizedOrFallback(string key, string fallback)
    {
        string text = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal) ? fallback : text;
    }

    public void Cleanup()
    {
        if (_disposed) return;
        _disposed = true;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        SettingsViewModel.Instance.PropertyChanged -= OnGlobalSettingsPropertyChanged;
        _openPipeline.DocumentChanged -= _onOpenDocumentChanged;
        _openPipeline.SessionStateChanged -= _onOpenSessionStateChanged;
        _frameCache.FilmstripUpdated -= _onFilmstripUpdated;
        _frameCache.WaveformUpdated -= _onWaveformUpdated;
        CancelPhotoAddress();
        _infoCoverCancellation?.Cancel();
        _infoCoverCancellation?.Dispose();
        _infoCoverCancellation = null;
        _openPipeline.Close();
        _previewProxyService.Dispose();
        _timelineCts?.Cancel();
        _timelineCts?.Dispose();
        _timelineCts = null;
        _diagnosticCts?.Cancel();
        _diagnosticCts?.Dispose();
        _diagnosticCts = null;
        _videoTimelineReloadCts?.Cancel();
        _videoTimelineReloadCts?.Dispose();
        _videoTimelineReloadCts = null;
        ClearCoverSnapshots();
        _exportService.Dispose();
        _frameCache.Dispose();
        CleanupPlayableTempVideo();
        ReleaseSlotThumbnails();
        CurrentDocument = null;
        SessionState = EditSessionState.Closed;
    }

    public void Dispose() => Cleanup();
}
