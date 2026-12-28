using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using LivePhotoBox.Media;
using LivePhotoBox.Models;

namespace LivePhotoBox.Controls;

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

    private static readonly IBrush BadgeIdleBg = new SolidColorBrush(Color.Parse("#B8161616"));
    private static readonly IBrush BadgeBorderBrush = new SolidColorBrush(Color.Parse("#44FFFFFF"));
    private static readonly IBrush LoadingPillBg = new SolidColorBrush(Color.Parse("#AA000000"));

    private BitmapLease? _lease;
    private CancellationTokenSource? _thumbCts;
    private CancellationTokenSource? _hoverCts;
    private Border? _videoHost;
    private Border? _liveBadge;
    private FluentIcons.Avalonia.Fluent.SymbolIcon? _liveBadgeIcon;
    private TextBlock? _liveBadgeText;
    private Border? _liveLoadingPill;
    private D3D11VideoControl? _videoControl;
    private NativeD3D11VideoPlayer? _videoPlayer;
    private bool _isAttached;

    static LiveMediaPreview()
    {
        MediaPathProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.OnSourceChanged());
        VideoPathProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.UpdateBadge());
        IsLivePhotoProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.UpdateBadge());
        ShowLiveBadgeProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.UpdateBadge());
        IsVisibleProperty.Changed.AddClassHandler<LiveMediaPreview>((c, e) =>
        {
            if (e.GetNewValue<bool>() && c._isAttached && c._lease == null && !string.IsNullOrWhiteSpace(c.MediaPath))
                _ = c.LoadThumbnailAsync(c.MediaPath!, c.BucketPx);
        });
        BucketPxProperty.Changed.AddClassHandler<LiveMediaPreview>((c, _) => c.OnSourceChanged());
        ImageStretchProperty.Changed.AddClassHandler<LiveMediaPreview>((c, e) =>
        {
            Stretch stretch = e.GetNewValue<Stretch>();
            if (c.PreviewImage != null)
                c.PreviewImage.Stretch = stretch;
            if (c._videoControl != null)
                c._videoControl.Stretch = stretch;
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

    private Border EnsureVideoHost()
    {
        if (_videoHost != null) return _videoHost;
        _videoHost = new Border
        {
            ZIndex = 1,
            IsVisible = false,
            Opacity = 0,
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            Transitions = new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(120)
                }
            }
        };
        RootGrid.Children.Add(_videoHost);
        return _videoHost;
    }

    private Border EnsureLiveBadge()
    {
        if (_liveBadge != null) return _liveBadge;
        _liveBadgeIcon = new FluentIcons.Avalonia.Fluent.SymbolIcon
        {
            Symbol = Symbol.Live,
            FontSize = 11,
            Foreground = Brushes.White
        };
        _liveBadgeText = new TextBlock
        {
            Text = "LIVE",
            Foreground = Brushes.White,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Classes = { "lpb-micro" }
        };
        var sp = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children = { _liveBadgeIcon, _liveBadgeText }
        };
        _liveBadge = new Border
        {
            ZIndex = 2,
            IsVisible = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(6),
            Padding = new Thickness(6, 2),
            CornerRadius = new CornerRadius(10),
            Background = BadgeIdleBg,
            BorderBrush = BadgeBorderBrush,
            BorderThickness = new Thickness(1),
            Child = sp
        };
        _liveBadge.PointerPressed += OnLiveBadgePointerPressed;
        RootGrid.Children.Add(_liveBadge);
        return _liveBadge;
    }

    private Border EnsureLiveLoadingPill()
    {
        if (_liveLoadingPill != null) return _liveLoadingPill;
        _liveLoadingPill = new Border
        {
            ZIndex = 3,
            IsVisible = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(6),
            Padding = new Thickness(5, 2),
            CornerRadius = new CornerRadius(8),
            Background = LoadingPillBg,
            IsHitTestVisible = false,
            Child = new ProgressBar { IsIndeterminate = true, Width = 22, Height = 2 }
        };
        RootGrid.Children.Add(_liveLoadingPill);
        return _liveLoadingPill;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        UpdateBadge();
        if (_lease == null && IsVisible && !string.IsNullOrWhiteSpace(MediaPath))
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
        UpdateBadge();

        string? path = MediaPath;
        if (_isAttached && IsVisible && !string.IsNullOrWhiteSpace(path))
        {
            // Check hot cache before clearing PreviewImage to avoid visibility/layout churn during scroll recycling.
            BitmapLease? hot = ThumbnailCacheService.Instance.TryAcquireCached(path, BucketPx);
            if (hot != null)
            {
                CancelThumbLoad();
                ApplyLease(hot);
                return;
            }
            ReleaseThumbnail();
            _ = LoadThumbnailAsync(path, BucketPx);
            return;
        }

        ReleaseThumbnail();
    }

    private void UpdateBadge()
    {
        bool isPureVideo = MediaFileClassifier.IsVideoFile(MediaPath);
        bool show = ShowLiveBadge && (isPureVideo || IsLivePhoto || !string.IsNullOrWhiteSpace(VideoPath));
        if (!show)
        {
            if (_liveBadge != null) _liveBadge.IsVisible = false;
            return;
        }

        Border badge = EnsureLiveBadge();
        badge.IsVisible = true;

        if (isPureVideo)
        {
            _liveBadgeIcon!.Symbol = Symbol.VideoClip;
            _liveBadgeText!.Text = IsLivePlaying ? "PLAY" : "VIDEO";
        }
        else
        {
            _liveBadgeIcon!.Symbol = Symbol.Live;
            _liveBadgeText!.Text = "LIVE";
        }

        badge.Background = IsLivePlaying
            ? LpbSystemAccent.ResolveAccentBrush(this)
            : BadgeIdleBg;
    }

    private async Task LoadThumbnailAsync(string path, int bucketPx)
    {
        CancelThumbLoad();
        var cts = new CancellationTokenSource();
        _thumbCts = cts;
        CancellationToken token = cts.Token;

        try
        {
            // Synchronous hot-cache hit avoids layout churn during rapid virtualized scrolling
            BitmapLease? cached = ThumbnailCacheService.Instance.TryAcquireCached(path, bucketPx);
            if (cached != null)
            {
                ApplyLease(cached);
                return;
            }

            BitmapLease? lease = await ThumbnailCacheService.Instance
                .AcquireAsync(path, bucketPx, token);

            if (token.IsCancellationRequested || !_isAttached ||
                !string.Equals(MediaPath, path, StringComparison.OrdinalIgnoreCase))
            {
                lease?.Dispose();
                return;
            }

            if (lease != null)
                ApplyLease(lease);
        }
        catch (OperationCanceledException)
        {
            // Expected during rapid scroll recycling.
        }
        catch
        {
            // Keep placeholder icon on decode failure.
        }
        finally
        {
            if (ReferenceEquals(_thumbCts, cts))
                _thumbCts = null;
            cts.Dispose();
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

        CancellationTokenSource? oldHover = _hoverCts;
        var localCts = ct == CancellationToken.None
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        _hoverCts = localCts;
        CancellationToken token = localCts.Token;

        Border loadingPill = EnsureLiveLoadingPill();
        loadingPill.IsVisible = true;
        try
        {
            var item = new LightboxItem
            {
                ImagePath = MediaPath!,
                VideoPath = VideoPath,
                IsLivePhoto = IsLivePhoto
            };

            string? playableVideo = await LiveMediaSourceResolver
                .ResolvePlayableVideoPathAsync(item, token);

            if (string.IsNullOrEmpty(playableVideo) || token.IsCancellationRequested || !_isAttached || !ReferenceEquals(_hoverCts, localCts))
                return;

            Border videoHost = EnsureVideoHost();
            var control = new D3D11VideoControl
            {
                ZoomEnabled = false,
                Stretch = ImageStretch
            };
            // Keep PreviewImage visible underneath transparent VideoHost until FirstFramePresented eliminates black flash.
            videoHost.Opacity = 0;
            videoHost.Child = control;
            videoHost.IsVisible = true;
            _videoControl = control;

            control.FirstFramePresented += (_, _) =>
            {
                if (ReferenceEquals(_videoControl, control) && _videoHost != null)
                {
                    _videoHost.Opacity = 1;
                }
            };

            var caps = await control.SurfaceReadyTask.WaitAsync(token);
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
                if (ReferenceEquals(_videoPlayer, player))
                    StopLivePlayback();
                else
                    player.Dispose();
                return;
            }

            IsLivePlaying = true;
            UpdateBadge();
            LivePlaybackChanged?.Invoke(this, true);
        }
        catch (OperationCanceledException)
        {
            // Cancelled on pointer leave or detach.
        }
        catch
        {
            if (ReferenceEquals(_hoverCts, localCts))
                StopLivePlayback();
        }
        finally
        {
            if (ReferenceEquals(_hoverCts, localCts) && _liveLoadingPill != null)
                _liveLoadingPill.IsVisible = false;
            if (oldHover != null && !ReferenceEquals(oldHover, localCts))
            {
                try { oldHover.Dispose(); } catch { }
            }
        }
    }

    public void StopLivePlayback(bool keepHoverCts = false)
    {
        if (!keepHoverCts)
            CancelHoverTimer();

        if (_liveLoadingPill != null)
            _liveLoadingPill.IsVisible = false;

        if (_videoControl != null)
        {
            _videoControl.Player = null;
            _videoControl = null;
        }

        if (_videoHost != null)
        {
            _videoHost.Opacity = 0;
            _videoHost.Child = null;
            _videoHost.IsVisible = false;
        }

        if (_videoPlayer != null)
        {
            var p = _videoPlayer;
            _videoPlayer = null;
            try
            {
                p.Stop();
                p.Dispose();
            }
            catch { }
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
