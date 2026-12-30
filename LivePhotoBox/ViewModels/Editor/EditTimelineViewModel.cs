using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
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
using LivePhotoBox.Services.Editor;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 编辑页时间轴核心子 ViewModel：管理视频/音频片段投影缓存、播放头、逐帧网格、
/// <see cref="TimelineFrameCacheService"/>、<see cref="TimelinePreviewProxyService"/> 与视频重载。
/// 严格执行 Owned-CTS 生命周期、注入式 <see cref="IUiDispatcher"/> 回调以及通知先于释放的缩略图租约。
/// </summary>
public sealed partial class EditTimelineViewModel : ObservableObject, IDisposable
{
    private readonly EditViewModel _host;
    private readonly EditDraftStore _draftStore;
    private readonly IUiDispatcher _dispatcher;
    private readonly IEditorDialogService _dialogService;
    private readonly TimelineFrameCacheService _frameCache = new();
    private readonly TimelinePreviewProxyService _previewProxyService = new();
    private readonly EditThumbnailLeaseBox<TimelineFrameCacheService.FilmstripBitmapLease> _filmstripThumbBox;

    private readonly Action _onFilmstripUpdated;
    private readonly Action<IReadOnlyList<float>> _onWaveformUpdated;

    private CancellationTokenSource? _timelineCts;
    private CancellationTokenSource? _videoTimelineReloadCts;
    private string? _loadedTimelineVideoPath;
    private string? _loadingTimelineVideoPath;
    private long? _replacedVideoDurationUs;
    private VideoFacts? _replacedVideoFacts;
    private string? _activePlayableVideoPath;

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
    private long[] _cachedFrameStartUs = Array.Empty<long>();
    private int _cachedCurrentCoverFrameIndex = -1;
    private int _cachedOriginalCoverFrameIndex = -1;
    private bool _cachedHasOriginalPhotoFrame;
    private bool _suppressTimelineCollectionNotifications;

    private Guid? _selectedVideoClipId;
    private Guid? _selectedAudioClipId;
    private readonly HashSet<Guid> _selectedVideoClipIds = new();
    private readonly HashSet<Guid> _selectedAudioClipIds = new();
    private Guid? _videoSelectionAnchorClipId;
    private Guid? _audioSelectionAnchorClipId;
    private long _playheadEffectiveUs;
    private long _playheadEffectiveFrameEndUs;
    private bool _hasUserMovedPlayheadSinceOpen;

    private TimelineProjection _cachedProjection = TimelineProjection.Empty;
    private ImmutableList<TimelineVideoClip>? _projectedVideoClips;
    private ImmutableList<TimelineAudioClip>? _projectedAudioClips;
    private ImmutableList<TimelineVideoClip> _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
    private ImmutableList<TimelineAudioClip> _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
    private long _defaultClipsDurationUs;
    private bool _defaultClipsHasAudio;

    private bool _previewProxyHooked;
    private bool _isPreviewProxyRendering;
    private EditDocument? _cachedProxyLookupDocument;
    private EditDraftState? _cachedProxyLookupDraft;
    private string? _cachedProxyLookupSource;
    private string? _cachedProxyLookupResult;
    private bool _cachedProxyLookupHasResult;

    private int? _previewVolumePercent;
    private bool _isSyncingAudioDraft;

    private ImmutableList<TimelineVideoClip>? _liveTrimPreviewVideos;
    private ImmutableList<TimelineAudioClip>? _liveTrimPreviewAudios;
    private ImmutableList<TimelineVideoClip>? _trimBaselineVideos;
    private ImmutableList<TimelineAudioClip>? _trimBaselineAudios;
    private LiveEdgeTrimState? _liveEdgeTrimState;
    private TimelineProjection? _cachedLiveTrimProjection;

    private bool _isFrameGridMode;
    private readonly HashSet<int> _selectedFrameSliceIndices = new();
    private int _primarySelectedSliceIndex = -1;
    private int _anchorSelectedSliceIndex = -1;
    private Guid? _frameContextGroup;
    private Guid? _rememberedAudio;
    private long _rememberedAudioTime;
    private EditDraftState? _rememberedDraft;
    private bool _isLoopPlaybackEnabled = AppSettingsService.GetValue("IsLivePhotoLoopPlayback", true);
    private volatile bool _disposed;

    [ObservableProperty] private bool _isTimelinePlaying;
    [ObservableProperty] private double _playbackCurrentSeconds;
    [ObservableProperty] private double _playbackDurationSeconds;
    [ObservableProperty] private TimelineState _timelineState = TimelineState.NotLoaded;
    [ObservableProperty] private bool _hasTimelineFrames;
    [ObservableProperty] private bool _isTimelineLoading;
    [ObservableProperty] private TimelineFrame? _selectedTimelineFrame;
    [ObservableProperty] private string _currentFramePositionText = string.Empty;
    [ObservableProperty] private bool _draftRemoveAudio;

    public EditTimelineViewModel(
        EditViewModel host,
        EditDraftStore draftStore,
        IUiDispatcher dispatcher,
        IEditorDialogService dialogService)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _draftStore = draftStore ?? throw new ArgumentNullException(nameof(draftStore));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _dialogService = dialogService ?? throw new ArgumentNullException(nameof(dialogService));

        _filmstripThumbBox = new EditThumbnailLeaseBox<TimelineFrameCacheService.FilmstripBitmapLease>(
            lease => lease.Bitmap,
            () =>
            {
                OnPropertyChanged(nameof(CurrentVideoThumbnail));
                OnPropertyChanged(nameof(HasCurrentVideoThumbnail));
            });

        _onFilmstripUpdated = () =>
            RunOnUi(() =>
            {
                RefreshFilmstripThumbnail();
                _host.Cover.RefreshCoverFrameThumbnail();
                NotifyTimelineVisualChanged();
            });

        _onWaveformUpdated = _ =>
            RunOnUi(() =>
            {
                AudioWaveformUpdated?.Invoke();
                NotifyTimelineVisualChanged();
            });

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
            _host.NotifyTimelineCollectionStateChanged();
            _host.Cover.NotifyCoverSelection();
            NotifyTimelineVisualChanged();
        };
    }

    private EditDraftState CurrentDraft => _draftStore.CurrentDraft;
    private EditDocument? CurrentDocument => _host.CurrentDocument;
    private bool HasDocument => _host.HasDocument;
    private bool HasEffectiveMotionVideo => _host.HasEffectiveMotionVideo;
    private bool IsExportInProgress => _host.Output.IsExportInProgress;

    public TimelineFrameCacheService FrameCache => _frameCache;
    public ObservableCollection<TimelineFrame> TimelineFrames { get; } = new();
    public IReadOnlyList<float> AudioWaveformPeaks => _frameCache.AudioWaveformPeaks;

    public event Action? TimelineVisualStateChanged;
    public event Action<TimelineFrame>? RequestScrollToFrame;
    public event Action? RequestScrollToPlayhead;
    public event Action? VideoPlaybackSourceInvalidated;
    public event Action? AudioWaveformUpdated;
    public event Action<string>? CompositeProxyReady;

    public bool IsPreviewProxyRendering => _isPreviewProxyRendering;
    public string? ActivePlayableVideoPath => _activePlayableVideoPath;
    internal VideoFacts? ReplacedVideoFacts => _replacedVideoFacts;
    internal long? ReplacedVideoDurationUs => _replacedVideoDurationUs;
    internal long ProbedDurationUs => _probedDurationUs;
    internal double ProbedFps => _probedFps;
    internal bool ProbedHasAudio => _probedHasAudio;
    internal int ProbedVideoRotation => _probedVideoRotation;
    internal uint ProbedVideoWidth => _probedVideoWidth;
    internal uint ProbedVideoHeight => _probedVideoHeight;
    internal uint ProbedCoverWidth => _probedCoverWidth;
    internal uint ProbedCoverHeight => _probedCoverHeight;
    internal string? LoadedTimelineVideoPath => _loadedTimelineVideoPath;

    public Bitmap? CurrentVideoThumbnail => HasEffectiveMotionVideo ? _filmstripThumbBox.Bitmap : null;
    public bool HasCurrentVideoThumbnail => CurrentVideoThumbnail != null;

    public bool IsLoopPlaybackEnabled
    {
        get => _isLoopPlaybackEnabled;
        set
        {
            if (SetProperty(ref _isLoopPlaybackEnabled, value))
                AppSettingsService.SetValue("IsLivePhotoLoopPlayback", value);
        }
    }

    internal void SetLoopPlaybackSilent(bool value)
    {
        _isLoopPlaybackEnabled = value;
        OnPropertyChanged(nameof(IsLoopPlaybackEnabled));
    }

    partial void OnIsTimelinePlayingChanged(bool value)
    {
        if (value)
            _host.Cover.SetShowingCover(false, notify: false);
        RefreshTimelineAndCanvasBindings();
    }

    partial void OnHasTimelineFramesChanged(bool value)
    {
        _host.Cover.NotifyPreviewKind();
        _host.Cover.NotifyCoverSelection();
        _host.Output.RefreshOutputSummary();
        NotifyTimelineVisualChanged();
    }

    partial void OnSelectedTimelineFrameChanged(TimelineFrame? value)
    {
        RefreshSelectionAndPlayheadBindings();
    }

    partial void OnDraftRemoveAudioChanged(bool value)
    {
        if (!_isSyncingAudioDraft)
            _draftStore.Commit(CurrentDraft.WithAudio(CurrentDraft.VolumePercent, value));
        OnPropertyChanged(nameof(CanAdjustExportVolume));
        NotifyTimelineAudioControls();
        NotifyTimelineVisualChanged();
    }

    public int PlayheadFrameIndex => _playheadFrameIndex;
    public long PlayheadTimestampUs => _playheadTimestampUs;
    public long PlayheadEffectiveUs => _playheadEffectiveUs;
    public long PlayheadEffectiveFrameEndUs => _playheadEffectiveFrameEndUs;
    public bool HasUserMovedPlayheadSinceOpen => _hasUserMovedPlayheadSinceOpen;
    public void MarkPlayheadMovedByUser() => _hasUserMovedPlayheadSinceOpen = true;
    internal void ResetPlayheadFrameEndCache() => _playheadEffectiveFrameEndUs = -1;

    public bool HasSelectedTimelineFrame => SelectedTimelineFrame != null;
    public bool HasOriginalPhotoFrame => _cachedHasOriginalPhotoFrame;
    public bool IsGoToOriginalPhotoEnabled => HasOriginalPhotoFrame && HasTimelineFrames;

    public int CurrentCoverFrameIndex => _cachedCurrentCoverFrameIndex;
    public int OriginalCoverFrameIndex => _cachedOriginalCoverFrameIndex;
    public bool ShowCurrentCoverMarker => HasTimelineFrames && CurrentCoverFrameIndex >= 0;
    public bool ShowOriginalCoverMarker => HasTimelineFrames && OriginalCoverFrameIndex >= 0 && OriginalCoverFrameIndex != CurrentCoverFrameIndex;

    public string OriginalCoverMarkerLabel =>
        OriginalCoverFrameIndex >= 0 ? ResourceService.Format("EditPage_TimelineMarkerOriginalFmt", OriginalCoverFrameIndex + 1) : string.Empty;

    public string CurrentCoverMarkerLabel =>
        CurrentCoverFrameIndex >= 0 ? ResourceService.Format("EditPage_TimelineMarkerCurrentFmt", CurrentCoverFrameIndex + 1) : string.Empty;

    public TimelineFrame? PlayheadTimelineFrame =>
        _playheadFrameIndex >= 0 && _playheadFrameIndex < TimelineFrames.Count
            ? TimelineFrames[_playheadFrameIndex]
            : null;

    public long TotalDurationUs
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && _replacedVideoDurationUs is > 0)
                return _replacedVideoDurationUs.Value;
            if (_probedDurationUs > 0)
                return _probedDurationUs;
            if (CurrentDocument is { DurationUs: > 0 } doc)
                return doc.DurationUs;
            if (TimelineFrames.Count > 0)
            {
                long lastUs = TimelineFrames[^1].TimestampUs;
                long stepUs = TimelineFrames.Count > 1
                    ? Math.Max(33_333L, (lastUs - TimelineFrames[0].TimestampUs) / (TimelineFrames.Count - 1))
                    : 33_333L;
                return Math.Max(0L, lastUs + stepUs);
            }
            return 0L;
        }
    }

    public double EffectiveTimelineFps => _host.EffectiveVideoFps > 1.0 ? _host.EffectiveVideoFps : 30.0;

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
                : _host.EffectiveVideoDurationSeconds;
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

    public long[] GetCachedTimelineFrameStartUs() => _cachedFrameStartUs;

    public long[] CollectTimelineFrameStartUs()
    {
        if (_cachedFrameStartUs.Length == TimelineFrames.Count)
            return _cachedFrameStartUs;
        var starts = new long[TimelineFrames.Count];
        for (int i = 0; i < TimelineFrames.Count; i++)
            starts[i] = TimelineFrames[i].TimestampUs;
        _cachedFrameStartUs = starts;
        return starts;
    }

    public int FindNearestTimelineFrameIndex(TimeSpan position)
    {
        if (TimelineFrames.Count == 0)
            return -1;
        long targetUs = Math.Max(0L, position.Ticks / 10L);
        long[] pts = CollectTimelineFrameStartUs();
        return TimelineMath.FindNearestFrameIndex(pts, targetUs);
    }

    public void UpdateEffectivePlaybackPosition(long effectiveUs)
    {
        long maxUs = Math.Max(0L, EffectiveTimelineDurationUs);
        long clampedUs = Math.Clamp(effectiveUs, 0L, maxUs);
        int prevFrameIndex = _playheadFrameIndex;
        string prevTimecode = FormattedCurrentTimecode;

        _playheadEffectiveUs = clampedUs;
        PlaybackCurrentSeconds = clampedUs / 1_000_000.0;
        PlaybackDurationSeconds = maxUs / 1_000_000.0;

        long[] pts = GetCachedTimelineFrameStartUs();
        var mapped = CurrentTimelineProjection.MapTimelineToSource(clampedUs, pts, TotalDurationUs);
        if (mapped.HasValue && mapped.Value.SourceFrameIndex >= 0 && mapped.Value.SourceFrameIndex < TimelineFrames.Count)
        {
            _playheadFrameIndex = mapped.Value.SourceFrameIndex;
            _playheadTimestampUs = TimelineFrames[_playheadFrameIndex].TimestampUs;
        }

        if (_isFrameGridMode && _selectedFrameSliceIndices.Count <= 1 && _playheadFrameIndex != prevFrameIndex)
            EnsurePlayheadSliceSelected();

        OnPropertyChanged(nameof(PlayheadEffectiveUs));
        if (_playheadFrameIndex != prevFrameIndex)
        {
            OnPropertyChanged(nameof(PlayheadFrameIndex));
            OnPropertyChanged(nameof(PlaybackFrameText));
            _host.Cover.NotifyPlayheadTargetCaptionChanged();
        }
        if (!string.Equals(FormattedCurrentTimecode, prevTimecode, StringComparison.Ordinal))
            OnPropertyChanged(nameof(FormattedCurrentTimecode));

        if (!IsTimelinePlaying)
        {
            TimelineFrame? nextTarget = PlayheadTimelineFrame;
            if (!ReferenceEquals(SelectedTimelineFrame, nextTarget))
                SelectedTimelineFrame = nextTarget;
            NotifyTimelineTelemetryChanged();
            NotifyTimelineVisualChanged();
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  预览代理服务（注入式调度器 + ExternalVideoSource 回退 + 活跃路径 Pin）
    // ══════════════════════════════════════════════════════════════

    public void PinActiveProxyPath(string? proxyPath) => _previewProxyService.PinActiveProxyPath(proxyPath);
    public void ClearPinnedProxyPath() => _previewProxyService.ClearPinnedProxyPath();

    private void EnsurePreviewProxyHooked()
    {
        if (_previewProxyHooked)
            return;
        _previewProxyHooked = true;

        _previewProxyService.RenderingStateChanged += rendering =>
        {
            RunOnUi(() =>
            {
                if (_disposed)
                    return;
                if (_isPreviewProxyRendering != rendering)
                {
                    _isPreviewProxyRendering = rendering;
                    OnPropertyChanged(nameof(IsPreviewProxyRendering));
                }
            });
        };

        _previewProxyService.ProxyReady += (_, proxyPath) =>
        {
            RunOnUi(() =>
            {
                if (_disposed)
                    return;
                InvalidateCachedCompositeProxyLookup();
                CompositeProxyReady?.Invoke(proxyPath);
            });
        };
    }

    internal void InvalidateCachedCompositeProxyLookup()
    {
        _cachedProxyLookupDocument = null;
        _cachedProxyLookupDraft = null;
        _cachedProxyLookupSource = null;
        _cachedProxyLookupResult = null;
        _cachedProxyLookupHasResult = false;
    }

    public bool TryGetCachedCompositeProxyPath(out string? proxyPath)
    {
        if (IsLiveTrimPreviewActive)
        {
            proxyPath = null;
            return false;
        }

        string? src = ActivePlayableVideoPath ?? CurrentDraft.ExternalVideoSource;
        EditDraftState draft = CurrentDraft;
        EditDocument? doc = CurrentDocument;
        if (ReferenceEquals(_cachedProxyLookupDocument, doc) &&
            ReferenceEquals(_cachedProxyLookupDraft, draft) &&
            string.Equals(_cachedProxyLookupSource, src, StringComparison.OrdinalIgnoreCase))
        {
            proxyPath = _cachedProxyLookupHasResult ? _cachedProxyLookupResult : null;
            return _cachedProxyLookupHasResult;
        }

        string? cached = null;
        bool found = !string.IsNullOrWhiteSpace(src) &&
                     TimelinePreviewProxyService.NeedsProxy(draft, doc) &&
                     _previewProxyService.TryGetCachedProxy(src, draft, out cached) &&
                     !string.IsNullOrWhiteSpace(cached);
        _cachedProxyLookupDocument = doc;
        _cachedProxyLookupDraft = draft;
        _cachedProxyLookupSource = src;
        _cachedProxyLookupHasResult = found;
        _cachedProxyLookupResult = found ? cached : null;
        proxyPath = _cachedProxyLookupResult;
        return found;
    }

    public async Task<(string? VideoPath, bool IsCompositeProxy)> GetEffectivePlayableVideoForPreviewAsync(CancellationToken ct = default)
    {
        EnsurePreviewProxyHooked();
        string? sourcePath = CurrentDraft.ReplacedVideoPath
            ?? ActivePlayableVideoPath
            ?? await _host.GetPlayableMotionVideoAsync(ct: ct)
            ?? CurrentDraft.ExternalVideoSource;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return (null, false);

        if (!TimelinePreviewProxyService.NeedsProxy(CurrentDraft, CurrentDocument))
            return (sourcePath, false);

        string? proxy = await _previewProxyService.GetOrBuildProxyAsync(sourcePath, CurrentDraft, CurrentDocument, ct);
        if (!string.IsNullOrWhiteSpace(proxy) && File.Exists(proxy))
            return (proxy, true);

        if (CurrentDraft.AudioClips.Any(a => !a.LinkedVideoClipId.HasValue && !a.IsSilenceSpacer))
        {
            if (!ct.IsCancellationRequested)
                _host.Output.NotifyGuardError(ResourceService.GetString("EditPage_GuardAudioPreviewUnavailable"));
            return (null, false);
        }
        return (sourcePath, false);
    }

    // ══════════════════════════════════════════════════════════════
    //  时间轴加载、视频重载与安全租约清理
    // ══════════════════════════════════════════════════════════════

    public void RefreshFilmstripThumbnail()
    {
        if (_disposed)
            return;

        TimelineFrameCacheService.FilmstripBitmapLease? next =
            HasEffectiveMotionVideo && TimelineFrames.Count > 0
                ? _frameCache.TryAcquireFilmstripBitmap(TimelineFrames.Count / 2) ?? _frameCache.TryAcquireFilmstripBitmap(0)
                : null;
        _filmstripThumbBox.Replace(next);
    }

    public void ClearFilmstripThumbnail() => _filmstripThumbBox.Clear();

    internal void ResetForDocumentOpen(EditDocument? doc)
    {
        CancelTimelineLoad();
        _selectedFrameSliceIndices.Clear();
        _primarySelectedSliceIndex = _anchorSelectedSliceIndex = -1;
        ResetClipSelectionForNewDocument();
        IsFrameGridMode = doc?.MediaKind == EditMediaKind.ImageSequence;
        SetLoopPlaybackSilent(IsFrameGridMode || AppSettingsService.GetValue("IsLivePhotoLoopPlayback", true));
    }

    internal void ResetDraftVideoState()
    {
        CancelVideoTimelineReload();
        _loadedTimelineVideoPath = null;
        _loadingTimelineVideoPath = null;
        _replacedVideoDurationUs = null;
        _replacedVideoFacts = null;
    }

    internal void ResetPlaybackStateOnClose()
    {
        IsTimelinePlaying = false;
        PlaybackCurrentSeconds = 0;
        PlaybackDurationSeconds = 0;
        ResetClipSelectionForNewDocument();
        RefreshTimelineAndCanvasBindings();
    }

    internal void ResetProxySession()
    {
        _previewProxyService.ResetSession();
        InvalidateCachedCompositeProxyLookup();
    }

    internal void PrepareForMotionReplacement()
    {
        _selectedFrameSliceIndices.Clear();
        IsFrameGridMode = false;
        _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;
    }

    internal void StartLoadForDocument(EditDocument doc, string? overrideVideoPath = null)
    {
        CancelTimelineLoad();
        var ownedCts = new CancellationTokenSource();
        _timelineCts = ownedCts;
        _ = LoadTimelineForDocumentAsync(doc, overrideVideoPath, ownedCts);
    }

    internal void ResetTimelineCollections()
    {
        // Always notify BEFORE disposing any cover frame or filmstrip bitmap lease!
        _host.Cover.ClearCoverFrameThumbnail();
        _filmstripThumbBox.Clear();
        _frameCache.ResetSession();
        _activePlayableVideoPath = null;
        _probedDurationUs = 0;
        _probedFps = 0;
        _playheadFrameIndex = -1;
        _playheadTimestampUs = 0;
        _cachedFrameStartUs = Array.Empty<long>();
        _host.Cover.SourceCoverIndex = -1;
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

    internal void LoadTimelineForImageSequence(EditDocument doc)
    {
        ResetTimelineCollections();
        _selectedFrameSliceIndices.Clear();
        _activePlayableVideoPath = null;

        if (doc.SequenceImagePaths.Count == 0)
            return;

        long defaultDurUs = doc.ImageFrameDurationUs;
        var clipsBuilder = ImmutableList.CreateBuilder<TimelineVideoClip>();
        var pts = new long[doc.SequenceImagePaths.Count];

        _suppressTimelineCollectionNotifications = true;
        try
        {
            Guid sequenceGroup = Guid.NewGuid();
            for (int i = 0; i < doc.SequenceImagePaths.Count; i++)
            {
                string path = doc.SequenceImagePaths[i];
                long startUs = i * defaultDurUs;
                pts[i] = startUs;
                clipsBuilder.Add(TimelineVideoClip.CreateExternalImage(path, defaultDurUs) with { EditGroupId = sequenceGroup });
                TimelineFrames.Add(new TimelineFrame
                {
                    FrameIndex = i,
                    TimestampUs = startUs,
                    IsStillPhoto = i == 0,
                    IsSourceStillFrame = i == 0
                });
            }
        }
        finally
        {
            _suppressTimelineCollectionNotifications = false;
        }

        long totalUs = defaultDurUs * doc.SequenceImagePaths.Count;
        _defaultVideoClipsCache = clipsBuilder.ToImmutable();
        _defaultAudioClipsCache = ImmutableList<TimelineAudioClip>.Empty;
        _defaultClipsDurationUs = totalUs;
        _defaultClipsHasAudio = false;
        _projectedVideoClips = null;
        _projectedAudioClips = null;

        _cachedFrameStartUs = pts;
        _probedDurationUs = totalUs;
        _probedFps = 1_000_000.0 / defaultDurUs;
        _probedHasAudio = false;
        _cachedHasOriginalPhotoFrame = false;
        _cachedOriginalCoverFrameIndex = -1;
        _cachedCurrentCoverFrameIndex = -1;
        _host.Cover.SetShowingCover(false, notify: false);

        HasTimelineFrames = TimelineFrames.Count > 0;
        TimelineState = HasTimelineFrames ? TimelineState.Ready : TimelineState.NotLoaded;
        IsTimelineLoading = false;
        _hasUserMovedPlayheadSinceOpen = false;
        _playheadEffectiveUs = 0L;
        _playheadEffectiveFrameEndUs = defaultDurUs;

        IsFrameGridMode = true;
        EnsureProjectionUpToDate();
        EnsurePlayheadSliceSelected();
        if (File.Exists(doc.SequenceImagePaths[0]))
            _host.RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, doc.SequenceImagePaths[0], ResetTransform: true));

        _host.NotifyDocumentMetadataAndLayoutChanged();
        _host.Output.RefreshOutputSummary();
        _host.RefreshSlotThumbnails();
        NotifyTimelineVisualChanged();
    }

    private async Task LoadTimelineForDocumentAsync(
        EditDocument doc,
        string? overrideVideoPath,
        CancellationTokenSource ownedCts)
    {
        CancellationToken token = ownedCts.Token;

        void Publish(Action update) => RunOnUi(() =>
        {
            if (!_disposed && !token.IsCancellationRequested && ReferenceEquals(CurrentDocument, doc))
                update();
        });

        try
        {
            Publish(() =>
            {
                TimelineState = TimelineState.Loading;
                IsTimelineLoading = true;
                _suppressTimelineCollectionNotifications = true;
                try { TimelineFrames.Clear(); }
                finally { _suppressTimelineCollectionNotifications = false; }
                _cachedFrameStartUs = Array.Empty<long>();
                _playheadFrameIndex = -1;
                _playheadTimestampUs = 0;
                HasTimelineFrames = false;
                SelectedTimelineFrame = null;
            });

            string? videoPath = !string.IsNullOrWhiteSpace(overrideVideoPath) && File.Exists(overrideVideoPath)
                ? overrideVideoPath
                : await _host.GetPlayableMotionVideoAsync(doc, token).ConfigureAwait(false);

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

            int sourceCoverIdx = -1;
            int originalCoverIdx = -1;
            if (doc.CurrentKeyPhoto is { TimestampUs: >= 0 } &&
                doc.MediaKind != EditMediaKind.Video &&
                string.IsNullOrWhiteSpace(overrideVideoPath))
            {
                long coverPtsUs = doc.CurrentKeyPhoto?.TimestampUs ?? 0L;
                sourceCoverIdx = TimelineMath.FindNearestFrameIndex(probe.FramePtsUs, Math.Max(0L, coverPtsUs));
                if (doc.SourceProtocol is SourceProtocol.OppoLivePhoto or SourceProtocol.VivoLivePhoto or SourceProtocol.VivoLegacyDualFile &&
                    doc.OriginalKeyPhoto is { TimestampUs: >= 0 } origKey)
                    originalCoverIdx = TimelineMath.FindNearestFrameIndex(probe.FramePtsUs, Math.Max(0L, origKey.TimestampUs));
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
                ? MediaImageDecoder.TryProbeImageDimensions(doc.PrimaryPath)
                : (doc.Width, doc.Height);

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
                _host.Cover.SourceCoverIndex = sourceCoverIdx;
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

                _hasUserMovedPlayheadSinceOpen = false;
                var initialFrame = (_cachedCurrentCoverFrameIndex >= 0 && _cachedCurrentCoverFrameIndex < TimelineFrames.Count)
                    ? TimelineFrames[_cachedCurrentCoverFrameIndex]
                    : TimelineFrames[0];
                SelectTimelineFrameProgrammatically(initialFrame);
                if (_host.HasEffectiveCoverPhoto && !IsFrameGridMode)
                    _host.Cover.PreviewCover();
                if (_host.IsOriginalCoverAvailable && doc.SourceProtocol == SourceProtocol.OppoLivePhoto && !_host.Cover.HasOriginalCoverThumbnail)
                    _host.Cover.StartOriginalCoverThumbnailLoad(doc);

                _host.NotifyDocumentMetadataAndLayoutChanged();
                _host.Cover.NotifyCoverActions();
                _host.Output.RefreshOutputSummary();
                RefreshTimelineAndCanvasBindings();
                VideoPlaybackSourceInvalidated?.Invoke();
                _host.RefreshSlotThumbnails();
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
        finally
        {
            Interlocked.CompareExchange(ref _timelineCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    internal void ScheduleTimelineSyncForDraftVideo()
    {
        if (_disposed)
            return;
        var doc = CurrentDocument;
        if (doc == null)
            return;

        string? desired = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath)
            ? CurrentDraft.ReplacedVideoPath
            : null;
        if (desired == null && _host.IsSelectedPairIncomplete)
            return;
        if (string.Equals(_loadedTimelineVideoPath, desired, StringComparison.OrdinalIgnoreCase))
            return;
        if (Volatile.Read(ref _videoTimelineReloadCts) != null &&
            string.Equals(_loadingTimelineVideoPath, desired, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CancelVideoTimelineReload();
        CancelTimelineLoad();
        _defaultVideoClipsCache = ImmutableList<TimelineVideoClip>.Empty;

        var ownedCts = new CancellationTokenSource();
        _videoTimelineReloadCts = ownedCts;
        _loadingTimelineVideoPath = desired;
        _host.PhotoInfo.ReplacementVideoMetadata = null;
        _ = ReloadTimelineForDraftVideoAsync(doc, desired, ownedCts);
    }

    private async Task ReloadTimelineForDraftVideoAsync(
        EditDocument expectedDoc,
        string? overrideVideoPath,
        CancellationTokenSource ownedCts)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            if (overrideVideoPath != null)
            {
                try
                {
                    var facts = await NativeMediaService.ProbeVideoAsync(overrideVideoPath, ct).ConfigureAwait(false);
                    var metadata = await NativeMediaService.ReadEditorVideoAsync(overrideVideoPath, 0, 0, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    long? probedDurationUs = facts.DurationSeconds > 0
                        ? (long)Math.Round(facts.DurationSeconds * 1_000_000.0)
                        : null;
                    RunOnUi(() =>
                    {
                        if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(CurrentDocument, expectedDoc))
                            return;
                        _host.PhotoInfo.ReplacementVideoMetadata = metadata;
                        _replacedVideoFacts = facts;
                        _replacedVideoDurationUs = probedDurationUs;
                    });
                }
                catch
                {
                    if (ct.IsCancellationRequested)
                        return;
                    RunOnUi(() =>
                    {
                        if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(CurrentDocument, expectedDoc))
                            return;
                        _replacedVideoFacts = null;
                        _replacedVideoDurationUs = null;
                    });
                }

                if (ct.IsCancellationRequested)
                    return;

                var loadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await LoadTimelineForDocumentAsync(expectedDoc, overrideVideoPath, loadCts).ConfigureAwait(false);
                RunOnUi(() =>
                {
                    if (!_disposed && !ct.IsCancellationRequested && ReferenceEquals(CurrentDocument, expectedDoc))
                        _loadedTimelineVideoPath = overrideVideoPath;
                });
            }
            else
            {
                RunOnUi(() =>
                {
                    if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(CurrentDocument, expectedDoc))
                        return;
                    _replacedVideoFacts = null;
                    _replacedVideoDurationUs = null;
                    _loadedTimelineVideoPath = null;
                });

                if (expectedDoc.MediaKind == EditMediaKind.ImageSequence)
                {
                    RunOnUi(() =>
                    {
                        if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(CurrentDocument, expectedDoc))
                            return;
                        LoadTimelineForImageSequence(expectedDoc);
                    });
                }
                else if ((expectedDoc.IsLivePhoto && expectedDoc.IsPairComplete) || expectedDoc.MediaKind == EditMediaKind.Video)
                {
                    var loadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    await LoadTimelineForDocumentAsync(expectedDoc, null, loadCts).ConfigureAwait(false);
                }
                else
                {
                    RunOnUi(() =>
                    {
                        if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(CurrentDocument, expectedDoc))
                            return;
                        ResetTimelineCollections();
                        SyncPhotoMotionFrames();
                        SyncTimelineCoverMarkersFromDraft();
                        _host.NotifyDocumentMetadataAndLayoutChanged();
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when superseded by another draft change or close.
        }
        finally
        {
            // Always clear _loadingTimelineVideoPath & _videoTimelineReloadCts reliably so future reloads are never skipped!
            if (ReferenceEquals(Interlocked.CompareExchange(ref _videoTimelineReloadCts, null, ownedCts), ownedCts))
            {
                RunOnUi(() =>
                {
                    if (Volatile.Read(ref _videoTimelineReloadCts) == null)
                        _loadingTimelineVideoPath = null;
                });
            }
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    internal void SyncPhotoMotionFrames()
    {
        if (CurrentDocument?.MediaKind != EditMediaKind.Photo ||
            CurrentDraft.ReplacedVideoPath != null ||
            _loadedTimelineVideoPath != null)
        {
            return;
        }

        var clips = CurrentDraft.VideoClips;
        if (clips.Count == 0)
        {
            if (TimelineFrames.Count != 0)
                ResetTimelineCollections();
            return;
        }

        var starts = new long[clips.Count];
        for (int i = 1; i < clips.Count; i++)
            starts[i] = starts[i - 1] + clips[i - 1].DurationUs;
        if (TimelineFrames.Count == clips.Count && _cachedFrameStartUs.SequenceEqual(starts))
            return;

        _suppressTimelineCollectionNotifications = true;
        try
        {
            TimelineFrames.Clear();
            for (int i = 0; i < clips.Count; i++)
                TimelineFrames.Add(new TimelineFrame { FrameIndex = i, TimestampUs = starts[i], IsStillPhoto = i == 0 });
        }
        finally
        {
            _suppressTimelineCollectionNotifications = false;
        }

        _cachedFrameStartUs = starts;
        HasTimelineFrames = true;
        TimelineState = TimelineState.Ready;
    }

    internal void SyncAudioControlsFromDraft()
    {
        bool prev = _isSyncingAudioDraft;
        _isSyncingAudioDraft = true;
        try
        {
            _previewVolumePercent = null;
            DraftRemoveAudio = CurrentDraft.RemoveAudioTrack;
        }
        finally
        {
            _isSyncingAudioDraft = prev;
        }
    }

    internal void NotifyTimelineVisualChanged() => TimelineVisualStateChanged?.Invoke();

    private void RunOnUi(Action action)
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

    private void CancelTimelineLoad()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _timelineCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void CancelVideoTimelineReload()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _videoTimelineReloadCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _loadingTimelineVideoPath = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _frameCache.FilmstripUpdated -= _onFilmstripUpdated;
        _frameCache.WaveformUpdated -= _onWaveformUpdated;
        CancelTimelineLoad();
        CancelVideoTimelineReload();
        _previewProxyService.Dispose();
        _filmstripThumbBox.Dispose();
        _frameCache.Dispose();
    }
}
