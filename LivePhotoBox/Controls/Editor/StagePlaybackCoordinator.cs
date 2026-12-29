using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.ViewModels.Editor;

namespace LivePhotoBox.Controls.Editor;

/// <summary>
/// 舞台播放与渲染表面协调器：统一托管 Direct3D 11 零拷贝播放器生命周期、后台预热、
/// 可取消合成代理预热、多片段静动混编调度、实时音频联动，以及 PhotoViewer ↔ D3D11VideoControl 零闪烁切换。
/// </summary>
public sealed class StagePlaybackCoordinator : IDisposable
{
    private const int FirstFrameRevealTimeoutMs = 120;

    private readonly PhotoViewer _photoViewer;
    private readonly Border _videoHostContainer;
    private readonly Func<bool> _isVisualAttached;
    private readonly Action? _onBeforePlaybackStart;
    private readonly Action? _onStaticPreviewPreparing;
    private readonly SemaphoreSlim _playerOpenGate = new(1, 1);

    private EditViewModel? _viewModel;
    private EditDocument? _trackedDocument;
    private D3D11VideoControl? _videoSurface;
    private NativeD3D11VideoPlayer? _player;
    private bool _videoSurfaceChecked;
    private bool _videoSurfaceSupported;
    private string? _loadedPlayerVideoPath;
    private bool _loadedPlayerIsProxy;
    private string? _lastDisplayedStaticPreviewPath;
    private Bitmap? _ownedFallbackBitmap;

    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _playStartCts;
    private CancellationTokenSource? _warmupCts;
    private CancellationTokenSource? _proxyPrewarmCts;

    private DispatcherTimer? _staticClipPlaybackTimer;
    private bool _allPictures;
    private long _staticClipPlaybackStartTicks;
    private long _staticClipPlaybackStartEffectiveUs;
    private int _activePlayingClipIndex = -1;
    private bool _isAdvancingClipSegment;
    private bool _isPlayingCompositeProxy;

    private long _lastScrubTick;
    private long _lastScrubTargetUs;
    private int _surfaceSwitchGen;
    private EventHandler? _pendingRevealFirstFrameHandler;
    private EventHandler? _pendingRevealFrameHandler;
    private D3D11VideoControl? _pendingRevealSurface;
    private int _canvasPreviewDispatchCount;
    private int _postLayoutZoomRestoreGen;
    private bool _forceNextStaticPreviewResetTransform;
    private (double Scale, double PanX, double PanY)? _pendingPostPreviewZoomPan;
    private bool _previewLoadingDrivenByPhotoViewer;
    private bool _disposed;

    public StagePlaybackCoordinator(
        PhotoViewer photoViewer,
        Border videoHostContainer,
        Func<bool> isVisualAttached,
        Action? onBeforePlaybackStart = null,
        Action? onStaticPreviewPreparing = null)
    {
        _photoViewer = photoViewer ?? throw new ArgumentNullException(nameof(photoViewer));
        _videoHostContainer = videoHostContainer ?? throw new ArgumentNullException(nameof(videoHostContainer));
        _isVisualAttached = isVisualAttached ?? throw new ArgumentNullException(nameof(isVisualAttached));
        _onBeforePlaybackStart = onBeforePlaybackStart;
        _onStaticPreviewPreparing = onStaticPreviewPreparing;

        _photoViewer.ScaleChanged += OnPhotoViewerScaleChanged;
        _photoViewer.PropertyChanged += OnPhotoViewerPropertyChanged;
    }

    public bool IsVideoMonitorActive => _videoHostContainer.IsVisible && _videoSurface != null;
    public D3D11VideoControl? VideoSurface => _videoSurface;
    public string? LastDisplayedStaticPreviewPath => _lastDisplayedStaticPreviewPath;

    /// <summary>
    /// 播放期间向时间轴同步实时播放头视觉位置；传入 <c>null</c> 表示清除临时播放头视觉状态。
    /// </summary>
    public event Action<TimeSpan?>? PlaybackVisualSyncRequested;

    public void AttachViewModel(EditViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
            return;

        if (_viewModel != null)
        {
            PauseIfPlaying();
            CancelAllAsyncOperations();
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Timeline.PropertyChanged -= OnTimelinePropertyChanged;
            _viewModel.CanvasPreviewRequested -= HandleCanvasPreviewRequest;
            _viewModel.VideoPlaybackSourceInvalidated -= OnVideoPlaybackSourceInvalidated;
            _viewModel.StopPlaybackRequested -= PauseIfPlaying;
            _viewModel.CompositeProxyReady -= OnCompositeProxyReady;
            _viewModel.Timeline.ClearPinnedProxyPath();
        }

        _viewModel = viewModel;
        _trackedDocument = viewModel?.CurrentDocument;
        _loadedPlayerVideoPath = null;
        _loadedPlayerIsProxy = false;
        _lastDisplayedStaticPreviewPath = null;
        _forceNextStaticPreviewResetTransform = false;
        _pendingPostPreviewZoomPan = null;
        _previewLoadingDrivenByPhotoViewer = false;

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.Timeline.PropertyChanged += OnTimelinePropertyChanged;
            _viewModel.CanvasPreviewRequested += HandleCanvasPreviewRequest;
            _viewModel.VideoPlaybackSourceInvalidated += OnVideoPlaybackSourceInvalidated;
            _viewModel.StopPlaybackRequested += PauseIfPlaying;
            _viewModel.CompositeProxyReady += OnCompositeProxyReady;
        }
    }

    public void OnAttachedToVisualTree()
    {
        var vm = _viewModel;
        if (vm != null && vm.HasDocument && !vm.Timeline.IsTimelinePlaying)
        {
            UiDispatcher.Instance.Post(() =>
            {
                if (_disposed || !ReferenceEquals(_viewModel, vm) || !_isVisualAttached())
                    return;
                SchedulePlayerWarmupIfReady();
                vm.RefreshCurrentCanvasPreview();
            });
        }
    }

    public void OnDetachedFromVisualTree()
    {
        PauseIfPlaying();
        CancelAllAsyncOperations();
        TeardownPlayerAndSurface();
        DisposeOwnedFallbackBitmap();
        _lastDisplayedStaticPreviewPath = null;
        _forceNextStaticPreviewResetTransform = false;
        _pendingPostPreviewZoomPan = null;
    }

    public void CleanupResources()
    {
        if (_disposed)
            return;
        _disposed = true;

        PauseIfPlaying();
        CancelAllAsyncOperations();

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Timeline.PropertyChanged -= OnTimelinePropertyChanged;
            _viewModel.CanvasPreviewRequested -= HandleCanvasPreviewRequest;
            _viewModel.VideoPlaybackSourceInvalidated -= OnVideoPlaybackSourceInvalidated;
            _viewModel.StopPlaybackRequested -= PauseIfPlaying;
            _viewModel.CompositeProxyReady -= OnCompositeProxyReady;
            _viewModel.Timeline.ClearPinnedProxyPath();
            _viewModel = null;
        }

        _photoViewer.ScaleChanged -= OnPhotoViewerScaleChanged;
        _photoViewer.PropertyChanged -= OnPhotoViewerPropertyChanged;

        TeardownPlayerAndSurface();
        DisposeOwnedFallbackBitmap();
        _photoViewer.ClearImage();
        _lastDisplayedStaticPreviewPath = null;
        _trackedDocument = null;
        _forceNextStaticPreviewResetTransform = false;
        _pendingPostPreviewZoomPan = null;
    }

    public void Dispose() => CleanupResources();

    // ══════════════════════════════════════════════════════════════
    //  缩放 / 平移控制与原图对比状态快照
    // ══════════════════════════════════════════════════════════════

    public void ZoomIn()
    {
        if (IsVideoMonitorActive) _videoSurface!.ZoomIn();
        else _photoViewer.ZoomIn();
    }

    public void ZoomOut()
    {
        if (IsVideoMonitorActive) _videoSurface!.ZoomOut();
        else _photoViewer.ZoomOut();
    }

    public void ResetZoom()
    {
        _postLayoutZoomRestoreGen++;
        _pendingPostPreviewZoomPan = null;
        if (IsVideoMonitorActive) _videoSurface!.ResetToFit();
        else _photoViewer.ResetToFit();
        if (_viewModel != null)
            _viewModel.CanvasZoomScale = 1.0;
    }

    public (double Scale, double PanX, double PanY) CaptureZoomPanState()
    {
        if (IsVideoMonitorActive && _videoSurface != null)
            return _videoSurface.GetZoomPanState();
        return _photoViewer.GetZoomPanState();
    }

    public void RestoreZoomPanState(double scale, double panX, double panY)
    {
        _pendingPostPreviewZoomPan = null;
        if (IsVideoMonitorActive && _videoSurface != null)
        {
            _videoSurface.ApplyZoomPanState(scale, panX, panY);
            if (_viewModel != null)
                _viewModel.CanvasZoomScale = _videoSurface.GetZoomPanState().Scale;
        }
        else
        {
            _photoViewer.ApplyZoomPanState(scale, panX, panY);
            if (_viewModel != null)
                _viewModel.CanvasZoomScale = _photoViewer.GetZoomPanState().Scale;
        }
    }

    /// <summary>
    /// 指示下一次静态原图对比预览强制复位到干净 Fit（避免旋转/翻转下沿用旧平移偏移跳到错角）。
    /// </summary>
    internal void ArmCompareOriginalCleanFit()
    {
        _postLayoutZoomRestoreGen++;
        _pendingPostPreviewZoomPan = null;
        _forceNextStaticPreviewResetTransform = true;
    }

    /// <summary>
    /// 在退出对比原图并恢复旋转/翻转画面后，于下一次预览切换完成时恢复先前保存的缩放和平移。
    /// </summary>
    internal void ArmPostPreviewZoomPanRestore(double scale, double panX, double panY)
    {
        _postLayoutZoomRestoreGen++;
        _forceNextStaticPreviewResetTransform = false;
        _pendingPostPreviewZoomPan = (scale, panX, panY);
    }

    internal void ClearCompareTransformOverrides()
    {
        _postLayoutZoomRestoreGen++;
        _forceNextStaticPreviewResetTransform = false;
        _pendingPostPreviewZoomPan = null;
    }

    // ══════════════════════════════════════════════════════════════
    //  播放 / 暂停控制与静态帧暂停还原
    // ══════════════════════════════════════════════════════════════

    public void TogglePlayPause()
    {
        var vm = _viewModel;
        if (vm == null || !vm.CanPlayLivePhoto)
            return;

        if (vm.Timeline.IsTimelinePlaying)
        {
            PauseIfPlaying();
            return;
        }

        CancelPreviewLoad();
        CancelProxyPrewarm();
        CancelPlayStart();

        var ownedCts = new CancellationTokenSource();
        _playStartCts = ownedCts;
        _ = StartPlaybackAsync(vm, ownedCts);
    }

    public void PauseIfPlaying()
    {
        CancelPlayStart();
        CancelProxyPrewarm();
        StopStaticClipPlaybackTimer();
        _isAdvancingClipSegment = false;
        bool wasProxy = _isPlayingCompositeProxy;
        _isPlayingCompositeProxy = false;

        if (_player is { State: VideoPlaybackState.Playing })
            _player.Pause();

        var vm = _viewModel;
        if (vm != null && vm.Timeline.IsTimelinePlaying)
        {
            long effUs = vm.Timeline.PlayheadEffectiveUs;
            FinalizePausedPlayhead(vm, effUs, wasProxy);
        }
    }

    private void FinishPlaybackAtLastFrame()
    {
        bool wasProxy = _isPlayingCompositeProxy;
        CancelPlayStart();
        StopStaticClipPlaybackTimer();
        _isAdvancingClipSegment = false;
        _isPlayingCompositeProxy = false;

        if (_player is { State: VideoPlaybackState.Playing })
            _player.Pause();

        var vm = _viewModel;
        if (vm == null)
            return;

        // C++ 已等完尾帧显示时长且 C# 零节流 1:1 上报每一帧，按最近帧起点对齐消除 1/90000 舍入误差
        long finalUs = Math.Max(0L, vm.Timeline.PlayheadEffectiveUs);
        if (wasProxy && _player != null)
        {
            long playerPosUs = Math.Max(0L, _player.Position.Ticks / 10L);
            if (playerPosUs > finalUs)
                finalUs = playerPosUs;
        }

        FinalizePausedPlayhead(vm, finalUs, wasProxy);
    }

    private void FinalizePausedPlayhead(EditViewModel vm, long targetEffectiveUs, bool wasProxy)
    {
        bool emitPreviewBeforeSnap = ShouldRestoreStaticSurfaceAt(vm, targetEffectiveUs);
        int previewDispatchBefore = _canvasPreviewDispatchCount;

        vm.Timeline.IsTimelinePlaying = false;
        PlaybackVisualSyncRequested?.Invoke(null);
        vm.Timeline.SeekEffectiveTimelineUs(
            targetEffectiveUs,
            emitPreview: emitPreviewBeforeSnap,
            snapToFrameBoundary: true,
            snapToNearestFrameStart: true);

        // 若吸附后落在静态/外部替换帧上（或 SeekEffectiveTimelineUs 因坐标未变早退），
        // 强制触发高清静态预览以从 CRF-20 合成代理无损切回 StagePhotoViewer。
        if (_canvasPreviewDispatchCount == previewDispatchBefore &&
            !vm.Cover.ShowingCover &&
            (wasProxy || IsVideoMonitorActive) &&
            ShouldRestoreStaticSurfaceAt(vm, vm.Timeline.PlayheadEffectiveUs))
        {
            vm.Cover.ShowPlayheadFrame();
        }
    }

    private static bool ShouldRestoreStaticSurfaceAt(EditViewModel vm, long effectiveUs)
    {
        var proj = vm.Timeline.CurrentTimelineProjection;
        if (proj.VideoClips.Count == 0)
            return false;

        long[] pts = vm.Timeline.GetCachedTimelineFrameStartUs();
        var mapped = proj.MapTimelineToSource(effectiveUs, pts, vm.Timeline.TotalDurationUs);
        if (!mapped.HasValue)
            return false;

        var clip = mapped.Value.Clip;
        return clip.IsStatic || clip.FrameImagePath != null || clip.DisplayImagePath != null;
    }

    private async Task StartPlaybackAsync(EditViewModel vm, CancellationTokenSource ownedCts)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            var proj = vm.Timeline.CurrentTimelineProjection;
            long effectiveTotalUs = Math.Max(0L, proj.EffectiveVideoDurationUs);
            if (proj.VideoClips.Count == 0 || effectiveTotalUs <= 0L)
                return;

            bool allStaticClips = proj.VideoClips.All(vc => vc.Clip.IsStatic || vc.Clip.FrameImagePath is not null);
            bool isCompositeProxy = false;
            if (!allStaticClips || proj.AudioClips.Any(a => !a.Clip.IsSilenceSpacer))
            {
                var (videoPath, proxyFlag) = await vm.Timeline.GetEffectivePlayableVideoForPreviewAsync(ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) ||
                    string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                    return;

                bool opened = await EnsurePlayerOpenedForVideoAsync(videoPath, isCompositeProxy: proxyFlag, ct);
                if (!opened || ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) || _player == null)
                    return;
                isCompositeProxy = proxyFlag;
            }

            _onBeforePlaybackStart?.Invoke();

            long startEffUs = vm.Timeline.PlayheadEffectiveUs;
            var slices = proj.ComputeEffectiveFrameSlices(
                vm.Timeline.GetCachedTimelineFrameStartUs(),
                vm.Timeline.TotalDurationUs,
                vm.Timeline.EffectiveTimelineFps);
            long lastFrameStartUs = slices.Count > 0
                ? slices[^1].TimelineStartUs
                : Math.Max(0L, effectiveTotalUs - 35_000L);
            bool wrappedToStart = false;
            if (!vm.Timeline.HasUserMovedPlayheadSinceOpen)
            {
                startEffUs = 0L;
                wrappedToStart = vm.Timeline.PlayheadEffectiveUs > 2_000L;
                vm.Timeline.MarkPlayheadMovedByUser();
            }
            else if (startEffUs >= Math.Max(0L, lastFrameStartUs - 2_000L))
            {
                startEffUs = 0L;
                wrappedToStart = true;
            }

            if (isCompositeProxy && _player != null)
            {
                _isPlayingCompositeProxy = true;
                _player.IsLooping = vm.Timeline.IsLoopPlaybackEnabled;
                _player.SetLoopRange(null, null);
                _player.IsMuted = vm.IsMuted || vm.Timeline.DraftRemoveAudio;
                _player.Volume = Math.Clamp(vm.Timeline.DraftVolumePercent / 100.0, 0.0, 2.0);

                long curPlayerUs = Math.Max(0L, _player.Position.Ticks / 10L);
                bool needSeek = wrappedToStart ||
                                _player.State == VideoPlaybackState.Ended ||
                                Math.Abs(curPlayerUs - startEffUs) > 1_000L;
                if (needSeek)
                {
                    await _player.SeekAsync(TimeSpan.FromTicks(Math.Max(0L, startEffUs) * 10L), exact: true, ct);
                    if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm))
                        return;
                }

                SwitchToVideoMonitorSurface(resetTransform: false, waitForPresentedFrame: true);
                vm.Timeline.IsTimelinePlaying = true;
                _player.Play();
                return;
            }

            _isPlayingCompositeProxy = false;
            SyncPlayerLoopAndAudio();
            vm.Timeline.IsTimelinePlaying = true;
            await StartPlaybackAtEffectiveUsAsync(vm, startEffUs, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Warn($"StagePlaybackCoordinator D3D11 playback start failed: {ex.Message}", source: LogSource.UI);
            StopStaticClipPlaybackTimer();
            CancelPendingVideoReveal();
            _videoHostContainer.IsVisible = false;
            _videoHostContainer.Opacity = 1.0;
            _photoViewer.IsVisible = true;
            if (ReferenceEquals(_viewModel, vm))
                vm.Timeline.IsTimelinePlaying = false;
        }
        finally
        {
            Interlocked.CompareExchange(ref _playStartCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    private async Task StartPlaybackAtEffectiveUsAsync(EditViewModel vm, long effectiveUs, CancellationToken ct)
    {
        var proj = vm.Timeline.CurrentTimelineProjection;
        if (proj.VideoClips.Count == 0)
            return;

        StopStaticClipPlaybackTimer();
        long clampedEffUs = Math.Clamp(effectiveUs, 0L, Math.Max(0L, proj.EffectiveVideoDurationUs));

        int clipIndex = proj.VideoClips.Count - 1;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            if (clampedEffUs < proj.VideoClips[i].TimelineEndUs || i == proj.VideoClips.Count - 1)
            {
                clipIndex = i;
                break;
            }
        }

        _activePlayingClipIndex = clipIndex;
        var pc = proj.VideoClips[clipIndex];
        long localOffsetUs = Math.Clamp(clampedEffUs - pc.TimelineStartUs, 0L, pc.DurationUs);

        UpdateRealtimeAudioForEffectiveUs(clampedEffUs);
        vm.Timeline.UpdateEffectivePlaybackPosition(clampedEffUs);
        PlaybackVisualSyncRequested?.Invoke(TimeSpan.FromTicks(clampedEffUs * 10L));

        if (pc.Clip.IsStatic || pc.Clip.FrameImagePath is not null)
        {
            if (_player?.State == VideoPlaybackState.Playing)
                _player.Pause();
            SwitchToPhotoViewerSurface(resetTransform: false);
            vm.Timeline.SeekEffectiveTimelineUs(clampedEffUs, emitPreview: true);

            _allPictures = proj.VideoClips.All(p => p.Clip.IsStatic || p.Clip.FrameImagePath != null);
            _staticClipPlaybackStartTicks = Stopwatch.GetTimestamp();
            _staticClipPlaybackStartEffectiveUs = clampedEffUs;
            _staticClipPlaybackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _staticClipPlaybackTimer.Tick += OnStaticClipPlaybackTick;
            _staticClipPlaybackTimer.Start();
            return;
        }

        if (_player == null)
            return;

        long srcPosUs = Math.Clamp(
            pc.Clip.SourceStartUs + localOffsetUs,
            pc.Clip.SourceStartUs,
            Math.Max(pc.Clip.SourceStartUs, pc.Clip.SourceEndUs - 1L));
        _player.IsLooping = proj.VideoClips.Count == 1 && vm.Timeline.IsLoopPlaybackEnabled &&
                            pc.Clip.SourceStartUs == 0L && Math.Abs(pc.Clip.SourceEndUs - pc.Clip.SourceDurationUs) <= 2_000L;
        _player.SetLoopRange(null, null);

        long curPlayerUs = Math.Max(0L, _player.Position.Ticks / 10L);
        bool needSeek = _player.State == VideoPlaybackState.Ended ||
                        Math.Abs(curPlayerUs - srcPosUs) > (vm.Timeline.IsFrameGridMode ? 1_000L : 45_000L);
        if (needSeek)
        {
            await _player.SeekAsync(TimeSpan.FromTicks(Math.Max(0L, srcPosUs) * 10L), exact: true, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) || !vm.Timeline.IsTimelinePlaying)
                return;
        }

        SwitchToVideoMonitorSurface(resetTransform: false, waitForPresentedFrame: true);
        _player.Play();
    }

    private void OnStaticClipPlaybackTick(object? sender, EventArgs e)
    {
        var vm = _viewModel;
        if (vm == null || !vm.Timeline.IsTimelinePlaying)
        {
            StopStaticClipPlaybackTimer();
            return;
        }

        var proj = vm.Timeline.CurrentTimelineProjection;
        if (_activePlayingClipIndex < 0 || _activePlayingClipIndex >= proj.VideoClips.Count)
        {
            PauseIfPlaying();
            return;
        }

        var pc = proj.VideoClips[_activePlayingClipIndex];
        double elapsedSec = (Stopwatch.GetTimestamp() - _staticClipPlaybackStartTicks) / (double)Stopwatch.Frequency;
        long nextEffUs = _staticClipPlaybackStartEffectiveUs + (long)Math.Round(elapsedSec * 1_000_000.0);

        if (_allPictures && proj.EffectiveVideoDurationUs > 0)
        {
            if (nextEffUs >= proj.EffectiveVideoDurationUs)
            {
                if (!vm.Timeline.IsLoopPlaybackEnabled)
                {
                    StopStaticClipPlaybackTimer();
                    FinishPlaybackAtLastFrame();
                    return;
                }
                nextEffUs %= proj.EffectiveVideoDurationUs;
            }
            if ((nextEffUs < pc.TimelineStartUs || nextEffUs >= pc.TimelineEndUs) &&
                proj.MapTimelineToSource(nextEffUs, vm.Timeline.GetCachedTimelineFrameStartUs(), vm.Timeline.TotalDurationUs) is { } frame)
            {
                _activePlayingClipIndex = frame.ClipIndex;
                UpdateRealtimeAudioForEffectiveUs(nextEffUs);
                vm.Timeline.SeekEffectiveTimelineUs(nextEffUs, emitPreview: true);
            }
        }
        else if (nextEffUs >= pc.TimelineEndUs)
        {
            StopStaticClipPlaybackTimer();
            _ = AdvanceToNextClipOrFinishAsync(_activePlayingClipIndex + 1);
            return;
        }

        vm.Timeline.UpdateEffectivePlaybackPosition(nextEffUs);
        PlaybackVisualSyncRequested?.Invoke(TimeSpan.FromTicks(nextEffUs * 10L));
    }

    private async Task AdvanceToNextClipOrFinishAsync(int nextClipIndex)
    {
        var vm = _viewModel;
        if (_isAdvancingClipSegment || vm == null || !vm.Timeline.IsTimelinePlaying)
            return;

        _isAdvancingClipSegment = true;
        try
        {
            var proj = vm.Timeline.CurrentTimelineProjection;
            CancellationToken ct = _playStartCts?.Token ?? CancellationToken.None;
            if (nextClipIndex < proj.VideoClips.Count)
            {
                await StartPlaybackAtEffectiveUsAsync(vm, proj.VideoClips[nextClipIndex].TimelineStartUs, ct);
            }
            else if (vm.Timeline.IsLoopPlaybackEnabled && proj.VideoClips.Count > 0)
            {
                await StartPlaybackAtEffectiveUsAsync(vm, 0L, ct);
            }
            else
            {
                FinishPlaybackAtLastFrame();
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _isAdvancingClipSegment = false;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  预览请求路由与零闪烁表面切换（PhotoViewer ↔ D3D11VideoControl）
    // ══════════════════════════════════════════════════════════════

    public void HandleCanvasPreviewRequest(CanvasPreviewRequest request)
    {
        var vm = _viewModel;
        if (vm == null)
            return;

        _canvasPreviewDispatchCount++;

        bool resetTransform = request.ResetTransform;
        if (_forceNextStaticPreviewResetTransform && request.Kind == CanvasPreviewKind.StaticImagePath)
        {
            resetTransform = true;
            _forceNextStaticPreviewResetTransform = false;
        }

        // 相同静态图在解码途中再次触发非复位请求时跳过重复解码，避免闪烁；若待恢复缩放平移或强制复位则不跳过。
        if (request.Kind == CanvasPreviewKind.StaticImagePath &&
            !resetTransform &&
            !_pendingPostPreviewZoomPan.HasValue &&
            _previewCts is { IsCancellationRequested: false } &&
            !_videoHostContainer.IsVisible &&
            !string.IsNullOrWhiteSpace(request.ImagePath) &&
            string.Equals(_lastDisplayedStaticPreviewPath, request.ImagePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        CancelPreviewLoad();
        var ownedCts = new CancellationTokenSource();
        _previewCts = ownedCts;

        switch (request.Kind)
        {
            case CanvasPreviewKind.None:
                _lastDisplayedStaticPreviewPath = null;
                CancelPendingVideoReveal();
                _photoViewer.ClearImage();
                _videoHostContainer.IsVisible = false;
                _videoHostContainer.Opacity = 1.0;
                _photoViewer.IsVisible = true;
                _previewLoadingDrivenByPhotoViewer = false;
                vm.IsPreviewLoading = false;
                _onStaticPreviewPreparing?.Invoke();
                ReleaseOwnedPreviewCts(ownedCts);
                break;

            case CanvasPreviewKind.StaticImagePath when !string.IsNullOrWhiteSpace(request.ImagePath):
                _lastDisplayedStaticPreviewPath = request.ImagePath;
                _onStaticPreviewPreparing?.Invoke();
                _ = LoadStaticPreviewAsync(vm, request.ImagePath, resetTransform, ownedCts);
                break;

            case CanvasPreviewKind.VideoFrameIndex when request.FrameIndex >= 0:
                _lastDisplayedStaticPreviewPath = null;
                PresentVideoFrameOnMonitor(vm, request.FrameIndex, resetTransform, ownedCts);
                break;

            case CanvasPreviewKind.OppoOriginalPhoto when !string.IsNullOrWhiteSpace(request.ImagePath):
                _lastDisplayedStaticPreviewPath = null;
                _onStaticPreviewPreparing?.Invoke();
                _ = LoadOppoOriginalPreviewAsync(vm, request.ImagePath, ownedCts);
                break;

            case CanvasPreviewKind.ExternalVideoFrame when !string.IsNullOrWhiteSpace(request.ImagePath):
                _lastDisplayedStaticPreviewPath = null;
                PresentExternalVideoFrameOnMonitor(vm, request.ImagePath, request.TimestampUs, resetTransform, ownedCts);
                break;

            default:
                ReleaseOwnedPreviewCts(ownedCts);
                break;
        }
    }

    private void SwitchToPhotoViewerSurface(bool resetTransform)
    {
        CancelPendingVideoReveal();
        _postLayoutZoomRestoreGen++;

        (double Scale, double PanX, double PanY)? zoomPanToApply = null;
        bool fromCompareRestore = false;
        if (resetTransform)
        {
            _pendingPostPreviewZoomPan = null;
        }
        else if (_pendingPostPreviewZoomPan is { } pendingRestore)
        {
            _pendingPostPreviewZoomPan = null;
            zoomPanToApply = pendingRestore;
            fromCompareRestore = true;
        }
        else if (_videoHostContainer.IsVisible && _videoSurface != null)
        {
            zoomPanToApply = _videoSurface.GetZoomPanState();
        }

        // PhotoViewer 位于 VideoHostContainer 之上：先显现再应用缩放平移，随后隐藏视频宿主，实现零闪烁切换
        _photoViewer.IsVisible = true;

        if (resetTransform)
        {
            _photoViewer.ResetToFit();
            _videoSurface?.ResetToFit();
        }
        else if (zoomPanToApply is { } zp)
        {
            _photoViewer.ApplyZoomPanState(zp.Scale, zp.PanX, zp.PanY);
            if (fromCompareRestore)
            {
                int restoreGen = _postLayoutZoomRestoreGen;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || restoreGen != _postLayoutZoomRestoreGen || IsVideoMonitorActive)
                        return;
                    _photoViewer.ApplyZoomPanState(zp.Scale, zp.PanX, zp.PanY);
                    if (_viewModel != null)
                        _viewModel.CanvasZoomScale = _photoViewer.GetZoomPanState().Scale;
                }, DispatcherPriority.Loaded);
            }
        }

        _videoHostContainer.IsVisible = false;
        _videoHostContainer.Opacity = 1.0;

        if (_viewModel != null)
            _viewModel.CanvasZoomScale = _photoViewer.GetZoomPanState().Scale;
    }

    private void SwitchToVideoMonitorSurface(bool resetTransform, bool waitForPresentedFrame)
    {
        if (_videoSurface == null)
            return;

        CancelPendingVideoReveal();
        _postLayoutZoomRestoreGen++;

        (double Scale, double PanX, double PanY)? zoomPanToApply = null;
        bool fromCompareRestore = false;
        if (resetTransform)
        {
            _pendingPostPreviewZoomPan = null;
        }
        else if (_pendingPostPreviewZoomPan is { } pendingRestore)
        {
            _pendingPostPreviewZoomPan = null;
            zoomPanToApply = pendingRestore;
            fromCompareRestore = true;
        }
        else if (!_videoHostContainer.IsVisible && _photoViewer.HasImage)
        {
            zoomPanToApply = _photoViewer.GetZoomPanState();
        }

        bool keepPhotoTopUntilPresented =
            _photoViewer.IsVisible &&
            _photoViewer.HasImage &&
            (waitForPresentedFrame || !_videoSurface.HasPresentedCurrentSource);

        // 先在 PhotoViewer 下方使 VideoHostContainer 可见，再执行 ApplyZoomPanState，确保 Bounds 与布局生效
        if (keepPhotoTopUntilPresented)
            _videoHostContainer.Opacity = 0.0;
        else
            _videoHostContainer.Opacity = 1.0;

        _videoHostContainer.IsVisible = true;

        if (resetTransform)
        {
            _videoSurface.ResetToFit();
            _photoViewer.ResetToFit();
        }
        else if (zoomPanToApply is { } zp)
        {
            _videoSurface.ApplyZoomPanState(zp.Scale, zp.PanX, zp.PanY);
            if (fromCompareRestore)
            {
                int restoreGen = _postLayoutZoomRestoreGen;
                var targetSurface = _videoSurface;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || restoreGen != _postLayoutZoomRestoreGen ||
                        !IsVideoMonitorActive || !ReferenceEquals(_videoSurface, targetSurface))
                        return;
                    targetSurface.ApplyZoomPanState(zp.Scale, zp.PanX, zp.PanY);
                    if (_viewModel != null)
                        _viewModel.CanvasZoomScale = targetSurface.GetZoomPanState().Scale;
                }, DispatcherPriority.Loaded);
            }
        }

        if (_viewModel != null)
            _viewModel.CanvasZoomScale = _videoSurface.GetZoomPanState().Scale;

        if (!keepPhotoTopUntilPresented)
        {
            _photoViewer.IsVisible = false;
            _onStaticPreviewPreparing?.Invoke();
            return;
        }

        int switchGen = ++_surfaceSwitchGen;
        var surface = _videoSurface;
        _pendingRevealSurface = surface;

        void CompleteReveal()
        {
            if (_disposed || switchGen != _surfaceSwitchGen)
                return;
            CancelPendingVideoReveal();
            if (!_videoHostContainer.IsVisible || !ReferenceEquals(_videoSurface, surface))
                return;
            _videoHostContainer.Opacity = 1.0;
            _photoViewer.IsVisible = false;
            _onStaticPreviewPreparing?.Invoke();
            if (_viewModel != null)
                _viewModel.CanvasZoomScale = surface.GetZoomPanState().Scale;
        }

        EventHandler onPresented = (_, _) => CompleteReveal();
        _pendingRevealFirstFrameHandler = onPresented;
        _pendingRevealFrameHandler = onPresented;
        surface.FirstFramePresented += onPresented;
        surface.FramePresented += onPresented;

        // 120ms 安全兜底：即使目标帧与当前 GPU 槽位一致而未触发新帧回调，也绝不卡死静态覆层
        DispatcherTimer.RunOnce(CompleteReveal, TimeSpan.FromMilliseconds(FirstFrameRevealTimeoutMs));
    }

    private void CancelPendingVideoReveal()
    {
        _surfaceSwitchGen++;
        if (_pendingRevealSurface != null)
        {
            if (_pendingRevealFirstFrameHandler != null)
                _pendingRevealSurface.FirstFramePresented -= _pendingRevealFirstFrameHandler;
            if (_pendingRevealFrameHandler != null)
                _pendingRevealSurface.FramePresented -= _pendingRevealFrameHandler;
        }
        _pendingRevealFirstFrameHandler = null;
        _pendingRevealFrameHandler = null;
        _pendingRevealSurface = null;
    }

    private async Task LoadStaticPreviewAsync(
        EditViewModel vm,
        string imagePath,
        bool resetTransform,
        CancellationTokenSource ownedCts)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            bool ok = await _photoViewer.LoadImageAsync(imagePath, ThumbnailBuckets.PreviewLarge, resetTransform, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm))
                return;

            if (!ok)
            {
                _lastDisplayedStaticPreviewPath = null;
            }
            else if (!vm.Timeline.IsTimelinePlaying)
            {
                SwitchToPhotoViewerSurface(resetTransform);
            }
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
                _lastDisplayedStaticPreviewPath = null;
        }
        finally
        {
            ReleaseOwnedPreviewCts(ownedCts);
        }
    }

    private async Task LoadOppoOriginalPreviewAsync(
        EditViewModel vm,
        string primaryPath,
        CancellationTokenSource ownedCts)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            var orig = await EditTimingService.TryReadOriginalPhotoBytesAsync(primaryPath, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) || orig.Bytes is not { Length: > 0 })
                return;

            using var prepared = await ExportSourcePreparation.PrepareOriginalBytesAsync(orig.Bytes, ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm))
                return;

            bool ok = await _photoViewer.LoadImageAsync(prepared.Path, ThumbnailBuckets.PreviewLarge, resetTransform: false, ct);
            if (!ct.IsCancellationRequested && ok && ReferenceEquals(_viewModel, vm) && !vm.Timeline.IsTimelinePlaying)
                SwitchToPhotoViewerSurface(resetTransform: false);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            ReleaseOwnedPreviewCts(ownedCts);
        }
    }

    private void PresentVideoFrameOnMonitor(
        EditViewModel vm,
        int frameIndex,
        bool resetTransform,
        CancellationTokenSource ownedCts)
    {
        if (frameIndex < 0 || frameIndex >= vm.Timeline.TimelineFrames.Count)
        {
            ReleaseOwnedPreviewCts(ownedCts);
            return;
        }

        long targetPtsUs = Math.Max(0L, vm.Timeline.TimelineFrames[frameIndex].TimestampUs);
        long nowTick = Stopwatch.GetTimestamp();
        double dtMs = _lastScrubTick > 0
            ? (nowTick - _lastScrubTick) * 1000.0 / Stopwatch.Frequency
            : 1000.0;
        long jumpUs = Math.Abs(targetPtsUs - _lastScrubTargetUs);
        _lastScrubTick = nowTick;
        _lastScrubTargetUs = targetPtsUs;

        bool fastKeyframeHint = vm.Timeline.TotalDurationUs > 5_000_000L && dtMs < 35.0 && jumpUs > 900_000L;

        string? cachedProxyPath = null;
        bool useProxyForScrub = !vm.Cover.ShowingCover && vm.Timeline.TryGetCachedCompositeProxyPath(out cachedProxyPath);
        string? desiredPath = useProxyForScrub ? cachedProxyPath : vm.Timeline.ActivePlayableVideoPath;
        long scrubUs = useProxyForScrub ? Math.Max(0L, vm.Timeline.PlayheadEffectiveUs) : targetPtsUs;

        if (_player != null &&
            _videoSurfaceSupported &&
            !string.IsNullOrWhiteSpace(desiredPath) &&
            string.Equals(_loadedPlayerVideoPath, desiredPath, StringComparison.OrdinalIgnoreCase))
        {
            SwitchToVideoMonitorSurface(resetTransform, waitForPresentedFrame: !_videoHostContainer.IsVisible);
            _player.ScrubTo(TimeSpan.FromTicks(scrubUs * 10L), fastKeyframeHint);
            ReleaseOwnedPreviewCts(ownedCts);
            return;
        }

        _ = OpenAndScrubVideoMonitorAsync(
            vm,
            frameIndex,
            scrubUs,
            desiredPath,
            isCompositeProxy: useProxyForScrub,
            fastKeyframeHint,
            resetTransform,
            ownedCts);
    }

    private void PresentExternalVideoFrameOnMonitor(
        EditViewModel vm,
        string externalVideoPath,
        long sourcePtsUs,
        bool resetTransform,
        CancellationTokenSource ownedCts)
    {
        bool useProxyForScrub = vm.Timeline.TryGetCachedCompositeProxyPath(out string? cachedProxyPath);
        string desiredPath = useProxyForScrub && !string.IsNullOrWhiteSpace(cachedProxyPath)
            ? cachedProxyPath
            : externalVideoPath;
        long scrubUs = useProxyForScrub ? Math.Max(0L, vm.Timeline.PlayheadEffectiveUs) : Math.Max(0L, sourcePtsUs);

        if (_player != null &&
            _videoSurfaceSupported &&
            string.Equals(_loadedPlayerVideoPath, desiredPath, StringComparison.OrdinalIgnoreCase))
        {
            SwitchToVideoMonitorSurface(resetTransform, waitForPresentedFrame: !_videoHostContainer.IsVisible);
            _player.ScrubTo(TimeSpan.FromTicks(scrubUs * 10L), preferFastKeyframe: false);
            ReleaseOwnedPreviewCts(ownedCts);
            return;
        }

        _ = OpenAndScrubVideoMonitorAsync(
            vm,
            frameIndex: -1,
            scrubUs,
            desiredPath,
            isCompositeProxy: useProxyForScrub,
            fastKeyframeHint: false,
            resetTransform,
            ownedCts);
    }

    private async Task OpenAndScrubVideoMonitorAsync(
        EditViewModel vm,
        int frameIndex,
        long targetScrubUs,
        string? preferredVideoPath,
        bool isCompositeProxy,
        bool fastKeyframeHint,
        bool resetTransform,
        CancellationTokenSource ownedCts)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            bool usingPreferred = !string.IsNullOrWhiteSpace(preferredVideoPath) && File.Exists(preferredVideoPath);
            string? videoPath = usingPreferred
                ? preferredVideoPath
                : (vm.Timeline.ActivePlayableVideoPath ?? await vm.GetPlayableMotionVideoAsync(ct: ct));
            if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) ||
                string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                return;

            bool ready = await EnsurePlayerOpenedForVideoAsync(
                videoPath,
                isCompositeProxy: usingPreferred && isCompositeProxy,
                ct);
            if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) || vm.Timeline.IsTimelinePlaying)
                return;

            if (ready && _player != null && _videoSurfaceSupported)
            {
                SwitchToVideoMonitorSurface(resetTransform, waitForPresentedFrame: true);
                long latestUs = vm.Timeline.TryGetCachedCompositeProxyPath(out string? p) &&
                                string.Equals(p, videoPath, StringComparison.OrdinalIgnoreCase)
                    ? Math.Max(0L, vm.Timeline.PlayheadEffectiveUs)
                    : (vm.Timeline.PlayheadTimelineFrame?.TimestampUs ?? targetScrubUs);
                _player.ScrubTo(TimeSpan.FromTicks(Math.Max(0L, latestUs) * 10L), fastKeyframeHint);
                return;
            }

            // Headless / offscreen fallback when GPU compositor interop is unavailable
            ExtractedBgraFrame? fallback = await Task.Run(() =>
                NativeVideoFrameExtractor.TryExtractFrameBgra32(
                    videoPath,
                    targetScrubUs,
                    frameIndex == 0 ? 0 : -1,
                    maxDimension: 1280,
                    exactSeek: true,
                    ct: ct),
                CancellationToken.None);

            if (fallback == null)
                return;

            if (ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) || vm.Timeline.IsTimelinePlaying)
            {
                fallback.Bitmap.Dispose();
                return;
            }

            // Keep the previous image visible during background decode, then atomically swap via double-buffered SetExternalBitmap
            // (which deterministically detaches and releases any prior BitmapLease without clearing the canvas).
            var previousFallback = _ownedFallbackBitmap;
            _ownedFallbackBitmap = fallback.Bitmap;
            _photoViewer.SetExternalBitmap(fallback.Bitmap, resetTransform);
            previousFallback?.Dispose();
            SwitchToPhotoViewerSurface(resetTransform);
        }
        catch (OperationCanceledException) { }
        finally
        {
            ReleaseOwnedPreviewCts(ownedCts);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  D3D11 播放器预热、合成代理 Pin 与可取消预热
    // ══════════════════════════════════════════════════════════════

    public void SchedulePlayerWarmupIfReady()
    {
        CancelWarmup();
        var vm = _viewModel;
        if (vm == null || !_isVisualAttached())
            return;

        string? videoPath = vm.Timeline.ActivePlayableVideoPath;
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
            return;

        var ownedCts = new CancellationTokenSource();
        _warmupCts = ownedCts;
        _ = WarmupPlayerAsync(vm, videoPath, ownedCts);
    }

    private async Task WarmupPlayerAsync(EditViewModel vm, string videoPath, CancellationTokenSource ownedCts)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            bool opened = await EnsurePlayerOpenedForVideoAsync(videoPath, isCompositeProxy: false, ct);
            if (!opened || ct.IsCancellationRequested || !ReferenceEquals(_viewModel, vm) || _player == null)
                return;

            SyncPlayerLoopAndAudio();

            if (!vm.Timeline.IsTimelinePlaying &&
                vm.Timeline.PlayheadTimelineFrame is { } phFrame &&
                vm.Timeline.IsFrameRenderedViaVideoMonitor(phFrame))
            {
                SwitchToVideoMonitorSurface(resetTransform: false, waitForPresentedFrame: true);
                _player.ScrubTo(TimeSpan.FromTicks(Math.Max(0L, phFrame.TimestampUs) * 10L), preferFastKeyframe: false);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            Interlocked.CompareExchange(ref _warmupCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    private void OnCompositeProxyReady(string proxyPath)
    {
        var vm = _viewModel;
        if (vm == null)
            return;

        vm.Timeline.InvalidateCachedCompositeProxyLookup();
        if (vm.Timeline.IsTimelinePlaying || string.IsNullOrWhiteSpace(proxyPath) || !File.Exists(proxyPath))
            return;
        if (string.Equals(_loadedPlayerVideoPath, proxyPath, StringComparison.OrdinalIgnoreCase))
            return;

        CancelProxyPrewarm();
        var ownedCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _proxyPrewarmCts = ownedCts;
        _ = PrewarmCompositeProxyAsync(vm, vm.CurrentDocument, proxyPath, ownedCts);
    }

    private async Task PrewarmCompositeProxyAsync(
        EditViewModel vm,
        EditDocument? expectedDoc,
        string proxyPath,
        CancellationTokenSource ownedCts)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            bool opened = await EnsurePlayerOpenedForVideoAsync(proxyPath, isCompositeProxy: true, ct);
            if (!opened || ct.IsCancellationRequested || _player == null)
                return;
            if (!ReferenceEquals(_viewModel, vm) || !ReferenceEquals(vm.CurrentDocument, expectedDoc))
                return;
            if (vm.Timeline.IsTimelinePlaying || vm.Cover.ShowingCover)
                return;

            if (vm.Timeline.TryGetCachedCompositeProxyPath(out string? currentProxy) &&
                string.Equals(currentProxy, proxyPath, StringComparison.OrdinalIgnoreCase))
            {
                long effUs = Math.Max(0L, vm.Timeline.PlayheadEffectiveUs);
                _player.ScrubTo(TimeSpan.FromTicks(effUs * 10L), preferFastKeyframe: false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Debug($"Composite proxy pre-warm skipped: {ex.Message}", LogSource.UI);
        }
        finally
        {
            Interlocked.CompareExchange(ref _proxyPrewarmCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    private async Task<bool> EnsurePlayerOpenedForVideoAsync(string videoPath, bool isCompositeProxy, CancellationToken ct)
    {
        await _playerOpenGate.WaitAsync(ct);
        try
        {
            await EnsureVideoSurfaceAsync(ct);
            var vm = _viewModel;
            if (ct.IsCancellationRequested || vm == null || _player == null || !_videoSurfaceSupported)
                return false;

            bool isProxy = isCompositeProxy ||
                           (vm.Timeline.TryGetCachedCompositeProxyPath(out string? cachedProxy) &&
                            !string.IsNullOrWhiteSpace(cachedProxy) &&
                            string.Equals(cachedProxy, videoPath, StringComparison.OrdinalIgnoreCase));

            if (string.Equals(_loadedPlayerVideoPath, videoPath, StringComparison.OrdinalIgnoreCase))
            {
                _loadedPlayerIsProxy = isProxy;
                if (isProxy)
                    vm.Timeline.PinActiveProxyPath(videoPath);
                else
                    vm.Timeline.ClearPinnedProxyPath();
                return true;
            }

            // 在 OpenAsync 前先 Pin 住代理路径，防止后台 LRU 在打开瞬间淘汰临时文件
            string? previousPinnedPath = _loadedPlayerIsProxy ? _loadedPlayerVideoPath : null;
            if (isProxy)
                vm.Timeline.PinActiveProxyPath(videoPath);

            var player = _player;
            _videoSurface?.ResetPresentationState();
            bool opened = await player.OpenAsync(videoPath, autoPlay: false, ct);
            if (opened && ReferenceEquals(_player, player) && ReferenceEquals(_viewModel, vm))
            {
                _loadedPlayerVideoPath = videoPath;
                _loadedPlayerIsProxy = isProxy;
                if (isProxy)
                    vm.Timeline.PinActiveProxyPath(videoPath);
                else
                    vm.Timeline.ClearPinnedProxyPath();
                SyncPlayerLoopAndAudio();
                return true;
            }

            if (isProxy && ReferenceEquals(_viewModel, vm))
            {
                if (!string.IsNullOrWhiteSpace(previousPinnedPath))
                    vm.Timeline.PinActiveProxyPath(previousPinnedPath);
                else
                    vm.Timeline.ClearPinnedProxyPath();
            }
            return false;
        }
        finally
        {
            _playerOpenGate.Release();
        }
    }

    private async Task EnsureVideoSurfaceAsync(CancellationToken ct = default)
    {
        if (_videoSurfaceChecked && (_player != null || !_videoSurfaceSupported))
            return;

        if (!_isVisualAttached())
            return;

        TeardownPlayerAndSurface();

        var surface = new D3D11VideoControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        surface.ScaleChanged += scale =>
            UiDispatcher.Instance.Post(() =>
            {
                if (!_disposed && IsVideoMonitorActive && _viewModel != null)
                    _viewModel.CanvasZoomScale = scale;
            });
        _videoSurface = surface;
        _videoHostContainer.Child = surface;

        D3D11SurfaceCapabilities caps = await surface.SurfaceReadyTask.WaitAsync(ct);
        if (!ReferenceEquals(_videoSurface, surface) || ct.IsCancellationRequested)
            return;

        _videoSurfaceChecked = true;
        _videoSurfaceSupported = caps.IsSupported;
        if (!caps.IsSupported)
            return;

        _player = new NativeD3D11VideoPlayer(
            adapterLuid: caps.AdapterLuid,
            headless: false,
            preferNtHandle: caps.PreferNtHandle,
            preferKeyedMutex: caps.PreferKeyedMutex);
        _player.PositionChanged += OnPlayerPositionChanged;
        _player.StateChanged += OnPlayerStateChanged;
        surface.Player = _player;
    }

    public void TeardownPlayerAndSurface()
    {
        CancelPendingVideoReveal();
        _loadedPlayerVideoPath = null;
        _loadedPlayerIsProxy = false;
        _videoSurfaceChecked = false;
        _videoSurfaceSupported = false;
        _viewModel?.Timeline.ClearPinnedProxyPath();

        if (_videoSurface != null)
        {
            _videoSurface.Player = null;
            _videoSurface = null;
        }

        _videoHostContainer.Child = null;
        _videoHostContainer.IsVisible = false;
        _videoHostContainer.Opacity = 1.0;
        _photoViewer.IsVisible = true;

        if (_player != null)
        {
            _player.PositionChanged -= OnPlayerPositionChanged;
            _player.StateChanged -= OnPlayerStateChanged;
            _player.Dispose();
            _player = null;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  音频联动与播放器事件回调
    // ══════════════════════════════════════════════════════════════

    public void SyncPlayerLoopAndAudio()
    {
        var vm = _viewModel;
        if (_player == null || vm == null)
            return;
        UpdateRealtimeAudioForEffectiveUs(vm.Timeline.PlayheadEffectiveUs);
    }

    private void UpdateRealtimeAudioForEffectiveUs(long effectiveUs)
    {
        var vm = _viewModel;
        if (_player == null || vm == null)
            return;

        bool isProxyLoaded = _isPlayingCompositeProxy ||
                             _loadedPlayerIsProxy ||
                             (vm.Timeline.TryGetCachedCompositeProxyPath(out string? cachedProxy) &&
                              !string.IsNullOrWhiteSpace(cachedProxy) &&
                              string.Equals(_loadedPlayerVideoPath, cachedProxy, StringComparison.OrdinalIgnoreCase));
        if (isProxyLoaded)
        {
            bool shouldMuteProxy = vm.IsMuted || vm.Timeline.DraftRemoveAudio;
            if (_player.IsMuted != shouldMuteProxy)
                _player.IsMuted = shouldMuteProxy;
            _player.Volume = Math.Clamp(vm.Timeline.DraftVolumePercent / 100.0, 0.0, 2.0);
            return;
        }

        var audioClip = vm.Timeline.CurrentTimelineProjection.FindAudioClipAt(effectiveUs);
        bool clipMuted = audioClip is null || audioClip.Value.Clip.IsMuted || audioClip.Value.Clip.IsSilenceSpacer;
        bool shouldMute = vm.IsMuted || vm.Timeline.DraftRemoveAudio || (vm.HasAudioTrack && clipMuted);
        if (_player.IsMuted != shouldMute)
            _player.IsMuted = shouldMute;

        double clipVol = audioClip.HasValue ? (audioClip.Value.Clip.VolumePercent / 100.0) : 1.0;
        _player.Volume = Math.Clamp((vm.Timeline.DraftVolumePercent / 100.0) * clipVol, 0.0, 2.0);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var vm = _viewModel;
        if (vm == null)
            return;

        if (e.PropertyName == nameof(EditViewModel.CurrentDocument))
        {
            if (!ReferenceEquals(_trackedDocument, vm.CurrentDocument))
            {
                _trackedDocument = vm.CurrentDocument;
                CancelProxyPrewarm();
                CancelWarmup();
                if (vm.CurrentDocument == null)
                {
                    _loadedPlayerVideoPath = null;
                    _loadedPlayerIsProxy = false;
                    vm.Timeline.ClearPinnedProxyPath();
                }
            }
            return;
        }

        if (e.PropertyName is nameof(EditViewModel.CurrentDraft) or
            nameof(EditViewModel.IsMuted))
        {
            SyncPlayerLoopAndAudio();
        }
    }

    private void OnTimelinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(EditTimelineViewModel.DraftVolumePercent) or
            nameof(EditTimelineViewModel.DraftRemoveAudio))
        {
            SyncPlayerLoopAndAudio();
        }
    }

    private void OnVideoPlaybackSourceInvalidated()
    {
        PauseIfPlaying();
        CancelProxyPrewarm();
        _loadedPlayerVideoPath = null;
        _loadedPlayerIsProxy = false;
        _viewModel?.Timeline.ClearPinnedProxyPath();
        SchedulePlayerWarmupIfReady();
    }

    private void OnPlayerPositionChanged(object? sender, TimeSpan pos)
    {
        UiDispatcher.Instance.Post(() =>
        {
            var vm = _viewModel;
            if (_disposed || vm == null || !vm.Timeline.IsTimelinePlaying || _isAdvancingClipSegment)
                return;

            if (_isPlayingCompositeProxy)
            {
                long proxyUs = Math.Max(0L, pos.Ticks / 10L);
                vm.Timeline.UpdateEffectivePlaybackPosition(proxyUs);
                PlaybackVisualSyncRequested?.Invoke(pos);
                return;
            }

            var proj = vm.Timeline.CurrentTimelineProjection;
            if (_activePlayingClipIndex < 0 || _activePlayingClipIndex >= proj.VideoClips.Count)
                return;

            var pc = proj.VideoClips[_activePlayingClipIndex];
            if (pc.Clip.IsStatic || pc.Clip.FrameImagePath is not null)
                return;

            long srcPosUs = Math.Max(0L, pos.Ticks / 10L);
            bool hasNextClip = _activePlayingClipIndex < proj.VideoClips.Count - 1;
            bool isTrimmedEnd = pc.Clip.SourceEndUs < pc.Clip.SourceDurationUs - 25_000L;
            if ((hasNextClip || isTrimmedEnd) && srcPosUs >= pc.Clip.SourceEndUs - 16_000L)
            {
                _ = AdvanceToNextClipOrFinishAsync(_activePlayingClipIndex + 1);
                return;
            }

            long localOffsetUs = Math.Clamp(srcPosUs - pc.Clip.SourceStartUs, 0L, pc.DurationUs);
            long effUs = pc.TimelineStartUs + localOffsetUs;

            UpdateRealtimeAudioForEffectiveUs(effUs);
            vm.Timeline.UpdateEffectivePlaybackPosition(effUs);
            PlaybackVisualSyncRequested?.Invoke(TimeSpan.FromTicks(effUs * 10L));
        });
    }

    private void OnPlayerStateChanged(object? sender, VideoPlaybackState state)
    {
        UiDispatcher.Instance.Post(() =>
        {
            var vm = _viewModel;
            if (_disposed || vm == null)
                return;

            if (state == VideoPlaybackState.Ended && vm.Timeline.IsTimelinePlaying && !_isAdvancingClipSegment)
            {
                if (_isPlayingCompositeProxy)
                    FinishPlaybackAtLastFrame();
                else
                    _ = AdvanceToNextClipOrFinishAsync(_activePlayingClipIndex + 1);
            }
        });
    }

    private void OnPhotoViewerScaleChanged(double scale)
    {
        UiDispatcher.Instance.Post(() =>
        {
            if (!_disposed && !IsVideoMonitorActive && _viewModel != null)
                _viewModel.CanvasZoomScale = scale;
        });
    }

    private void OnPhotoViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != PhotoViewer.IsLoadingProperty || _viewModel == null)
            return;

        bool loading = _photoViewer.IsLoading;
        if (loading)
        {
            _previewLoadingDrivenByPhotoViewer = true;
            _viewModel.IsPreviewLoading = true;
        }
        else if (_previewLoadingDrivenByPhotoViewer)
        {
            _previewLoadingDrivenByPhotoViewer = false;
            _viewModel.IsPreviewLoading = false;
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  Owned-CTS 取消与资源清理辅助
    // ══════════════════════════════════════════════════════════════

    private void CancelAllAsyncOperations()
    {
        CancelPreviewLoad();
        CancelPlayStart();
        CancelWarmup();
        CancelProxyPrewarm();
        StopStaticClipPlaybackTimer();
        CancelPendingVideoReveal();
    }

    private void CancelPreviewLoad()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _previewCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void ReleaseOwnedPreviewCts(CancellationTokenSource ownedCts)
    {
        Interlocked.CompareExchange(ref _previewCts, null, ownedCts);
        try { ownedCts.Dispose(); }
        catch { }
    }

    private void CancelPlayStart()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _playStartCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void CancelWarmup()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _warmupCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void CancelProxyPrewarm()
    {
        CancellationTokenSource? prev = Interlocked.Exchange(ref _proxyPrewarmCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void StopStaticClipPlaybackTimer()
    {
        if (_staticClipPlaybackTimer != null)
        {
            _staticClipPlaybackTimer.Stop();
            _staticClipPlaybackTimer = null;
        }
    }

    private void DisposeOwnedFallbackBitmap()
    {
        if (_ownedFallbackBitmap != null)
        {
            _photoViewer.SetExternalBitmap(null);
            _ownedFallbackBitmap.Dispose();
            _ownedFallbackBitmap = null;
        }
    }
}
