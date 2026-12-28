using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Helpers;

namespace LivePhotoBox.Controls;

/// <summary>
/// Full-overlay media lightbox powered by ThumbnailCacheService (BitmapLease), PhotoViewer,
/// and Phase 0 pure D3D11 zero-copy video player (D3D11VideoControl + NativeD3D11VideoPlayer).
/// Supports rapid keyboard/wheel navigation (cancelling stale requests & prefetching neighbors),
/// static <-> Live Photo toggle, pure video transport controls, and virtualized filmstrip navigation.
/// </summary>
public partial class LightboxPreview : UserControl
{
    private const int PreloadForward = 4;
    private const int PreloadBackward = 2;

    private readonly ObservableCollection<LightboxItem> _stripItems = [];
    private IReadOnlyList<LightboxItem> _items = [];
    private int _currentIndex = -1;
    private int _lastDirection = 1;
    private bool _syncingStripSelection;

    private CancellationTokenSource? _itemLoadCts;
    private CancellationTokenSource? _prefetchCts;
    private CancellationTokenSource? _liveProbeCts;

    private static readonly IBrush LiveToggleIdleBg = new SolidColorBrush(Color.Parse("#CC1A1D24"));
    private static readonly IBrush TransportLoopInactiveBrush = new SolidColorBrush(Color.Parse("#88FFFFFF"));

    private D3D11VideoControl? _videoControl;
    private NativeD3D11VideoPlayer? _videoPlayer;
    private global::Avalonia.Media.Imaging.Bitmap? _ownedExternalBitmap;
    private IInputElement? _previousFocusedElement;
    private bool _isPlayingVideoMode;
    private bool _isPlayingLiveOverlay;
    private bool _isStartingLiveOverlay;
    private bool _isSeekingSlider;
    private bool _updatingSliderFromPlayer;
    private bool _isMuted;
    private bool _isLooping = true;
    private bool _isClosingAnimated;
    private int _transitionGeneration;
    private int _switchAnimGeneration;
    private int _spinnerGeneration;
    private int _positionUiPending;
    private long _latestPendingPositionTicks;
    private double _wheelDeltaAccumulator;
    private long _lastWheelNavigateTickMs;

    public bool SuppressTransitions { get; set; }
    public bool IsOpen => IsVisible && !_isClosingAnimated;
    public int CurrentIndex => _currentIndex;
    public LightboxItem? CurrentItem => _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;

    public event EventHandler? Opened;
    public event EventHandler? Closed;

    public LightboxPreview()
    {
        InitializeComponent();

        ThumbnailStripList.ItemsSource = _stripItems;
        StagePhotoViewer.ScaleChanged += OnPhotoViewerScaleChanged;

        // Per Phase 0 finding: Avalonia Slider marks PointerPressed/Released handled internally.
        TransportSlider.AddHandler(PointerPressedEvent, OnTransportSliderPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        TransportSlider.AddHandler(PointerReleasedEvent, OnTransportSliderPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        TransportSlider.AddHandler(PointerCaptureLostEvent, OnTransportSliderPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        TransportSlider.PropertyChanged += OnTransportSliderPropertyChanged;

        AddHandler(KeyDownEvent, OnLightboxKeyDown, RoutingStrategies.Tunnel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Close();
        StageSpinner.IsVisible = false;
        StageSpinnerRing.IsActive = false;
        base.OnDetachedFromVisualTree(e);
    }

    public async Task ShowAsync(IReadOnlyList<string> paths, int startIndex = 0)
    {
        IReadOnlyList<LightboxItem> items = await LiveMediaSourceResolver
            .BuildItemsFromPathsAsync(paths, detectEmbeddedLive: false)
            .ConfigureAwait(true);

        if (items.Count == 0)
            return;

        int safeStart = Math.Clamp(startIndex, 0, items.Count - 1);
        await ShowAsync(items, safeStart);
    }

    public async Task ShowAsync(IReadOnlyList<LightboxItem> items, int startIndex = 0)
    {
        if (items == null || items.Count == 0)
            return;

        _items = items;
        _stripItems.Clear();
        foreach (LightboxItem item in items)
            _stripItems.Add(item);

        bool wasAlreadyOpen = IsVisible && !_isClosingAnimated;
        if (!wasAlreadyOpen)
            _previousFocusedElement = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        _isClosingAnimated = false;
        _wheelDeltaAccumulator = 0;
        int gen = ++_transitionGeneration;

        ThumbnailStripBar.IsVisible = items.Count > 1;
        IsVisible = true;
        Focus();
        Opened?.Invoke(this, EventArgs.Empty);

        if (!wasAlreadyOpen && ShouldAnimate(out TopLevel? topLevel))
        {
            StartOpenTransition(topLevel!, gen);
        }
        else
        {
            LightboxOverlay.Opacity = 1.0;
            StageHost.RenderTransform = null;
        }

        int safeStart = Math.Clamp(startIndex, 0, items.Count - 1);
        await ShowItemAsync(safeStart, direction: 1, animateSwitch: false);
    }

    public void ShowBitmap(global::Avalonia.Media.Imaging.Bitmap bitmap, string title, bool ownBitmap = false)
    {
        if (bitmap == null) return;

        CancelAllBackgroundWork();
        HideVideoStage(disposePlayer: false);

        if (!ReferenceEquals(_ownedExternalBitmap, bitmap))
            _ownedExternalBitmap?.Dispose();
        _ownedExternalBitmap = ownBitmap ? bitmap : null;

        _items = [];
        _stripItems.Clear();
        _currentIndex = 0;

        bool wasAlreadyOpen = IsVisible && !_isClosingAnimated;
        if (!wasAlreadyOpen)
            _previousFocusedElement = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        _isClosingAnimated = false;
        int gen = ++_transitionGeneration;

        ThumbnailStripBar.IsVisible = false;
        PrevNavButton.IsVisible = false;
        NextNavButton.IsVisible = false;
        LiveToggleButton.IsVisible = false;
        StagePhotoViewer.IsVisible = true;
        ZoomToolbar.IsVisible = true;

        TitleFileName.Text = title;
        CounterText.Text = "1 / 1";
        MetaInfoText.Text = $"{bitmap.PixelSize.Width} × {bitmap.PixelSize.Height}";
        MetaInfoPill.IsVisible = true;

        IsVisible = true;
        StagePhotoViewer.Opacity = 1.0;
        StagePhotoViewer.SetExternalBitmap(bitmap, resetTransform: true);
        UpdateZoomPercentText(StagePhotoViewer.CurrentScale);
        Focus();
        Opened?.Invoke(this, EventArgs.Empty);

        if (!wasAlreadyOpen && ShouldAnimate(out TopLevel? topLevel))
        {
            StartOpenTransition(topLevel!, gen);
        }
        else
        {
            LightboxOverlay.Opacity = 1.0;
            StageHost.RenderTransform = null;
        }
    }

    public void DismissAnimated()
    {
        if (!IsVisible || _isClosingAnimated)
            return;

        if (!ShouldAnimate(out TopLevel? topLevel))
        {
            Close();
            return;
        }

        _isClosingAnimated = true;
        int gen = ++_transitionGeneration;
        CancelAllBackgroundWork();
        if (_videoPlayer != null)
            _videoPlayer.Pause();

        double startOpacity = LightboxOverlay.Opacity;
        var scale = new ScaleTransform(1.0, 1.0);
        StageHost.RenderTransform = scale;
        var sw = Stopwatch.StartNew();
        const double durationMs = 105.0;

        void Step(TimeSpan _)
        {
            if (_transitionGeneration != gen || !_isClosingAnimated)
                return;

            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            double eased = t * t;
            LightboxOverlay.Opacity = startOpacity * (1.0 - eased);
            double s = 1.0 - 0.015 * eased;
            scale.ScaleX = s;
            scale.ScaleY = s;

            if (t < 1.0)
            {
                topLevel!.RequestAnimationFrame(Step);
            }
            else
            {
                Close();
            }
        }

        topLevel!.RequestAnimationFrame(Step);
    }

    public void Close()
    {
        ++_transitionGeneration;
        ++_switchAnimGeneration;
        _isClosingAnimated = false;
        StageSpinner.IsVisible = false;
        StageSpinnerRing.IsActive = false;

        if (!IsVisible && _videoPlayer == null && !StagePhotoViewer.HasImage)
            return;

        CancelAllBackgroundWork();
        TeardownVideoPlayer();
        StagePhotoViewer.ClearImage();
        _ownedExternalBitmap?.Dispose();
        _ownedExternalBitmap = null;
        StagePhotoViewer.Opacity = 1.0;
        StageHost.RenderTransform = null;
        LightboxOverlay.Opacity = 1.0;

        _items = [];
        _stripItems.Clear();
        _currentIndex = -1;
        _isStartingLiveOverlay = false;
        IsVisible = false;
        if (_previousFocusedElement is { } prevFocus)
        {
            _previousFocusedElement = null;
            try { prevFocus.Focus(); } catch { }
        }
        Closed?.Invoke(this, EventArgs.Empty);
    }

    public Task NavigateNextAsync()
    {
        if (_items.Count <= 1 || _currentIndex < 0) return Task.CompletedTask;
        int next = (_currentIndex + 1) % _items.Count;
        return ShowItemAsync(next, direction: 1, animateSwitch: true);
    }

    public Task NavigatePreviousAsync()
    {
        if (_items.Count <= 1 || _currentIndex < 0) return Task.CompletedTask;
        int prev = (_currentIndex - 1 + _items.Count) % _items.Count;
        return ShowItemAsync(prev, direction: -1, animateSwitch: true);
    }

    // ── Core Item Presentation ────────────────────────────────────

    private async Task ShowItemAsync(int index, int direction, bool animateSwitch = false)
    {
        if (index < 0 || index >= _items.Count)
            return;

        CancelItemLoadAndProbe();
        var itemCts = new CancellationTokenSource();
        _itemLoadCts = itemCts;
        CancellationToken token = itemCts.Token;

        _currentIndex = index;
        _lastDirection = direction;
        LightboxItem item = _items[index];

        TitleFileName.Text = item.FileName;
        CounterText.Text = $"{index + 1} / {_items.Count}";
        PrevNavButton.IsVisible = _items.Count > 1;
        NextNavButton.IsVisible = _items.Count > 1;
        MetaInfoPill.IsVisible = false;

        _syncingStripSelection = true;
        try
        {
            ThumbnailStripList.SelectedIndex = index;
            ThumbnailStripList.ScrollIntoView(index);
        }
        finally
        {
            _syncingStripSelection = false;
        }

        if (item.IsPureVideo)
        {
            StagePhotoViewer.ClearImage();
            StagePhotoViewer.IsVisible = false;
            ZoomToolbar.IsVisible = false;
            LiveToggleButton.IsVisible = false;
            _isPlayingLiveOverlay = false;

            await StartVideoStageAsync(item.ImagePath, loop: true, token);
        }
        else
        {
            HideVideoStage(disposePlayer: false);
            StagePhotoViewer.IsVisible = true;
            ZoomToolbar.IsVisible = true;
            UpdateLiveToggleUi(item, playing: false);

            int targetBucket = ComputeViewportBucket();
            bool loaded = await StagePhotoViewer.LoadImageAsync(
                item.ImagePath,
                bucketPx: targetBucket,
                resetTransform: true,
                externalCt: token);

            if (token.IsCancellationRequested || _currentIndex != index)
                return;

            if (loaded)
            {
                int w = StagePhotoViewer.NaturalPixelWidth;
                int h = StagePhotoViewer.NaturalPixelHeight;
                MetaInfoText.Text = FormatUserFriendlyMetaInfoCore(item, w, h, totalBytes: null);
                MetaInfoPill.IsVisible = true;
                _ = PopulateMetaInfoFileSizeAsync(item, index, w, h, token);

                if (animateSwitch && ShouldAnimate(out TopLevel? switchTopLevel))
                    StartItemSwitchFade(switchTopLevel!);
                else
                    StagePhotoViewer.Opacity = 1.0;
            }
            else
            {
                MetaInfoText.Text = LocalizationService.Instance.IsChineseUi
                    ? "无法预览此图像"
                    : "Unable to decode image";
                MetaInfoPill.IsVisible = true;
            }

            UpdateZoomPercentText(StagePhotoViewer.CurrentScale);

            // Background probe for single-file embedded Live Photo if not already known
            if (!item.IsLivePhoto && string.IsNullOrWhiteSpace(item.VideoPath))
            {
                _ = ProbeLiveInBackgroundAsync(item, index);
            }
        }

        if (!token.IsCancellationRequested)
        {
            PrefetchNeighbors(index, direction);
        }
    }

    private async Task ProbeLiveInBackgroundAsync(LightboxItem item, int expectedIndex)
    {
        var cts = new CancellationTokenSource();
        _liveProbeCts = cts;
        CancellationToken token = cts.Token;

        try
        {
            LiveMediaSourceResolver.LiveProbeInfo info = await LiveMediaSourceResolver
                .ProbeAsync(item.ImagePath, token)
                .ConfigureAwait(false);

            if (token.IsCancellationRequested || !info.IsLivePhoto)
                return;

            item.AppendedVideoLength = info.AppendedVideoLength;
            item.IsLivePhoto = true;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsOpen || _currentIndex != expectedIndex || !ReferenceEquals(CurrentItem, item))
                    return;

                UpdateLiveToggleUi(item, playing: _isPlayingLiveOverlay);
                if (StagePhotoViewer.HasImage)
                {
                    int w = StagePhotoViewer.NaturalPixelWidth;
                    int h = StagePhotoViewer.NaturalPixelHeight;
                    MetaInfoText.Text = FormatUserFriendlyMetaInfoCore(item, w, h, totalBytes: null);
                    MetaInfoPill.IsVisible = true;
                    _ = PopulateMetaInfoFileSizeAsync(item, expectedIndex, w, h, token);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Switched away before probe finished.
        }
    }

    private async Task PopulateMetaInfoFileSizeAsync(LightboxItem item, int expectedIndex, int pixelWidth, int pixelHeight, CancellationToken ct)
    {
        try
        {
            long? bytes = await Task.Run<long?>(() =>
            {
                if (ct.IsCancellationRequested || !File.Exists(item.ImagePath))
                    return null;
                long total = new FileInfo(item.ImagePath).Length;
                if (!string.IsNullOrWhiteSpace(item.VideoPath) && File.Exists(item.VideoPath))
                    total += new FileInfo(item.VideoPath).Length;
                return total > 0 ? total : null;
            }, ct).ConfigureAwait(false);

            if (bytes == null || ct.IsCancellationRequested)
                return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsOpen || _currentIndex != expectedIndex || !ReferenceEquals(CurrentItem, item))
                    return;
                MetaInfoText.Text = FormatUserFriendlyMetaInfoCore(item, pixelWidth, pixelHeight, bytes);
                MetaInfoPill.IsVisible = true;
            });
        }
        catch
        {
            // Optional file size display.
        }
    }

    private static string FormatUserFriendlyMetaInfoCore(LightboxItem item, int pixelWidth, int pixelHeight, long? totalBytes)
    {
        var parts = new List<string>(4);
        if (pixelWidth > 0 && pixelHeight > 0)
            parts.Add($"{pixelWidth} × {pixelHeight}");

        string ext = Path.GetExtension(item.ImagePath)?.TrimStart('.').ToUpperInvariant() ?? string.Empty;
        if (!string.IsNullOrEmpty(ext))
            parts.Add(ext == "JPEG" ? "JPG" : ext);

        if (totalBytes is > 0)
            parts.Add(FileSizeFormatter.Format(totalBytes.Value));

        if (item.IsLivePhoto)
            parts.Add("LIVE");

        return string.Join(" · ", parts);
    }

    private void PrefetchNeighbors(int centerIndex, int direction)
    {
        CancellationTokenSource? old = _prefetchCts;
        _prefetchCts = new CancellationTokenSource();
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }

        if (_items.Count <= 1) return;

        CancellationToken token = _prefetchCts.Token;
        int bucket = ComputeViewportBucket();

        int forward = direction >= 0 ? PreloadForward : PreloadBackward;
        int backward = direction >= 0 ? PreloadBackward : PreloadForward;

        int count = _items.Count;
        var scheduled = new HashSet<int> { centerIndex };
        for (int offset = 1; offset <= forward; offset++)
        {
            int idx = (centerIndex + offset) % count;
            if (scheduled.Add(idx) && !_items[idx].IsPureVideo)
                ThumbnailCacheService.Instance.Prefetch(_items[idx].ImagePath, bucket, token);
        }

        for (int offset = 1; offset <= backward; offset++)
        {
            int idx = ((centerIndex - offset) % count + count) % count;
            if (scheduled.Add(idx) && !_items[idx].IsPureVideo)
                ThumbnailCacheService.Instance.Prefetch(_items[idx].ImagePath, bucket, token);
        }
    }

    private int ComputeViewportBucket()
    {
        TopLevel? tl = TopLevel.GetTopLevel(this);
        double renderScale = tl?.RenderScaling is > 0 ? tl.RenderScaling : 1.0;
        double logicalEdge = Math.Max(Bounds.Width, Bounds.Height);
        if (logicalEdge <= 1 && tl != null)
            logicalEdge = Math.Max(tl.ClientSize.Width, tl.ClientSize.Height);

        double edge = logicalEdge * renderScale;
        if (edge <= 0)
            return ThumbnailBuckets.PreviewLarge;

        return ThumbnailBuckets.QuantizeViewport(Math.Clamp(edge, ThumbnailBuckets.PreviewMedium, ThumbnailBuckets.PreviewUltra));
    }

    // ── Pure D3D11 Video / LIVE Playback ──────────────────────────

    private async Task<bool> StartVideoStageAsync(string videoPath, bool loop, CancellationToken token, bool keepPhotoUnderneathUntilFirstFrame = false)
    {
        int spinGen = ++_spinnerGeneration;
        StageSpinnerText.Text = ResourceService.GetString("Lightbox_LoadingVideo");
        StageSpinner.IsVisible = true;
        StageSpinnerRing.IsActive = true;

        try
        {
            NativeD3D11VideoPlayer player = await EnsureVideoPlayerAsync(token);
            if (token.IsCancellationRequested || !IsOpen)
                return false;

            _isLooping = loop;
            player.IsLooping = loop;
            player.IsMuted = _isMuted;
            player.Volume = 1.0;

            // Hide stale previous video frame until new video presents its first frame.
            VideoStageHost.Opacity = 0;
            VideoStageHost.IsVisible = true;

            var control = _videoControl;
            control?.ResetPresentationState();
            bool firstFrameSeen = false;
            void OnFirstFrame(object? s, EventArgs _)
            {
                if (control != null)
                    control.FirstFramePresented -= OnFirstFrame;
                firstFrameSeen = true;
                if (token.IsCancellationRequested || !IsOpen)
                    return;
                VideoStageHost.Opacity = 1;
                if (keepPhotoUnderneathUntilFirstFrame && _isPlayingLiveOverlay)
                {
                    StagePhotoViewer.IsVisible = false;
                    ZoomToolbar.IsVisible = false;
                }
            }
            if (control != null)
                control.FirstFramePresented += OnFirstFrame;

            bool opened;
            try
            {
                opened = await player.OpenAsync(videoPath, token);
            }
            catch
            {
                if (control != null) control.FirstFramePresented -= OnFirstFrame;
                throw;
            }
            if (token.IsCancellationRequested || !IsOpen)
            {
                if (control != null) control.FirstFramePresented -= OnFirstFrame;
                return false;
            }

            if (!opened)
            {
                if (control != null) control.FirstFramePresented -= OnFirstFrame;
                HideVideoStage(disposePlayer: false);
                if (keepPhotoUnderneathUntilFirstFrame)
                {
                    StagePhotoViewer.IsVisible = true;
                    ZoomToolbar.IsVisible = true;
                }
                MetaInfoText.Text = ResourceService.GetString("Lightbox_VideoOpenFailed");
                MetaInfoPill.IsVisible = true;
                return false;
            }

            if (firstFrameSeen || control == null)
            {
                VideoStageHost.Opacity = 1;
                if (keepPhotoUnderneathUntilFirstFrame && _isPlayingLiveOverlay)
                {
                    StagePhotoViewer.IsVisible = false;
                    ZoomToolbar.IsVisible = false;
                }
            }
            else
            {
                // Safety fallback if GPU compositor is headless or slow to present first frame.
                DispatcherTimer.RunOnce(() =>
                {
                    if (!firstFrameSeen && !token.IsCancellationRequested && IsOpen && _isPlayingVideoMode)
                    {
                        control.FirstFramePresented -= OnFirstFrame;
                        VideoStageHost.Opacity = 1;
                        if (keepPhotoUnderneathUntilFirstFrame && _isPlayingLiveOverlay)
                        {
                            StagePhotoViewer.IsVisible = false;
                            ZoomToolbar.IsVisible = false;
                        }
                    }
                }, TimeSpan.FromMilliseconds(350));
            }
            _isPlayingVideoMode = true;
            VideoTransportBar.IsVisible = true;
            UpdateTransportIcons();

            string hdrTag = player.IsHdr ? " · HDR" : string.Empty;
            string hwTag = player.UsedHardwareDecode ? "D3D11VA" : "CPU";
            MetaInfoText.Text = $"{player.VideoWidth}×{player.VideoHeight} · {player.VideoCodec}{hdrTag} · {hwTag}";
            MetaInfoPill.IsVisible = true;
            TransportDurationText.Text = FormatTime(player.Duration);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (_spinnerGeneration == spinGen)
            {
                StageSpinner.IsVisible = false;
                StageSpinnerRing.IsActive = false;
            }
        }
    }

    private async Task<NativeD3D11VideoPlayer> EnsureVideoPlayerAsync(CancellationToken token)
    {
        if (_videoPlayer != null && _videoControl != null)
            return _videoPlayer;

        TeardownVideoPlayer();

        var control = new D3D11VideoControl
        {
            ConsumeWheelAtFit = false
        };
        VideoStageHost.Child = control;
        VideoStageHost.IsVisible = true;
        _videoControl = control;

        D3D11SurfaceCapabilities caps = await control.SurfaceReadyTask.WaitAsync(token);
        var player = new NativeD3D11VideoPlayer(
            adapterLuid: caps.IsSupported ? caps.AdapterLuid : 0,
            headless: !caps.IsSupported,
            preferNtHandle: caps.PreferNtHandle,
            preferKeyedMutex: caps.PreferKeyedMutex)
        {
            IsLooping = _isLooping,
            IsMuted = _isMuted,
            Volume = 1.0
        };

        player.PositionChanged += OnVideoPositionChanged;
        player.StateChanged += OnVideoStateChanged;
        player.PlaybackError += OnVideoPlaybackError;
        control.Player = player;
        _videoPlayer = player;
        return player;
    }

    private void HideVideoStage(bool disposePlayer)
    {
        _isPlayingVideoMode = false;
        _isPlayingLiveOverlay = false;
        VideoTransportBar.IsVisible = false;
        VideoStageHost.IsVisible = false;

        if (disposePlayer)
        {
            TeardownVideoPlayer();
        }
        else if (_videoPlayer != null)
        {
            try { _videoPlayer.Stop(); } catch { }
        }
    }

    private void TeardownVideoPlayer()
    {
        if (_videoControl != null)
        {
            _videoControl.Player = null;
            _videoControl = null;
        }

        VideoStageHost.Child = null;
        VideoStageHost.IsVisible = false;

        if (_videoPlayer != null)
        {
            _videoPlayer.PositionChanged -= OnVideoPositionChanged;
            _videoPlayer.StateChanged -= OnVideoStateChanged;
            _videoPlayer.PlaybackError -= OnVideoPlaybackError;
            try
            {
                _videoPlayer.Stop();
                _videoPlayer.Dispose();
            }
            catch { }
            _videoPlayer = null;
        }
    }

    private async Task ToggleLivePlaybackAsync()
    {
        LightboxItem? item = CurrentItem;
        if (item == null || item.IsPureVideo || !item.IsLivePhoto)
            return;

        if (_isPlayingLiveOverlay)
        {
            RestorePhotoFromLiveOverlay();
            return;
        }

        if (_isStartingLiveOverlay)
            return;

        _isStartingLiveOverlay = true;
        CancellationToken token = _itemLoadCts?.Token ?? CancellationToken.None;
        int spinGen = ++_spinnerGeneration;
        StageSpinnerText.Text = ResourceService.GetString("Lightbox_LoadingLive");
        StageSpinner.IsVisible = true;
        StageSpinnerRing.IsActive = true;
        try
        {
            string? playable = await LiveMediaSourceResolver
                .ResolvePlayableVideoPathAsync(item, token)
                .ConfigureAwait(true);

            if (string.IsNullOrEmpty(playable) || token.IsCancellationRequested || !ReferenceEquals(CurrentItem, item))
                return;

            _isPlayingLiveOverlay = true;
            UpdateLiveToggleUi(item, playing: true);

            bool started = await StartVideoStageAsync(playable, loop: false, token, keepPhotoUnderneathUntilFirstFrame: true);
            if (!started && ReferenceEquals(CurrentItem, item))
            {
                RestorePhotoFromLiveOverlay();
            }
        }
        finally
        {
            _isStartingLiveOverlay = false;
            if (_spinnerGeneration == spinGen)
            {
                StageSpinner.IsVisible = false;
                StageSpinnerRing.IsActive = false;
            }
        }
    }

    private void RestorePhotoFromLiveOverlay()
    {
        LightboxItem? item = CurrentItem;
        HideVideoStage(disposePlayer: false);
        StagePhotoViewer.IsVisible = true;
        ZoomToolbar.IsVisible = true;
        if (item != null)
            UpdateLiveToggleUi(item, playing: false);
    }

    private void OnVideoPositionChanged(object? sender, TimeSpan pos)
    {
        Interlocked.Exchange(ref _latestPendingPositionTicks, pos.Ticks);
        if (Interlocked.Exchange(ref _positionUiPending, 1) != 0)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _positionUiPending, 0);
            if (!_isPlayingVideoMode || _videoPlayer == null || !ReferenceEquals(sender, _videoPlayer)) return;
            TimeSpan latest = TimeSpan.FromTicks(Interlocked.Read(ref _latestPendingPositionTicks));
            if (!_isSeekingSlider)
            {
                string formatted = FormatTime(latest);
                if (!string.Equals(TransportCurrentText.Text, formatted, StringComparison.Ordinal))
                    TransportCurrentText.Text = formatted;

                if (_videoPlayer.Duration.TotalMilliseconds > 1)
                {
                    _updatingSliderFromPlayer = true;
                    try
                    {
                        double ratio = Math.Clamp(latest.TotalMilliseconds / _videoPlayer.Duration.TotalMilliseconds, 0.0, 1.0);
                        TransportSlider.Value = ratio * TransportSlider.Maximum;
                    }
                    finally
                    {
                        _updatingSliderFromPlayer = false;
                    }
                }
            }
        }, DispatcherPriority.Background);
    }

    private void OnVideoPlaybackError(object? sender, string message)
    {
        if (sender is NativeD3D11VideoPlayer player) OnVideoPositionChanged(player, player.Position);
        Debug.WriteLine(message);
    }

    private void OnVideoStateChanged(object? sender, VideoPlaybackState state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsOpen || _videoPlayer == null || !ReferenceEquals(sender, _videoPlayer))
                return;
            UpdateTransportIcons();
            if (state == VideoPlaybackState.Ended && _isPlayingLiveOverlay && !_isLooping)
            {
                RestorePhotoFromLiveOverlay();
            }
        });
    }

    private void UpdateLiveToggleUi(LightboxItem item, bool playing)
    {
        bool show = item.IsLivePhoto && !item.IsPureVideo;
        LiveToggleButton.IsVisible = show;
        if (!show) return;

        LiveToggleText.Text = playing
            ? (LocalizationService.Instance.IsChineseUi ? "返回静图" : "Photo")
            : "LIVE";
        LiveToggleIcon.Symbol = playing ? Symbol.Image : Symbol.Live;
        LiveToggleButton.Background = playing
            ? LpbSystemAccent.ResolveAccentBrush(this)
            : LiveToggleIdleBg;
    }

    private void UpdateTransportIcons()
    {
        bool isPlaying = _videoPlayer?.State == VideoPlaybackState.Playing;
        TransportPlayIcon.Symbol = isPlaying ? Symbol.Pause : Symbol.Play;
        TransportMuteIcon.Symbol = _isMuted ? Symbol.SpeakerMute : Symbol.Speaker2;
        TransportLoopIcon.Foreground = _isLooping
            ? LpbSystemAccent.ResolveAccentBrush(this, isDarkOverride: true)
            : TransportLoopInactiveBrush;
    }

    // ── Event Handlers ────────────────────────────────────────────

    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            DismissAnimated();
            e.Handled = true;
        }
    }

    private void OnStageHostPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsOpen || e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (TryDismissAtStagePoint(e.GetPosition(this)))
            e.Handled = true;
    }

    internal bool TryDismissAtStagePoint(Point pointInLightbox)
    {
        if (!IsOpen) return false;

        if (_isPlayingVideoMode && VideoStageHost.IsVisible)
        {
            if (_videoControl != null && this.TranslatePoint(pointInLightbox, _videoControl) is { } vPt &&
                _videoControl.IsPointOverVideo(vPt))
            {
                return false;
            }
            DismissAnimated();
            return true;
        }

        if (StagePhotoViewer.IsVisible && StagePhotoViewer.IsPointOverImage(this, pointInLightbox))
            return false;

        DismissAnimated();
        return true;
    }

    private void OnOverlayPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!IsOpen || _items.Count <= 1) return;

        if (e.Handled || e.KeyModifiers.HasFlag(KeyModifiers.Control))
            return;

        if (!_isPlayingVideoMode && StagePhotoViewer.CurrentScale > 1.01)
            return;
        if (_isPlayingVideoMode && (_videoControl?.CurrentScale ?? 1.0) > 1.01)
            return;

        long now = Environment.TickCount64;
        if (now - _lastWheelNavigateTickMs > 400)
            _wheelDeltaAccumulator = 0;

        _wheelDeltaAccumulator += e.Delta.Y;
        if (Math.Abs(_wheelDeltaAccumulator) >= 0.8 && (now - _lastWheelNavigateTickMs) >= 110)
        {
            double dir = _wheelDeltaAccumulator;
            _wheelDeltaAccumulator = 0;
            _lastWheelNavigateTickMs = now;
            if (dir > 0)
                _ = NavigatePreviousAsync();
            else
                _ = NavigateNextAsync();
        }

        e.Handled = true;
    }

    private void OnLightboxKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.Handled)
            HandleWindowKeyDown(e);
    }

    internal void HandleWindowKeyDown(KeyEventArgs e)
    {
        if (!IsOpen || e.Handled) return;

        switch (e.Key)
        {
            case Key.Escape:
                DismissAnimated();
                e.Handled = true;
                break;
            case Key.Left:
                _ = NavigatePreviousAsync();
                e.Handled = true;
                break;
            case Key.Right:
                _ = NavigateNextAsync();
                e.Handled = true;
                break;
            case Key.Space:
            case Key.Enter:
                if (e.Source is Button)
                    return;
                if (_isPlayingVideoMode && _videoPlayer != null)
                {
                    if (_videoPlayer.State == VideoPlaybackState.Playing) _videoPlayer.Pause();
                    else _videoPlayer.Play();
                    UpdateTransportIcons();
                }
                else if (CurrentItem is { IsLivePhoto: true })
                {
                    _ = ToggleLivePlaybackAsync();
                }
                e.Handled = true;
                break;
            case Key.M:
                if (_isPlayingVideoMode || CurrentItem is { IsLivePhoto: true } or { IsPureVideo: true })
                {
                    OnTransportMuteClicked(this, e);
                    e.Handled = true;
                }
                break;
            case Key.L:
                if (_isPlayingVideoMode)
                {
                    OnTransportLoopClicked(this, e);
                    e.Handled = true;
                }
                break;
            case Key.OemPlus:
            case Key.Add:
                if (_isPlayingVideoMode)
                    _videoControl?.ZoomIn();
                else
                    StagePhotoViewer.ZoomIn();
                e.Handled = true;
                break;
            case Key.OemMinus:
            case Key.Subtract:
                if (_isPlayingVideoMode)
                    _videoControl?.ZoomOut();
                else
                    StagePhotoViewer.ZoomOut();
                e.Handled = true;
                break;
            case Key.D0:
            case Key.NumPad0:
                if (_isPlayingVideoMode)
                    _videoControl?.ResetToFit();
                else
                    StagePhotoViewer.ResetToFit();
                e.Handled = true;
                break;
        }
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => DismissAnimated();
    private void OnPrevClicked(object? sender, RoutedEventArgs e) => _ = NavigatePreviousAsync();
    private void OnNextClicked(object? sender, RoutedEventArgs e) => _ = NavigateNextAsync();
    private void OnLiveToggleClicked(object? sender, RoutedEventArgs e) => _ = ToggleLivePlaybackAsync();

    private void OnZoomInClicked(object? sender, RoutedEventArgs e) => StagePhotoViewer.ZoomIn();
    private void OnZoomOutClicked(object? sender, RoutedEventArgs e) => StagePhotoViewer.ZoomOut();
    private void OnResetZoomClicked(object? sender, RoutedEventArgs e) => StagePhotoViewer.ResetToFit();
    private void OnToggleFitPixelClicked(object? sender, RoutedEventArgs e) => StagePhotoViewer.ToggleFitVsPixel();

    private void OnPhotoViewerScaleChanged(double scale) => UpdateZoomPercentText(scale);

    private void UpdateZoomPercentText(double scale)
    {
        ZoomPercentButton.Content = $"{Math.Round(scale * 100)}%";
    }

    private void OnThumbnailStripSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingStripSelection || !IsOpen) return;
        int idx = ThumbnailStripList.SelectedIndex;
        if (idx >= 0 && idx < _items.Count && idx != _currentIndex)
        {
            _ = ShowItemAsync(idx, idx > _currentIndex ? 1 : -1, animateSwitch: true);
        }
    }

    private void OnTransportPlayPauseClicked(object? sender, RoutedEventArgs e)
    {
        if (_videoPlayer == null) return;
        if (_videoPlayer.State == VideoPlaybackState.Playing)
            _videoPlayer.Pause();
        else
            _videoPlayer.Play();
        UpdateTransportIcons();
    }

    private void OnTransportMuteClicked(object? sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        if (_videoPlayer != null)
            _videoPlayer.IsMuted = _isMuted;
        UpdateTransportIcons();
    }

    private void OnTransportLoopClicked(object? sender, RoutedEventArgs e)
    {
        _isLooping = !_isLooping;
        if (_videoPlayer != null)
            _videoPlayer.IsLooping = _isLooping;
        UpdateTransportIcons();
    }

    private void OnTransportSliderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _isSeekingSlider = true;
    }

    private void OnTransportSliderPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        FinishSliderSeek();
    }

    private void OnTransportSliderPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        FinishSliderSeek();
    }

    private void FinishSliderSeek()
    {
        if (!_isSeekingSlider) return;
        _isSeekingSlider = false;
        SeekFromSlider(finalExact: true);
    }

    private void OnTransportSliderPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != RangeBase.ValueProperty || _updatingSliderFromPlayer)
            return;

        if (_isSeekingSlider)
            SeekFromSlider(finalExact: false);
    }

    private void SeekFromSlider(bool finalExact)
    {
        if (_videoPlayer == null || _videoPlayer.Duration.TotalMilliseconds <= 1)
            return;

        double ratio = Math.Clamp(TransportSlider.Value / TransportSlider.Maximum, 0.0, 1.0);
        var target = TimeSpan.FromMilliseconds(_videoPlayer.Duration.TotalMilliseconds * ratio);
        TransportCurrentText.Text = FormatTime(target);
        if (finalExact)
            _ = _videoPlayer.SeekAsync(target, exact: true);
        else
            _videoPlayer.ScrubTo(target, preferFastKeyframe: true);
    }

    private void CancelItemLoadAndProbe()
    {
        if (_itemLoadCts != null)
        {
            try { _itemLoadCts.Cancel(); } catch { }
            _itemLoadCts.Dispose();
            _itemLoadCts = null;
        }
        if (_liveProbeCts != null)
        {
            try { _liveProbeCts.Cancel(); } catch { }
            _liveProbeCts.Dispose();
            _liveProbeCts = null;
        }
    }

    private void CancelAllBackgroundWork()
    {
        CancelItemLoadAndProbe();
        if (_prefetchCts != null)
        {
            try { _prefetchCts.Cancel(); } catch { }
            _prefetchCts.Dispose();
            _prefetchCts = null;
        }
    }

    private bool ShouldAnimate(out TopLevel? topLevel)
    {
        topLevel = TopLevel.GetTopLevel(this);
        return !SuppressTransitions && LpbSystemMotion.IsAnimationEnabled && topLevel is { IsVisible: true };
    }

    private void StartOpenTransition(TopLevel topLevel, int gen)
    {
        LightboxOverlay.Opacity = 0.0;
        var scale = new ScaleTransform(0.98, 0.98);
        StageHost.RenderTransform = scale;
        var sw = Stopwatch.StartNew();
        const double durationMs = 140.0;

        void Step(TimeSpan _)
        {
            if (_transitionGeneration != gen || _isClosingAnimated || !IsVisible)
                return;

            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            LightboxOverlay.Opacity = eased;
            double s = 0.98 + 0.02 * eased;
            scale.ScaleX = s;
            scale.ScaleY = s;

            if (t < 1.0)
            {
                topLevel.RequestAnimationFrame(Step);
            }
            else
            {
                LightboxOverlay.Opacity = 1.0;
                StageHost.RenderTransform = null;
            }
        }

        topLevel.RequestAnimationFrame(Step);
    }

    private void StartItemSwitchFade(TopLevel topLevel)
    {
        int gen = ++_switchAnimGeneration;
        StagePhotoViewer.Opacity = 0.88;
        var sw = Stopwatch.StartNew();
        const double durationMs = 70.0;

        void Step(TimeSpan _)
        {
            if (_switchAnimGeneration != gen || !IsOpen)
                return;

            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            double eased = 1.0 - (1.0 - t) * (1.0 - t);
            StagePhotoViewer.Opacity = 0.88 + 0.12 * eased;

            if (t < 1.0)
                topLevel.RequestAnimationFrame(Step);
            else
                StagePhotoViewer.Opacity = 1.0;
        }

        topLevel.RequestAnimationFrame(Step);
    }

    private static string FormatTime(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
    }
}
