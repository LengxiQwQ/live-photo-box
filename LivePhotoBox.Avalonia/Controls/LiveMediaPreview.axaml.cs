using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using LivePhotoBox.Avalonia.Media;
using LivePhotoBox.Avalonia.Models;

namespace LivePhotoBox.Avalonia.Controls;

/// <summary>
/// Reusable thumbnail + Live Photo preview tile backed by BitmapLease and Phase 0 D3D11VideoControl.
/// - Safe for virtualized lists: changing MediaPath or detaching immediately cancels in-flight loads,
///   clears Image.Source BEFORE disposing the old BitmapLease, and tears down any hover video player.
/// - Hover (after a 220ms anti-jitter delay) or clicking the LIVE badge smoothly plays the Live Photo
///   video directly via pure D3D11 zero-copy and returns cleanly to the static key photo when done.
/// </summary>
public partial class LiveMediaPreview : UserControl
{
    public static readonly StyledProperty<string?> MediaPathProperty =
        AvaloniaProperty.Register<LiveMediaPreview, string?>(nameof(MediaPath));

    public static readonly StyledProperty<string?> VideoPathProperty =
        AvaloniaProperty.Register<LiveMediaPreview, string?>(nameof(VideoPath));

    public static readonly StyledProperty<bool> IsLivePhotoProperty =
        AvaloniaProperty.Register<LiveMediaPreview, bool>(nameof(IsLivePhoto));

    public static readonly StyledProperty<int> BucketPxProperty =
        AvaloniaProperty.Register<LiveMediaPreview, int>(nameof(BucketPx), ThumbnailBuckets.ListThumb);

    public static readonly StyledProperty<Stretch> ImageStretchProperty =
        AvaloniaProperty.Register<LiveMediaPreview, Stretch>(nameof(ImageStretch), Stretch.UniformToFill);

    public static readonly StyledProperty<bool> PlayOnHoverProperty =
        AvaloniaProperty.Register<LiveMediaPreview, bool>(nameof(PlayOnHover), true);

    public static readonly StyledProperty<bool> ShowLiveBadgeProperty =
        AvaloniaProperty.Register<LiveMediaPreview, bool>(nameof(ShowLiveBadge), true);

    public static readonly StyledProperty<bool> IsMutedProperty =
        AvaloniaProperty.Register<LiveMediaPreview, bool>(nameof(IsMuted), true);

    public string? MediaPath
    {
        get => GetValue(MediaPathProperty);
        set => SetValue(MediaPathProperty, value);
    }

    public string? VideoPath
    {
        get => GetValue(VideoPathProperty);
        set => SetValue(VideoPathProperty, value);
    }

    public bool IsLivePhoto
    {
        get => GetValue(IsLivePhotoProperty);
        set => SetValue(IsLivePhotoProperty, value);
    }

    public int BucketPx
    {
        get => GetValue(BucketPxProperty);
        set => SetValue(BucketPxProperty, value);
    }

    public Stretch ImageStretch
    {
        get => GetValue(ImageStretchProperty);
        set => SetValue(ImageStretchProperty, value);
    }

    public bool PlayOnHover
    {
        get => GetValue(PlayOnHoverProperty);
        set => SetValue(PlayOnHoverProperty, value);
    }

    public bool ShowLiveBadge
    {
        get => GetValue(ShowLiveBadgeProperty);
        set => SetValue(ShowLiveBadgeProperty, value);
    }

    public bool IsMuted
    {
        get => GetValue(IsMutedProperty);
        set => SetValue(IsMutedProperty, value);
    }

    public bool IsLivePlaying { get; private set; }
    public event EventHandler<bool>? LivePlaybackChanged;

    private BitmapLease? _lease;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _hoverCts;
    private D3D11VideoControl? _videoControl;
    private NativeD3D11VideoPlayer? _videoPlayer;
    private bool _isAttached;

    static LiveMediaPreview()
    {
        MediaPathProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.OnSourceChanged());
        VideoPathProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.UpdateBadge());
        IsLivePhotoProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.UpdateBadge());
        ShowLiveBadgeProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.UpdateBadge());
        BucketPxProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.OnSourceChanged());
        ImageStretchProperty.Changed.AddClassHandler<LiveMediaPreview>((c, e) =>
        {
            if (c.PreviewImage != null)
                c.PreviewImage.Stretch = e.GetNewValue<Stretch>();
        });
        IsMutedProperty.Changed.AddClassHandler<LiveMediaPreview>((c, e) =>
        {
            if (c._videoPlayer != null)
                c._videoPlayer.IsMuted = e.GetNewValue<bool>();
        });
    }

    public LiveMediaPreview()
    {
        InitializeComponent();
        PreviewImage.Stretch = ImageStretch;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        UpdateBadge();
        if (_lease == null && !string.IsNullOrWhiteSpace(MediaPath))
        {
            _ = LoadThumbnailAsync(MediaPath!, BucketPx);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        StopLivePlayback();
        ReleaseThumbnail();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSourceChanged()
    {
        StopLivePlayback();
        ReleaseThumbnail();
        UpdateBadge();

        if (_isAttached && !string.IsNullOrWhiteSpace(MediaPath))
        {
            _ = LoadThumbnailAsync(MediaPath!, BucketPx);
        }
    }

    private void UpdateBadge()
    {
        if (LiveBadge == null) return;

        bool isPureVideo = MediaFileClassifier.IsVideoFile(MediaPath);
        bool show = ShowLiveBadge && (isPureVideo || IsLivePhoto || !string.IsNullOrWhiteSpace(VideoPath));
        LiveBadge.IsVisible = show;

        if (!show) return;

        if (isPureVideo)
        {
            LiveBadgeIcon.Symbol = Symbol.VideoClip;
            LiveBadgeText.Text = IsLivePlaying ? "PLAY" : "VIDEO";
        }
        else
        {
            LiveBadgeIcon.Symbol = Symbol.Live;
            LiveBadgeText.Text = "LIVE";
        }

        LiveBadge.Background = IsLivePlaying
            ? new SolidColorBrush(Color.Parse("#CC005FB8"))
            : new SolidColorBrush(Color.Parse("#B8161616"));
    }

    private async Task LoadThumbnailAsync(string path, int bucketPx)
    {
        CancelThumbLoad();
        var cts = new CancellationTokenSource();
        _thumbCts = cts;
        CancellationToken token = cts.Token;

        // Synchronous hot-cache hit avoids layout churn during rapid virtualized scrolling
        BitmapLease? cached = ThumbnailCacheService.Instance.TryAcquireCached(path, bucketPx);
        if (cached != null)
        {
            ApplyLease(cached);
            return;
        }

        try
        {
            BitmapLease? lease = await ThumbnailCacheService.Instance
                .AcquireAsync(path, bucketPx, token)
                .ConfigureAwait(false);

            if (token.IsCancellationRequested || !_isAttached)
            {
                lease?.Dispose();
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || !_isAttached ||
                    !string.Equals(MediaPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    lease?.Dispose();
                    return;
                }

                if (lease != null)
                    ApplyLease(lease);
            });
        }
        catch (OperationCanceledException)
        {
            // Expected during rapid scroll recycling.
        }
    }

    private void ApplyLease(BitmapLease lease)
    {
        BitmapLease? old = _lease;
        PreviewImage.Source = lease.Bitmap;
        PreviewImage.IsVisible = true;
        PlaceholderIcon.IsVisible = false;
        _lease = lease;
        old?.Dispose();
    }

    private void ReleaseThumbnail()
    {
        CancelThumbLoad();
        if (PreviewImage != null)
        {
            PreviewImage.Source = null;
            PreviewImage.IsVisible = false;
        }
        if (PlaceholderIcon != null)
        {
            PlaceholderIcon.IsVisible = true;
            PlaceholderIcon.Symbol = MediaFileClassifier.IsVideoFile(MediaPath) ? Symbol.VideoClip : Symbol.Image;
        }

        _lease?.Dispose();
        _lease = null;
    }

    private void CancelThumbLoad()
    {
        CancellationTokenSource? old = _thumbCts;
        _thumbCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    // ── Hover / Click Live Video Playback (Phase 0 D3D11 Backend) ──

    private void OnRootPointerEntered(object? sender, PointerEventArgs e)
    {
        if (!PlayOnHover || !_isAttached || string.IsNullOrWhiteSpace(MediaPath))
            return;

        bool canPlay = MediaFileClassifier.IsVideoFile(MediaPath) ||
                       IsLivePhoto ||
                       !string.IsNullOrWhiteSpace(VideoPath);
        if (!canPlay) return;

        CancelHoverTimer();
        var cts = new CancellationTokenSource();
        _hoverCts = cts;
        _ = StartLiveAfterDelayAsync(cts.Token);
    }

    private void OnRootPointerExited(object? sender, PointerEventArgs e)
    {
        StopLivePlayback();
    }

    private void OnLiveBadgePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        if (IsLivePlaying)
            StopLivePlayback();
        else
            _ = StartLivePlaybackAsync(CancellationToken.None);
    }

    private async Task StartLiveAfterDelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(220, ct);
            if (!ct.IsCancellationRequested && _isAttached)
                await StartLivePlaybackAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Pointer left before delay elapsed.
        }
    }

    public async Task StartLivePlaybackAsync(CancellationToken ct = default)
    {
        if (!_isAttached || string.IsNullOrWhiteSpace(MediaPath))
            return;

        StopLivePlayback(keepHoverCts: ct != CancellationToken.None);

        var localCts = ct == CancellationToken.None
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        _hoverCts = localCts;
        CancellationToken token = localCts.Token;

        LiveLoadingPill.IsVisible = true;
        try
        {
            var item = new LightboxItem
            {
                ImagePath = MediaPath!,
                VideoPath = VideoPath,
                IsLivePhoto = IsLivePhoto
            };

            string? playableVideo = await LiveMediaSourceResolver
                .ResolvePlayableVideoPathAsync(item, token)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(playableVideo) || token.IsCancellationRequested || !_isAttached)
                return;

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (token.IsCancellationRequested || !_isAttached) return;

                var control = new D3D11VideoControl();
                VideoHost.Child = control;
                VideoHost.IsVisible = true;
                _videoControl = control;

                var caps = await control.SurfaceReadyTask;
                if (token.IsCancellationRequested || !_isAttached || !ReferenceEquals(_videoControl, control))
                    return;

                var player = new NativeD3D11VideoPlayer(
                    adapterLuid: caps.IsSupported ? caps.AdapterLuid : 0,
                    headless: !caps.IsSupported,
                    preferNtHandle: caps.PreferNtHandle,
                    preferKeyedMutex: caps.PreferKeyedMutex)
                {
                    IsLooping = true,
                    IsMuted = IsMuted,
                    Volume = 1.0
                };

                _videoPlayer = player;
                control.Player = player;

                bool opened = await player.OpenAsync(playableVideo, token);
                if (!opened || token.IsCancellationRequested || !_isAttached || !ReferenceEquals(_videoPlayer, player))
                {
                    StopLivePlayback();
                    return;
                }

                IsLivePlaying = true;
                UpdateBadge();
                LivePlaybackChanged?.Invoke(this, true);
            });
        }
        catch (OperationCanceledException)
        {
            // Cancelled on pointer leave or detach.
        }
        catch
        {
            StopLivePlayback();
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (LiveLoadingPill != null)
                    LiveLoadingPill.IsVisible = false;
            });
        }
    }

    public void StopLivePlayback(bool keepHoverCts = false)
    {
        if (!keepHoverCts)
            CancelHoverTimer();

        if (LiveLoadingPill != null)
            LiveLoadingPill.IsVisible = false;

        if (_videoControl != null)
        {
            _videoControl.Player = null;
            _videoControl = null;
        }

        if (VideoHost != null)
        {
            VideoHost.Child = null;
            VideoHost.IsVisible = false;
        }

        if (_videoPlayer != null)
        {
            try
            {
                _videoPlayer.Stop();
                _videoPlayer.Dispose();
            }
            catch { }
            _videoPlayer = null;
        }

        if (IsLivePlaying)
        {
            IsLivePlaying = false;
            UpdateBadge();
            LivePlaybackChanged?.Invoke(this, false);
        }
    }

    private void CancelHoverTimer()
    {
        CancellationTokenSource? old = _hoverCts;
        _hoverCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }
}
