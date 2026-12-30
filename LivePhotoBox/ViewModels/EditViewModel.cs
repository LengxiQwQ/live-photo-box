using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Helpers;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Services.Editor;
using LivePhotoBox.ViewModels.Editor;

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
/// 单张实况照片精修工作台 ViewModel 门面：
/// 负责文档会话生命周期与工作台布局状态，并将草稿、时间轴、节奏、封面、元数据、输出与诊断
/// 完整委派给 <c>LivePhotoBox.ViewModels.Editor</c> 下的 7 个单一职责子模块。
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

    /// <summary>
    /// Explicit allowlist of public forwarding properties declared on <see cref="EditViewModel"/> itself
    /// whose notifications originate from child sub-ViewModels (Output, Cover, Timing, Timeline).
    /// Prevents indiscriminate relay of child-only property names onto the facade.
    /// </summary>
    private static readonly HashSet<string> RelayedChildProperties = new(StringComparer.Ordinal)
    {
        // EditViewModel.Assets.cs (Output)
        nameof(CanExportCurrentFrame),
        nameof(CanExportMultiFrame),
        nameof(IsExporting),
        nameof(LastExportError),
        nameof(IsExportInProgress),

        // EditViewModel.Cover.cs (Cover)
        nameof(ShowingCover),
        nameof(ShowPreviewSwitcher),
        nameof(IsComparingOriginalCover),
        nameof(CanCompareOriginalCover),
        nameof(ShowCanvasPreviewBadge),
        nameof(CanvasPreviewBadgeText),
        nameof(CoverFollowsFrame),
        nameof(CanSetCoverPosition),
        nameof(CanJumpToMatchedCoverFrame),
        nameof(IsCurrentCoverFrame),
        nameof(CanMarkSelectedFrameAsCover),
        nameof(IsPlayheadOnEffectiveCover),
        nameof(SetCoverPositionLabel),
        nameof(SetCoverButtonLabel),

        // EditViewModel.Timing.cs (Timing)
        nameof(RestoreTimingLabel),
        nameof(FrameTimeLabel),
        nameof(SelectedFrameDurationDisplay),
        nameof(ShowCanvasFitModeOption),
        nameof(SelectedCanvasFitModeIndex),
        nameof(CanSortFrameSequence),
        nameof(CanReverseFrameSequence),

        // EditViewModel.TimelineClips.cs (Timeline)
        nameof(IsPreviewProxyRendering),
        nameof(IsTimelinePlaying),
        nameof(IsLoopPlaybackEnabled),
        nameof(IsFrameGridMode),
        nameof(DraftRemoveAudio),
        nameof(DraftVolumePercent),
        nameof(HasTimelineFrames),
        nameof(IsTimelineLoading),
        nameof(CurrentFramePositionText),
        nameof(HasOriginalPhotoFrame),
        nameof(CanNavigatePreviousFrame),
        nameof(CanNavigateNextFrame),
        nameof(PlayheadFrameIndex),
        nameof(PlayheadEffectiveUs),
        nameof(PlayheadEffectiveFrameEndUs),
        nameof(EffectiveVideoAspectRatio),
        nameof(CurrentCoverFrameIndex),
        nameof(OriginalCoverFrameIndex),
        nameof(FormattedCurrentTimecode),
        nameof(FormattedTotalDuration),
        nameof(TotalDurationUs),
        nameof(SelectedVideoClipId),
        nameof(SelectedAudioClipId),
        nameof(LiveEdgeTrimVisual),
        nameof(IsAudioLinked),
        nameof(EffectiveTimelineFps),
        nameof(CurrentTimelineProjection),
        nameof(EffectiveTimelineDurationUs),
        nameof(EffectiveCanvasDurationUs),
        nameof(HasLiveDurationAdvisory),
        nameof(LiveDurationAdvisoryTooltip),
        nameof(HasModifiedTimelineClips),
        nameof(CanSplitAtPlayhead),
        nameof(CanTrimClipStartToPlayhead),
        nameof(CanTrimClipEndToPlayhead),
        nameof(CanDeleteSelectedClip),
        nameof(CanToggleMuteSelectedAudioClip),
        nameof(IsTargetAudioClipMuted),
        nameof(IsEffectiveTimelineAudioMuted),
        nameof(CanSplitAudioClipAtPlayhead),
        nameof(CanDeleteSelectedAudioClip),
        nameof(CanUnlinkSound),
        nameof(CanLinkSound),
        nameof(CanToggleAudioLink),
        nameof(HasEditableTimelineAudio),
        nameof(CanAdjustTimelineVolume),
        nameof(TimelineVolumeClipId),
        nameof(TimelineVolumePercent),
        nameof(TimelineVolumeLabel),
        nameof(CompactVolumeLabel),
        nameof(VolumeActionHint),
        nameof(UnlinkSoundLabel),
        nameof(LinkSoundLabel),
        nameof(ResetTimelineLabel),
        nameof(PlaybackFrameText),
        nameof(TimelineSelectionLabel),
        nameof(TimelineToolbarSelectionText),
        nameof(TimelineFrameReadoutCurrentText),
        nameof(HasTransferredFrames),
        nameof(SelectedFrameSliceIndices),
        nameof(HasMultiFrameSliceSelection),
        nameof(CanReplaceSelectedFrame),
        nameof(CanRevertCurrentFrameReplacement),
        nameof(CanDeleteSelectedFrameSlices),
        nameof(CanSwapSelectedFrames),
        nameof(FrameGridDeleteTooltip),
        nameof(FrameGridReplaceTooltip),
        nameof(FrameGridRevertTooltip),
        nameof(OrderedFrameInsertLabel),
        nameof(AppendFrameInsertLabel),
        nameof(DuplicateFrameLabel)
    };

    public static bool IsSupportedImageExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && SupportedImageExtensions.Contains(ext);

    public static bool IsSupportedVideoExtension(string? ext) =>
        !string.IsNullOrWhiteSpace(ext) && SupportedVideoExtensions.Contains(ext);

    public static bool IsSupportedMediaExtension(string? ext) =>
        IsSupportedImageExtension(ext) || IsSupportedVideoExtension(ext);

    private readonly IUiDispatcher _dispatcher;
    private readonly IEditorDialogService _dialogService;
    private readonly EditOpenPipeline _openPipeline;
    private readonly object _playableTempLock = new();
    private string? _playableTempVideoPath;
    private string? _playableTempVideoOwnerPath;
    private int _playableTempVideoGeneration;
    private string? _lastDraftDocumentPath;
    private bool _openingNewWork;
    private bool _inspectorOpenBeforeMaximize = true;
    private bool _isMuted;
    private volatile bool _disposed;

    private readonly Action<EditDocument?> _onOpenDocumentChanged;
    private readonly Action<EditSessionState> _onOpenSessionStateChanged;

    // ══════════════════════════════════════════════════════════════
    //  模块化子 ViewModel 与草稿存储（Wave 4 UI 直接绑定入口）
    // ══════════════════════════════════════════════════════════════

    public EditDraftStore DraftStore { get; }
    public EditTimelineViewModel Timeline { get; }
    public EditTimingViewModel Timing { get; }
    public EditCoverViewModel Cover { get; }
    public EditPhotoInfoViewModel PhotoInfo { get; }
    public EditOutputAndExportViewModel Output { get; }
    public EditDiagnosticsViewModel Diagnostics { get; }

    public ObservableCollection<PocSampleItem> QuickSamples { get; } = new();

    public event Action? TimelineVisualStateChanged;
    public event Action<TimelineFrame>? RequestScrollToFrame;
    public event Action? RequestScrollToPlayhead;
    public event Action<CanvasPreviewRequest>? CanvasPreviewRequested;
    public event Action? VideoPlaybackSourceInvalidated;
    public event Action? StopPlaybackRequested;
    public event Action? AudioWaveformUpdated;
    public event Action<string>? CompositeProxyReady;

    public EditViewModel(IUiDispatcher? dispatcher = null, IEditorDialogService? dialogService = null)
    {
        _dispatcher = dispatcher ?? UiDispatcher.Instance;
        _dialogService = dialogService ?? AvaloniaEditorDialogService.Instance;
        _isMuted = AppSettingsService.GetValue("IsLivePhotoMuted", false);

        foreach (var sample in PocSampleResolver.DiscoverSamples())
            QuickSamples.Add(sample);

        _openPipeline = new EditOpenPipeline();

        DraftStore = new EditDraftStore(isExportBusy: () => Output is { IsExportInProgress: true });
        Diagnostics = new EditDiagnosticsViewModel(this, DraftStore);
        PhotoInfo = new EditPhotoInfoViewModel(this, DraftStore);
        Cover = new EditCoverViewModel(this, DraftStore);
        Timing = new EditTimingViewModel(this, DraftStore);
        Timeline = new EditTimelineViewModel(this, DraftStore, _dispatcher, _dialogService);
        Output = new EditOutputAndExportViewModel(this, DraftStore);

        WireChildModules();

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

        _openPipeline.DocumentChanged += _onOpenDocumentChanged;
        _openPipeline.SessionStateChanged += _onOpenSessionStateChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        SettingsViewModel.Instance.PropertyChanged += OnGlobalSettingsPropertyChanged;
    }

    internal bool IsDisposed => _disposed;

    internal void RunOnUi(Action action)
    {
        if (_disposed)
            return;
        if (_dispatcher.CheckAccess())
        {
            if (!_disposed)
                action();
        }
        else
        {
            _dispatcher.Post(() =>
            {
                if (!_disposed)
                    action();
            });
        }
    }

    internal void RequestCanvasPreview(CanvasPreviewRequest request) => CanvasPreviewRequested?.Invoke(request);
    internal void RequestStopPlayback() => StopPlaybackRequested?.Invoke();

    private void WireChildModules()
    {
        DraftStore.DraftChanged += OnDraftChanged;
        DraftStore.DirtyStateChanged += OnDraftDirtyStateChanged;
        DraftStore.PropertyChanged += OnDraftStorePropertyChanged;

        Output.ExportBusyChanged += OnExportBusyChanged;
        Output.PropertyChanged += OnChildPropertyChanged;
        Cover.PropertyChanged += OnChildPropertyChanged;
        Timing.PropertyChanged += OnChildPropertyChanged;
        Timeline.PropertyChanged += OnChildPropertyChanged;

        Timeline.TimelineVisualStateChanged += OnTimelineVisualStateChanged;
        Timeline.RequestScrollToFrame += OnTimelineRequestScrollToFrame;
        Timeline.RequestScrollToPlayhead += OnTimelineRequestScrollToPlayhead;
        Timeline.VideoPlaybackSourceInvalidated += OnTimelineVideoSourceInvalidated;
        Timeline.AudioWaveformUpdated += OnTimelineAudioWaveformUpdated;
        Timeline.CompositeProxyReady += OnTimelineCompositeProxyReady;
    }

    private void OnTimelineVisualStateChanged() => TimelineVisualStateChanged?.Invoke();
    private void OnTimelineRequestScrollToFrame(TimelineFrame frame) => RequestScrollToFrame?.Invoke(frame);
    private void OnTimelineRequestScrollToPlayhead() => RequestScrollToPlayhead?.Invoke();
    private void OnTimelineVideoSourceInvalidated() => VideoPlaybackSourceInvalidated?.Invoke();
    private void OnTimelineAudioWaveformUpdated() => AudioWaveformUpdated?.Invoke();
    private void OnTimelineCompositeProxyReady(string proxyPath) => CompositeProxyReady?.Invoke(proxyPath);

    private void OnDraftStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
            return;

        switch (e.PropertyName)
        {
            case nameof(EditDraftStore.CurrentDraft):
                OnPropertyChanged(nameof(CurrentDraft));
                break;
            case nameof(EditDraftStore.Evaluation):
                OnPropertyChanged(nameof(DraftEvaluation));
                break;
            case nameof(EditDraftStore.CanUndo):
                OnPropertyChanged(nameof(CanUndo));
                break;
            case nameof(EditDraftStore.CanRedo):
                OnPropertyChanged(nameof(CanRedo));
                break;
            case nameof(EditDraftStore.IsDirty):
                OnPropertyChanged(nameof(IsDraftDirty));
                break;
            case nameof(EditDraftStore.IsClean):
                OnPropertyChanged(nameof(IsDraftClean));
                break;
        }
    }

    private void OnChildPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || string.IsNullOrEmpty(e.PropertyName) || !RelayedChildProperties.Contains(e.PropertyName))
            return;
        OnPropertyChanged(e.PropertyName);
    }

    private void OnDraftDirtyStateChanged()
    {
        if (_disposed)
            return;
        Output.RefreshOutputSummary();
    }

    private void OnExportBusyChanged()
    {
        if (_disposed)
            return;
        DraftStore.NotifyExportBusyChanged();
        Cover.NotifyExportBusyChanged();
        Timing.NotifyExportBusyChanged();
        Timeline.NotifyExportBusyChanged();
    }

    /// <summary>
    /// 按精确 <see cref="EditDraftChangeArea"/> 仅刷新受影响的子 ViewModel 与属性，消除全量广播风暴。
    /// </summary>
    private void OnDraftChanged(EditDraftState previous, EditDraftState current, EditDraftChangeArea areas)
    {
        if (_disposed)
            return;

        if (!Output.IsExportInProgress)
            Output.ClearCompletionBannerIfIdle();

        bool isFull = areas == EditDraftChangeArea.All;

        if (isFull || areas.HasFlag(EditDraftChangeArea.Output))
            Output.SyncSelectorsFromDraft();

        if (isFull || areas.HasFlag(EditDraftChangeArea.Audio))
            Timeline.SyncAudioControlsFromDraft();

        if (isFull || areas.HasFlag(EditDraftChangeArea.TimelineClips) || areas.HasFlag(EditDraftChangeArea.Video))
        {
            Timeline.SyncPhotoMotionFrames();
            OnPropertyChanged(nameof(IsImageSequenceDocument));
            OnPropertyChanged(nameof(HasEffectiveMotionVideo));
            OnPropertyChanged(nameof(HasEffectiveLivePhoto));
            OnPropertyChanged(nameof(IsComposingLivePhoto));
            OnPropertyChanged(nameof(IsVideoRowVisible));
            OnPropertyChanged(nameof(CanPlayLivePhoto));
            OnPropertyChanged(nameof(TotalFileSizeDisplay));
            OnPropertyChanged(nameof(CurrentVideoStatusText));
            OnPropertyChanged(nameof(VideoResolutionAndCodecDetail));
            OnPropertyChanged(nameof(VideoTimingAndRateDetail));
            OnPropertyChanged(nameof(VideoSizeAndBitrateDetail));
            OnPropertyChanged(nameof(HasAudioTrack));
            OnPropertyChanged(nameof(HasNoAudioNotice));
            OnPropertyChanged(nameof(VideoInfoLine));
            OnPropertyChanged(nameof(ProtocolLine));
            OnPropertyChanged(nameof(ShortProtocolBadgeText));
            OnPropertyChanged(nameof(ProtocolMorphologyBadgeText));
            OnPropertyChanged(nameof(TimelineInfo));
            OnPropertyChanged(nameof(FpsDisplayText));
            Diagnostics.NotifyCompanionChanged();
        }

        if (isFull || areas.HasFlag(EditDraftChangeArea.Cover))
        {
            OnPropertyChanged(nameof(HasExplicitCoverImage));
            OnPropertyChanged(nameof(IsUsingVideoFrameAsCover));
            OnPropertyChanged(nameof(HasEffectiveCoverPhoto));
            OnPropertyChanged(nameof(HasEffectiveLivePhoto));
            OnPropertyChanged(nameof(IsComposingLivePhoto));
            OnPropertyChanged(nameof(IsPhotoRowVisible));
            OnPropertyChanged(nameof(TotalFileSizeDisplay));
            NotifyDocumentDimensionPropertiesChanged();
            Timeline.SyncTimelineCoverMarkersFromDraft();
            Cover.NotifyCoverActions();
            Cover.RefreshCoverSlotThumbnails();
            PhotoInfo.NotifyCoverAndTimingSummaryChanged();
            Diagnostics.NotifyCompanionChanged();
        }

        if (isFull || areas.HasFlag(EditDraftChangeArea.Transform))
        {
            NotifyTransformPropertiesChanged();
            Cover.NotifyCoverActions();
        }

        if (isFull || areas.HasFlag(EditDraftChangeArea.Metadata) || areas.HasFlag(EditDraftChangeArea.Privacy))
            PhotoInfo.Refresh();

        if (isFull || areas.HasFlag(EditDraftChangeArea.TimelineClips) || areas.HasFlag(EditDraftChangeArea.Audio))
            Timeline.RefreshTimelineAndCanvasBindings();
        else if (areas.HasFlag(EditDraftChangeArea.Timing))
            Timing.NotifyTimingChanged(force: true);

        if (isFull || areas.HasFlag(EditDraftChangeArea.Video))
        {
            OnPropertyChanged(nameof(IsOriginalCoverAvailable));
            OnPropertyChanged(nameof(ShowOriginalCoverThumbnailButton));
            Timeline.RefreshFilmstripThumbnail();
            Timeline.ScheduleTimelineSyncForDraftVideo();
        }

        Output.RefreshOutputSummary();
    }

    private void OnGlobalSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.IsTestToolsVisible))
            RunOnUi(() => OnPropertyChanged(nameof(IsDebugSamplesVisible)));
        else if (e.PropertyName == nameof(SettingsViewModel.ShowTimelineButtonLabels))
            RunOnUi(() => OnPropertyChanged(nameof(ShowTimelineButtonLabels)));
        else if (e.PropertyName is nameof(SettingsViewModel.IsGeoLocationEnabled) or nameof(SettingsViewModel.GeoLocationRegionIndex))
            RunOnUi(() => PhotoInfo.RefreshPhotoAddress(force: true));
    }

    private void OnLanguageChanged(object? sender, string language)
    {
        RunOnUi(() =>
        {
            Output.NotifyLanguageChanged();
            Timing.NotifyLanguageChanged();
            Cover.NotifyLanguageChanged();
            PhotoInfo.NotifyLanguageChanged();
            Diagnostics.NotifyLanguageChanged();
            Timeline.NotifyLanguageChanged();
            OnPropertyChanged(nameof(ShortProtocolBadgeText));
            OnPropertyChanged(nameof(ProtocolMorphologyBadgeText));
            OnPropertyChanged(nameof(ProtocolLine));
            OnPropertyChanged(nameof(CurrentVideoStatusText));
            OnPropertyChanged(nameof(PhotoFormatAndSizeDetail));
            OnPropertyChanged(nameof(VideoTimingAndRateDetail));
            OnPropertyChanged(nameof(ContainerStructureDetail));
            OnPropertyChanged(nameof(DraftTransformSummaryText));
            Timeline.NotifyTimelineVisualChanged();
        });
    }

    // ══════════════════════════════════════════════════════════════
    //  工作台布局与全局开关
    // ══════════════════════════════════════════════════════════════

    public bool IsDebugSamplesVisible => SettingsViewModel.Instance.IsTestToolsVisible && QuickSamples.Count > 0;
    public bool ShowTimelineButtonLabels => SettingsViewModel.Instance.ShowTimelineButtonLabels;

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

    [ObservableProperty] private bool _isInspectorOpen = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMaximizedFramePositionVisible))]
    [NotifyPropertyChangedFor(nameof(ShowTimelineWorkspace))]
    private bool _isCanvasMaximized;

    public bool IsMaximizedFramePositionVisible => IsCanvasMaximized && Timeline.HasSelectedTimelineFrame;
    public bool ShowTimelineWorkspace => !IsCanvasMaximized;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanvasZoomPercentText))]
    private double _canvasZoomScale = 1.0;

    public string CanvasZoomPercentText => $"{Math.Round(CanvasZoomScale * 100.0):F0}%";

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (SetProperty(ref _isMuted, value))
                AppSettingsService.SetValue("IsLivePhotoMuted", value);
        }
    }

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
    //  当前文档会话状态
    // ══════════════════════════════════════════════════════════════

    [ObservableProperty] private EditDocument? _currentDocument;
    [ObservableProperty] private EditSessionState _sessionState = EditSessionState.Closed;
    [ObservableProperty] private bool _isOpeningMedia;
    [ObservableProperty] private bool _isPreviewLoading;

    public bool HasDocument => CurrentDocument != null;
    public bool ShowEmptyState => !HasDocument;

    public bool IsOriginalCoverAvailable =>
        CurrentDocument is { OriginalKeyPhoto: { TimestampUs: >= 0 } orig } doc &&
        (doc.SourceProtocol == SourceProtocol.OppoLivePhoto ||
         (doc.SourceProtocol is SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile &&
          doc.CurrentKeyPhoto is { } cur && cur.TimestampUs != orig.TimestampUs)) &&
        CurrentDraft.ReplacedVideoPath == null &&
        Timeline.OriginalCoverFrameIndex >= 0;

    public bool ShowOriginalCoverThumbnailButton =>
        IsOriginalCoverAvailable &&
        CurrentDocument?.SourceProtocol == SourceProtocol.OppoLivePhoto;

    partial void OnCurrentDocumentChanged(EditDocument? value)
    {
        if (_disposed)
            return;

        Output.ClearCompletionBannerIfIdle();

        if (value != null && SessionState == EditSessionState.Loading)
        {
            DraftStore.AttachDocument(value);
            NotifyDocumentMetadataAndLayoutChanged();
            return;
        }

        Cover.SetShowingCover(false, notify: false);
        Cover.ClearOriginalCoverThumbnail();
        SyncDraftForDocument(value);
        Timeline.ResetForDocumentOpen(value);

        if (value != null && value.MediaKind == EditMediaKind.ImageSequence)
        {
            Timeline.LoadTimelineForImageSequence(value);
        }
        else if (value != null && ((value.IsLivePhoto && value.PairState != EditPairState.MissingVideo) || value.MediaKind == EditMediaKind.Video))
        {
            Timeline.StartLoadForDocument(value);
        }
        else
        {
            Timeline.ResetTimelineCollections();
        }

        NotifyDocumentMetadataAndLayoutChanged();
        Diagnostics.StartForDocument(value);
        RefreshSlotThumbnails();

        if (value != null && SessionState == EditSessionState.Ready && value.MediaKind != EditMediaKind.Video &&
            string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
        {
            Cover.SetShowingCover(true, notify: true);
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, value.PrimaryPath, ResetTransform: true));
        }

        Timeline.NotifyTimelineVisualChanged();
    }

    partial void OnSessionStateChanged(EditSessionState value)
    {
        if (_disposed)
            return;

        NotifyDocumentMetadataAndLayoutChanged();
        Output.RefreshOutputSummary();
        if (value == EditSessionState.Ready && CurrentDocument != null)
            RefreshSlotThumbnails();
    }

    private void SyncDraftForDocument(EditDocument? doc)
    {
        if (doc == null)
        {
            ResetDraftOnClose();
            return;
        }

        bool samePrimary = !string.IsNullOrEmpty(_lastDraftDocumentPath) &&
                           string.Equals(_lastDraftDocumentPath, doc.PrimaryPath, StringComparison.OrdinalIgnoreCase);

        if (!samePrimary || _openingNewWork)
        {
            Timeline.ResetDraftVideoState();
            _openingNewWork = false;
            Cover.ClearCoverSnapshots();
            _lastDraftDocumentPath = doc.PrimaryPath;
            DraftStore.Reset(doc, EditDraftState.CreateInitial(doc));
        }
        else
        {
            DraftStore.AttachDocument(doc);
        }

        Output.RebuildLocalizedTargetSelectors();
        Output.SyncSelectorsFromDraft();
        Output.RefreshOutputSummary();
    }

    private void ResetDraftOnClose()
    {
        Timeline.ResetDraftVideoState();
        Cover.ClearCoverSnapshots();
        _lastDraftDocumentPath = null;
        DraftStore.Reset(null, EditDraftState.CreateInitial());
        Output.RebuildLocalizedTargetSelectors();
        Output.SyncSelectorsFromDraft();
        Output.RefreshOutputSummary();
    }

    // ══════════════════════════════════════════════════════════════
    //  画面旋转与镜像变换
    // ══════════════════════════════════════════════════════════════

    public int DraftRotationDegrees => CurrentDraft.RotationDegrees;
    public bool DraftFlipHorizontal => CurrentDraft.FlipHorizontal;
    public bool HasTransformDraft => DraftRotationDegrees != 0 || DraftFlipHorizontal;
    public bool CanEditTransform => HasDocument && !IsSelectedPairIncomplete;
    public double CanvasRotationAngle => Cover.IsComparingOriginalCover ? 0.0 : DraftRotationDegrees;
    public double CanvasScaleX => Cover.IsComparingOriginalCover ? 1.0 : (DraftFlipHorizontal ? -1.0 : 1.0);

    public string DraftTransformSummaryText
    {
        get
        {
            if (!HasTransformDraft)
                return string.Empty;
            string rot = DraftRotationDegrees != 0 ? $"{DraftRotationDegrees}°" : string.Empty;
            string flip = DraftFlipHorizontal ? ResourceService.GetString("EditPage_TransformFlipLabel") : string.Empty;
            if (!string.IsNullOrEmpty(rot) && !string.IsNullOrEmpty(flip))
                return $"{rot} · {flip}";
            return !string.IsNullOrEmpty(rot) ? rot : flip;
        }
    }

    [RelayCommand]
    public void RotateLeft()
    {
        if (CanEditTransform)
            DraftStore.Commit(CurrentDraft.WithRotationDelta(-90));
    }

    [RelayCommand]
    public void RotateRight()
    {
        if (CanEditTransform)
            DraftStore.Commit(CurrentDraft.WithRotationDelta(90));
    }

    [RelayCommand]
    public void ToggleFlipHorizontal()
    {
        if (CanEditTransform)
            DraftStore.Commit(CurrentDraft.WithToggleFlipHorizontal());
    }

    [RelayCommand]
    public void ResetTransform()
    {
        if (HasTransformDraft)
            DraftStore.Commit(CurrentDraft with { RotationDegrees = 0, FlipHorizontal = false });
    }

    internal void NotifyTransformCanvasChanged()
    {
        OnPropertyChanged(nameof(CanvasRotationAngle));
        OnPropertyChanged(nameof(CanvasScaleX));
    }

    private void NotifyTransformPropertiesChanged()
    {
        OnPropertyChanged(nameof(DraftRotationDegrees));
        OnPropertyChanged(nameof(DraftFlipHorizontal));
        OnPropertyChanged(nameof(HasTransformDraft));
        OnPropertyChanged(nameof(CanEditTransform));
        OnPropertyChanged(nameof(DraftTransformSummaryText));
        NotifyTransformCanvasChanged();
    }

    // ══════════════════════════════════════════════════════════════
    //  打开 / 切换 / 关闭媒体（全部对话框走 IEditorDialogService）
    // ══════════════════════════════════════════════════════════════

    [RelayCommand]
    public async Task PickAndOpenFilesAsync()
    {
        IReadOnlyList<string> picked = await FilePickerService.Instance.PickFilesAsync(
            ResourceService.GetString("EditPage_OpenFilesLabel.Text"),
            [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterLiveMedia"))
            {
                Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp", "*.mov", "*.mp4"]
            }]);

        if (picked.Count > 0)
            await OpenFilesAsync(picked);
    }

    [RelayCommand]
    public async Task CreateFromImagesAsync()
    {
        IReadOnlyList<string> picked = await FilePickerService.Instance.PickFilesAsync(
            ResourceService.GetString("EditPage_PickerCreateFromImagesTitle"),
            [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
            {
                Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"]
            }]);

        if (picked.Count > 0)
            await OpenFilesAsync(picked);
    }

    public async Task<bool> OpenFilesAsync(IReadOnlyList<string> filePaths, CancellationToken ct = default)
    {
        if (filePaths == null || filePaths.Count == 0)
            return false;
        if (IsOpeningMedia || Output.IsExportInProgress)
            return false;

        string? rejected = filePaths.FirstOrDefault(path =>
            !Directory.Exists(path) && !EditOpenPipeline.IsSupportedMedia(Path.GetExtension(path)));
        if (rejected != null)
        {
            EditTimelineViewModel.ShowFrameImageUnavailable(rejected);
            return false;
        }

        RequestStopPlayback();
        IsOpeningMedia = true;
        try
        {
            var candidates = await Task.Run(() => _openPipeline.DiscoverCandidatesAsync(filePaths, ct), ct);
            if (candidates.Count == 0)
            {
                Output.ShowExportGuardError(ResourceService.GetString("EditPage_GuardNoSupportedMedia"));
                return false;
            }

            if (candidates.Count > 1)
            {
                EditorCandidateOption[] options = candidates
                    .Select((candidate, index) => new EditorCandidateOption(
                        Path.GetFileName(candidate.PrimaryPath),
                        !string.IsNullOrWhiteSpace(candidate.MotionPath) ? Path.GetFileName(candidate.MotionPath) : string.Empty,
                        index))
                    .ToArray();
                int? chosenIndex = await _dialogService.ShowCandidatePickerDialogAsync(options, ct);
                if (!chosenIndex.HasValue || chosenIndex.Value < 0 || chosenIndex.Value >= candidates.Count)
                    return false;
                candidates = new[] { candidates[chosenIndex.Value] };
            }

            var first = candidates[0];
            if (first.SequenceImagePaths is { Count: > 0 } images && !await ValidateIncomingImagesAsync(images))
                return false;
            if (!await CanLeaveEditorAsync(ct))
                return false;

            var request = new EditOpenRequest(first.PrimaryPath, first.MotionPath)
            {
                PreInspectedFacts = first.PreInspectedFacts,
                SequenceImagePaths = first.SequenceImagePaths
            };

            Diagnostics.SuggestedCompanionPath = null;
            _openingNewWork = true;
            bool ok = await OpenMediaAsync(request, ct);
            if (ok)
            {
                if (!string.IsNullOrWhiteSpace(first.ComposedVideoPath) && File.Exists(first.ComposedVideoPath))
                {
                    RunOnUi(() => DraftStore.Commit(CurrentDraft.WithReplacedVideo(first.ComposedVideoPath)));
                }
                else if (!string.IsNullOrWhiteSpace(first.SuggestedCompanionPath) && File.Exists(first.SuggestedCompanionPath))
                {
                    RunOnUi(() => Diagnostics.SuggestedCompanionPath = first.SuggestedCompanionPath);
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
        RequestStopPlayback();
        CleanupPlayableTempVideo();

        string ext = Path.GetExtension(request.PrimaryPath);
        if (!IsSupportedImageExtension(ext))
            RunOnUi(() => RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.None)));

        return await _openPipeline.OpenMediaAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<bool> CanLeaveEditorAsync(CancellationToken ct = default)
    {
        if (Output.IsExportInProgress)
            return false;
        if (!DraftStore.IsDirty)
            return true;
        return await _dialogService.ConfirmDiscardUnsavedDraftAsync(DraftStore.PendingChangeCount, ct);
    }

    [RelayCommand]
    private async Task CloseMediaAsync()
    {
        if (await CanLeaveEditorAsync())
            CloseMedia();
    }

    public void CloseMedia()
    {
        RequestStopPlayback();
        _openPipeline.Close();
        Timeline.ResetProxySession();
        Timeline.ResetTimelineCollections();
        CleanupPlayableTempVideo();
        Cover.IsComparingOriginalCover = false;
        Timeline.ResetPlaybackStateOnClose();
        ReleaseSlotThumbnails();

        CurrentDocument = null;
        SessionState = EditSessionState.Closed;
        Diagnostics.SuggestedCompanionPath = null;
        if (IsCanvasMaximized)
        {
            IsCanvasMaximized = false;
            IsInspectorOpen = _inspectorOpenBeforeMaximize;
        }
        ResetDraftOnClose();
        RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.None));
        NotifyDocumentMetadataAndLayoutChanged();
        Timeline.NotifyTimelineVisualChanged();
    }

    public void RefreshCurrentCanvasPreview()
    {
        if (!HasDocument || Timeline.IsTimelinePlaying)
            return;
        if ((Cover.ShowingCover || !Timeline.HasTimelineFrames) && HasEffectiveCoverPhoto)
            Cover.PreviewCover();
        else if (Timeline.HasTimelineFrames)
            Cover.ShowPlayheadFrame();
    }

    public async Task<string?> GetPlayableMotionVideoAsync(EditDocument? doc = null, CancellationToken ct = default)
    {
        doc ??= CurrentDocument;
        if (doc == null)
            return null;

        if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath))
            return File.Exists(CurrentDraft.ReplacedVideoPath) ? CurrentDraft.ReplacedVideoPath : null;

        return await GetOriginalMotionAsync(doc, ct);
    }

    internal async Task<string?> GetOriginalMotionAsync(EditDocument doc, CancellationToken ct)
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
                        doc.PrimaryPath, doc.MotionVideoByteOffset, doc.MotionVideoByteLength, doc.VideoContainer, ct).ConfigureAwait(false)
                    : await LivePhotoVideoExtractor.ExtractVideoAutoAsync(
                        doc.PrimaryPath, doc.MotionVideoByteLength, ct).ConfigureAwait(false);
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

    internal async Task<bool> ValidateIncomingImagesAsync(IReadOnlyList<string> paths)
    {
        string? invalid = await Task.Run(() => paths.FirstOrDefault(path =>
        {
            try { return !File.Exists(path) || MediaImageDecoder.TryProbeImageDimensions(path).Width == 0; }
            catch (Exception) { return true; }
        }));
        if (invalid == null)
            return true;
        EditTimelineViewModel.ShowFrameImageUnavailable(invalid);
        return false;
    }

    internal void RefreshSlotThumbnails()
    {
        if (CurrentDocument == null)
        {
            ReleaseSlotThumbnails();
            return;
        }
        Cover.RefreshCoverSlotThumbnails();
        Timeline.RefreshFilmstripThumbnail();
    }

    private void ReleaseSlotThumbnails()
    {
        Cover.ReleaseCoverThumbnails();
        Timeline.ClearFilmstripThumbnail();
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
            _ = Task.Run(() => { try { if (File.Exists(path)) File.Delete(path); } catch { } });
    }

    // ══════════════════════════════════════════════════════════════
    //  文档派生信息属性
    // ══════════════════════════════════════════════════════════════

    public bool IsSelectedFileVideo => CurrentDocument?.MediaKind == EditMediaKind.Video;
    public bool IsImageSequenceDocument => CurrentDocument?.MediaKind == EditMediaKind.ImageSequence && CurrentDraft.ReplacedVideoPath == null;
    public bool IsSelectedLivePhoto => CurrentDocument?.IsLivePhoto == true;
    public bool IsSelectedPairIncomplete => CurrentDocument?.PairState == EditPairState.MissingVideo;
    public bool IsDualFileDocument => CurrentDocument?.LivePhotoType == LivePhotoType.DualFile && !string.IsNullOrEmpty(CurrentDocument.MotionPath);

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
    public bool IsPhotoRowVisible => HasEffectiveCoverPhoto;
    public bool IsVideoRowVisible => HasEffectiveMotionVideo;
    public bool CanPlayLivePhoto => HasEffectiveMotionVideo;

    public bool HasAudioTrack =>
        !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath)
            ? (Timeline.ReplacedVideoFacts?.HasAudio == true)
            : (CurrentDocument?.HasAudio == true || Timeline.ProbedHasAudio);

    public bool HasNoAudioNotice => HasDocument && IsVideoRowVisible && !HasAudioTrack;

    internal double EffectiveVideoDurationSeconds =>
        Timeline.ReplacedVideoFacts is { DurationSeconds: > 0 } rf
            ? rf.DurationSeconds
            : (Timeline.ProbedDurationUs > 0 ? Timeline.ProbedDurationUs / 1_000_000.0 : (CurrentDocument?.DurationSeconds ?? 0.0));

    internal double EffectiveVideoFps =>
        Timeline.ReplacedVideoFacts is { Fps: > 0 } rf
            ? rf.Fps
            : (Timeline.ProbedFps > 0 ? Timeline.ProbedFps : (CurrentDocument?.FrameRate ?? 0.0));

    internal (uint Width, uint Height) EffectivePhotoDimensions =>
        !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath)
            ? PhotoInfo.ReplacementPhotoSize
            : CurrentDraft.SelectedCoverFrameIndex.HasValue
                ? (Timeline.ProbedVideoWidth, Timeline.ProbedVideoHeight)
                : (CurrentDocument?.Width is > 0 and uint width ? width : Timeline.ProbedCoverWidth,
                   CurrentDocument?.Height is > 0 and uint height ? height : Timeline.ProbedCoverHeight);

    public string PhotoFileName
    {
        get
        {
            if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath))
                return string.Empty;
            string fileName = Path.GetFileName(CurrentDocument.PrimaryPath);
            bool isDual = CurrentDocument.LivePhotoType == LivePhotoType.DualFile;
            string? vidExt = !string.IsNullOrEmpty(CurrentDocument.MotionPath) ? Path.GetExtension(CurrentDocument.MotionPath) : null;
            return isDual && !string.IsNullOrEmpty(vidExt) ? $"{fileName} + {vidExt.ToUpperInvariant()}" : fileName;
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
            string? vidName = !string.IsNullOrEmpty(CurrentDocument.MotionPath) ? Path.GetFileName(CurrentDocument.MotionPath) : null;
            return isDual && !string.IsNullOrEmpty(vidName) ? $"{fileName} + {vidName}" : fileName;
        }
    }

    public string ShortProtocolBadgeText
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;
            if (IsImageSequenceDocument)
                return ResourceService.GetString("EditPage_ImageSequenceBadge");
            if (IsComposingLivePhoto)
                return ResourceService.GetString("EditPage_ComposingLiveBadge");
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
            string form = ResourceService.GetString(
                CurrentDocument.LivePhotoType == LivePhotoType.DualFile ? "EditPage_BadgeDualFile" : "EditPage_BadgeSingleFile");
            return $"{vendor} · {form}";
        }
    }

    public string ProtocolMorphologyBadgeText
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;
            if (IsComposingLivePhoto) return ResourceService.GetString("EditPage_MorphologyComposed");
            if (IsSelectedFileVideo) return ResourceService.GetString("EditPage_MorphologyVideo");
            if (!IsSelectedLivePhoto) return ResourceService.GetString("EditPage_MorphologyPhoto");
            return ResourceService.GetString(
                CurrentDocument.LivePhotoType == LivePhotoType.DualFile ? "EditPage_BadgeDualFile" : "EditPage_BadgeSingleFile");
        }
    }

    public string TotalFileSizeDisplay
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;
            long totalBytes = ComputeEffectiveTotalBytes(CurrentDocument, CurrentDraft);
            return totalBytes > 0 ? FileSizeFormatter.Format(totalBytes) : string.Empty;
        }
    }

    internal static long ComputeEffectiveTotalBytes(EditDocument doc, EditDraftState draft)
    {
        long totalBytes = 0;
        try
        {
            static long TryFileLength(string? path) =>
                !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? new FileInfo(path).Length : 0L;

            bool hasReplacedCover = !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath) && File.Exists(draft.ReplacedCoverPath);
            bool hasReplacedVideo = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath) && File.Exists(draft.ReplacedVideoPath);

            if (doc.MediaKind == EditMediaKind.Video)
            {
                string effectiveVideo = hasReplacedVideo ? draft.ReplacedVideoPath! : doc.PrimaryPath;
                totalBytes += TryFileLength(effectiveVideo);
                if (hasReplacedCover)
                    totalBytes += TryFileLength(draft.ReplacedCoverPath);
            }
            else if (doc.HasEmbeddedMotionVideo)
            {
                if (!hasReplacedCover && !hasReplacedVideo)
                {
                    totalBytes += TryFileLength(doc.PrimaryPath);
                }
                else
                {
                    long primaryLen = TryFileLength(doc.PrimaryPath);
                    long embeddedVideoBytes = Math.Min(primaryLen, Math.Max(0L, doc.MotionVideoByteLength));
                    long originalStillBytes = Math.Max(0L, primaryLen - embeddedVideoBytes);

                    totalBytes += hasReplacedCover ? TryFileLength(draft.ReplacedCoverPath) : originalStillBytes;
                    totalBytes += hasReplacedVideo ? TryFileLength(draft.ReplacedVideoPath) : embeddedVideoBytes;
                }
            }
            else
            {
                string? effectiveCover = hasReplacedCover ? draft.ReplacedCoverPath : doc.PrimaryPath;
                string? effectiveMotion = hasReplacedVideo ? draft.ReplacedVideoPath : doc.MotionPath;
                totalBytes += TryFileLength(effectiveCover);
                if (!string.IsNullOrWhiteSpace(effectiveMotion) &&
                    !string.Equals(effectiveMotion, effectiveCover, StringComparison.OrdinalIgnoreCase))
                {
                    totalBytes += TryFileLength(effectiveMotion);
                }
            }
        }
        catch { }
        return totalBytes;
    }

    public string PhotoResolutionDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready || !HasEffectiveCoverPhoto)
                return string.Empty;
            var (w, h) = EffectivePhotoDimensions;
            if (w == 0 || h == 0)
                return ResourceService.GetString("EditPage_InfoUnknown");
            return $"{w} × {h} · {FormatAspectRatio(w, h)}";
        }
    }

    public string PhotoPixelCountDetail
    {
        get
        {
            var (width, height) = EffectivePhotoDimensions;
            double pixels = (double)width * height;
            return pixels > 0
                ? LocalizationService.Instance.Format("EditPage_InfoPhotoPixels", pixels / 1_000_000d, pixels / 10_000d)
                : string.Empty;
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
                return ResourceService.GetString("EditPage_VideoFrameCoverHint");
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
            var rf = Timeline.ReplacedVideoFacts;
            uint vw = rf?.Width > 0 ? rf.Width : (CurrentDocument.VideoWidth > 0 ? CurrentDocument.VideoWidth : (Timeline.ProbedVideoWidth > 0 ? Timeline.ProbedVideoWidth : (IsSelectedFileVideo ? CurrentDocument.Width : 0)));
            uint vh = rf?.Height > 0 ? rf.Height : (CurrentDocument.VideoHeight > 0 ? CurrentDocument.VideoHeight : (Timeline.ProbedVideoHeight > 0 ? Timeline.ProbedVideoHeight : (IsSelectedFileVideo ? CurrentDocument.Height : 0)));
            if (vw > 0 && vh > 0) parts.Add($"{vw} × {vh}");
            var codec = rf != null ? rf.Codec : CurrentDocument.VideoCodec;
            if (codec != VideoCodec.Unknown)
                parts.Add(codec switch { VideoCodec.H264 => "H.264", VideoCodec.Hevc => "H.265", _ => codec.ToString() });
            var container = rf != null ? rf.Container : CurrentDocument.VideoContainer;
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
            int frameCount = Timeline.TimelineFrames.Count > 0 ? Timeline.TimelineFrames.Count : CurrentDocument.TotalFrames;
            if (frameCount > 0) parts.Add(ResourceService.Format("EditPage_FramesCountFmt", frameCount));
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
            return dur > 0.05 ? $"{sizeText} · {(bytes * 8.0) / dur / 1_000_000.0:F1} Mbps" : sizeText;
        }
    }

    public string ContainerStructureDetail
    {
        get
        {
            if (CurrentDocument == null || SessionState != EditSessionState.Ready)
                return string.Empty;
            if (CurrentDocument.LivePhotoType == LivePhotoType.DualFile)
            {
                return ResourceService.GetString(CurrentDocument.IsPairComplete
                    ? "EditPage_ContainerDualComplete"
                    : "EditPage_ContainerDualMissing");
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
            var rf = Timeline.ReplacedVideoFacts;
            uint vw = rf?.Width > 0 ? rf.Width : (CurrentDocument.VideoWidth > 0 ? CurrentDocument.VideoWidth : (Timeline.ProbedVideoWidth > 0 ? Timeline.ProbedVideoWidth : (IsSelectedFileVideo ? CurrentDocument.Width : 0)));
            uint vh = rf?.Height > 0 ? rf.Height : (CurrentDocument.VideoHeight > 0 ? CurrentDocument.VideoHeight : (Timeline.ProbedVideoHeight > 0 ? Timeline.ProbedVideoHeight : (IsSelectedFileVideo ? CurrentDocument.Height : 0)));
            if (vw > 0 && vh > 0) parts.Add($"{vw} × {vh}");
            long bytes = ResolveMotionVideoByteLength(CurrentDocument);
            if (bytes > 0) parts.Add(FileSizeFormatter.Format(bytes));
            var codec = rf != null ? rf.Codec : CurrentDocument.VideoCodec;
            if (codec != VideoCodec.Unknown)
                parts.Add(codec switch { VideoCodec.H264 => "H.264", VideoCodec.Hevc => "H.265", _ => codec.ToString() });
            double dur = EffectiveVideoDurationSeconds;
            if (!Timing.ShowPlaybackRate && dur > 0) parts.Add($"{dur:F2}s");
            return string.Join(" · ", parts);
        }
    }

    public string ProtocolLine =>
        CurrentDocument != null && SessionState == EditSessionState.Ready
            ? (IsImageSequenceDocument
                ? ResourceService.GetString("EditPage_ProtocolImageSequenceLine")
                : (IsComposingLivePhoto
                    ? ResourceService.GetString("EditPage_ProtocolComposedLine")
                    : (IsSelectedFileVideo
                        ? ResourceService.GetString("EditPage_ProtocolStandaloneVideo")
                        : GetRebuiltProtocolName(CurrentDocument.SourceProtocol))))
            : string.Empty;

    public string CurrentVideoStatusText
    {
        get
        {
            if (!HasEffectiveMotionVideo)
                return string.Empty;
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath))
            {
                string vidName = Path.GetFileName(CurrentDraft.ReplacedVideoPath);
                if (Timing.ShowPlaybackRate) return vidName;
                if (Timeline.ReplacedVideoFacts is { DurationSeconds: > 0 } rf)
                    return $"{vidName} · {rf.DurationSeconds:F2}s";
                return ResourceService.Format("EditPage_VideoReplacedStatus", vidName);
            }
            if (IsImageSequenceDocument ||
                (CurrentDraft.VideoClips.Count > 0 && CurrentDraft.VideoClips.All(c => c.Kind == TimelineClipKind.ExternalImage)))
            {
                if (Timing.ShowPlaybackRate)
                    return ResourceService.GetString("EditPage_TimingRhythmSequence");
                return ResourceService.Format(
                    "EditPage_VideoStatusImageSequenceFmt",
                    Timeline.EffectiveVideoClips.Count,
                    Timeline.EffectiveTimelineDurationUs / 1_000_000.0);
            }
            return !string.IsNullOrEmpty(VideoInfoLine)
                ? VideoInfoLine
                : ResourceService.GetString("EditPage_VideoUnchangedStatus");
        }
    }

    public string TimelineInfo =>
        CurrentDocument != null && SessionState == EditSessionState.Ready && EffectiveVideoDurationSeconds > 0
            ? $"{EffectiveVideoDurationSeconds:F2}s"
            : string.Empty;

    public string FpsDisplayText =>
        CurrentDocument != null && SessionState == EditSessionState.Ready && EffectiveVideoFps > 0
            ? $"{EffectiveVideoFps:F0} fps"
            : string.Empty;

    internal void NotifyCurrentVideoStatusChanged() => OnPropertyChanged(nameof(CurrentVideoStatusText));
    internal void NotifyTimelineCollectionStateChanged() => OnPropertyChanged(nameof(IsMaximizedFramePositionVisible));

    internal void NotifyDocumentDimensionPropertiesChanged()
    {
        OnPropertyChanged(nameof(PhotoResolutionDetail));
        OnPropertyChanged(nameof(PhotoPixelCountDetail));
        OnPropertyChanged(nameof(PhotoFormatAndSizeDetail));
    }

    internal void NotifyDocumentMetadataAndLayoutChanged()
    {
        PhotoInfo.Refresh();
        Diagnostics.NotifyDocumentStateChanged();
        Cover.NotifyCoverActions();
        Timing.NotifyCanvasFitChanged();
        Output.RefreshOutputSummary();
        NotifyTransformPropertiesChanged();

        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(IsOriginalCoverAvailable));
        OnPropertyChanged(nameof(ShowOriginalCoverThumbnailButton));
        OnPropertyChanged(nameof(IsSelectedFileVideo));
        OnPropertyChanged(nameof(IsImageSequenceDocument));
        OnPropertyChanged(nameof(IsSelectedLivePhoto));
        OnPropertyChanged(nameof(IsSelectedPairIncomplete));
        OnPropertyChanged(nameof(IsDualFileDocument));
        OnPropertyChanged(nameof(HasExplicitCoverImage));
        OnPropertyChanged(nameof(IsUsingVideoFrameAsCover));
        OnPropertyChanged(nameof(HasEffectiveCoverPhoto));
        OnPropertyChanged(nameof(HasEffectiveMotionVideo));
        OnPropertyChanged(nameof(HasEffectiveLivePhoto));
        OnPropertyChanged(nameof(IsComposingLivePhoto));
        OnPropertyChanged(nameof(IsPhotoRowVisible));
        OnPropertyChanged(nameof(IsVideoRowVisible));
        OnPropertyChanged(nameof(CanPlayLivePhoto));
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
        OnPropertyChanged(nameof(HasAudioTrack));
        OnPropertyChanged(nameof(HasNoAudioNotice));
        OnPropertyChanged(nameof(ContainerStructureDetail));
        OnPropertyChanged(nameof(PhotoInfoLine));
        OnPropertyChanged(nameof(VideoInfoLine));
        OnPropertyChanged(nameof(ProtocolLine));
        OnPropertyChanged(nameof(CurrentVideoStatusText));
        OnPropertyChanged(nameof(TimelineInfo));
        OnPropertyChanged(nameof(FpsDisplayText));
    }

    // ══════════════════════════════════════════════════════════════
    //  IEditExportProgressNotifier 转发至 Output
    // ══════════════════════════════════════════════════════════════

    void IEditExportProgressNotifier.NotifyBegin(string progressText, string? progressPrefix) =>
        Output.NotifyBegin(progressText, progressPrefix);

    void IEditExportProgressNotifier.NotifyProgress(int completed, int total) =>
        Output.NotifyProgress(completed, total);

    void IEditExportProgressNotifier.NotifyComplete(string completionText, string? outputDir) =>
        Output.NotifyComplete(completionText, outputDir);

    void IEditExportProgressNotifier.NotifyFailure(string failureText, string errorMessage, string? outputDir) =>
        Output.NotifyFailure(failureText, errorMessage, outputDir);

    void IEditExportProgressNotifier.NotifyWarning(string message, string? outputDir) =>
        Output.NotifyWarning(message, outputDir);

    void IEditExportProgressNotifier.NotifyGuardError(string errorText) =>
        Output.NotifyGuardError(errorText);

    void IEditExportProgressNotifier.NotifyFinalize() =>
        Output.NotifyFinalize();

    // ══════════════════════════════════════════════════════════════
    //  辅助方法与安全资源释放
    // ══════════════════════════════════════════════════════════════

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
        if (doc.LivePhotoType != LivePhotoType.DualFile &&
            doc.HasEmbeddedMotionVideo &&
            doc.MotionVideoByteLength > 0)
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

    public void Cleanup()
    {
        if (_disposed)
            return;
        _disposed = true;

        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        SettingsViewModel.Instance.PropertyChanged -= OnGlobalSettingsPropertyChanged;
        _openPipeline.DocumentChanged -= _onOpenDocumentChanged;
        _openPipeline.SessionStateChanged -= _onOpenSessionStateChanged;

        DraftStore.DraftChanged -= OnDraftChanged;
        DraftStore.DirtyStateChanged -= OnDraftDirtyStateChanged;
        DraftStore.PropertyChanged -= OnDraftStorePropertyChanged;

        Output.ExportBusyChanged -= OnExportBusyChanged;
        Output.PropertyChanged -= OnChildPropertyChanged;
        Cover.PropertyChanged -= OnChildPropertyChanged;
        Timing.PropertyChanged -= OnChildPropertyChanged;
        Timeline.PropertyChanged -= OnChildPropertyChanged;

        Timeline.TimelineVisualStateChanged -= OnTimelineVisualStateChanged;
        Timeline.RequestScrollToFrame -= OnTimelineRequestScrollToFrame;
        Timeline.RequestScrollToPlayhead -= OnTimelineRequestScrollToPlayhead;
        Timeline.VideoPlaybackSourceInvalidated -= OnTimelineVideoSourceInvalidated;
        Timeline.AudioWaveformUpdated -= OnTimelineAudioWaveformUpdated;
        Timeline.CompositeProxyReady -= OnTimelineCompositeProxyReady;

        _openPipeline.Close();
        PhotoInfo.Dispose();
        Diagnostics.Dispose();
        Cover.Dispose();
        Timeline.Dispose();
        Output.Dispose();
        CleanupPlayableTempVideo();

        CurrentDocument = null;
        SessionState = EditSessionState.Closed;
    }

    public void Dispose() => Cleanup();
}
