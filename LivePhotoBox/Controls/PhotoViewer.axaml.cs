using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LivePhotoBox.Media;

namespace LivePhotoBox.Controls;

/// <summary>
/// High-performance image viewer with BitmapLease ownership, double-buffered flicker-free swapping,
/// cursor-anchored wheel zoom, clamped panning, and Fit <-> 100% double-tap toggle.
/// EXIF orientation and sRGB tone mapping are normalized upstream by MediaImageDecoder.
/// </summary>
public partial class PhotoViewer : UserControl
{
    public static readonly StyledProperty<bool> IsLoadingProperty =
        AvaloniaProperty.Register<PhotoViewer, bool>(nameof(IsLoading));

    public static readonly StyledProperty<double> MaxZoomProperty =
        AvaloniaProperty.Register<PhotoViewer, double>(nameof(MaxZoom), 10.0);

    public static readonly StyledProperty<bool> ZoomEnabledProperty =
        AvaloniaProperty.Register<PhotoViewer, bool>(nameof(ZoomEnabled), true);

    public static readonly StyledProperty<bool> ConsumeWheelAtFitProperty =
        AvaloniaProperty.Register<PhotoViewer, bool>(nameof(ConsumeWheelAtFit), true);

    public static readonly StyledProperty<bool> ShowInternalLoadingOverlayProperty =
        AvaloniaProperty.Register<PhotoViewer, bool>(nameof(ShowInternalLoadingOverlay), true);

    public bool IsLoading
    {
        get => GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public double MaxZoom
    {
        get => GetValue(MaxZoomProperty);
        set => SetValue(MaxZoomProperty, value);
    }

    public bool ZoomEnabled
    {
        get => GetValue(ZoomEnabledProperty);
        set => SetValue(ZoomEnabledProperty, value);
    }

    /// <summary>
    /// When false and CurrentScale == 1.0, downward/upward wheel scrolls without Ctrl can bubble
    /// to an outer container (e.g. LightboxPreview wheel navigation).
    /// </summary>
    public bool ConsumeWheelAtFit
    {
        get => GetValue(ConsumeWheelAtFitProperty);
        set => SetValue(ConsumeWheelAtFitProperty, value);
    }

    /// <summary>
    /// Controls whether the built-in loading spinner overlay inside PhotoViewer is shown when <see cref="IsLoading"/> is true.
    /// Set to false when hosted inside a rotated transform container that renders its own upright loading overlay.
    /// </summary>
    public bool ShowInternalLoadingOverlay
    {
        get => GetValue(ShowInternalLoadingOverlayProperty);
        set => SetValue(ShowInternalLoadingOverlayProperty, value);
    }

    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor SizeAllCursor = new(StandardCursorType.SizeAll);

    private enum ActiveLayer { A, B }

    private ActiveLayer _activeLayer = ActiveLayer.A;
    private BitmapLease? _leaseA;
    private BitmapLease? _leaseB;
    private CancellationTokenSource? _loadCts;
    private DispatcherTimer? _loadingSpinnerTimer;
    private int _loadingSpinnerGen;

    private double _currentScale = 1.0;
    private double _pixelScale = 1.0;
    private double _naturalWidth;
    private double _naturalHeight;
    private (double Scale, double PanX, double PanY)? _pendingZoomPan;

    private bool _isDragging;
    private Point _dragStartPoint;
    private double _dragStartTx;
    private double _dragStartTy;
    private IPointer? _capturedPointer;

    private readonly ScaleTransform _scaleA = new(1, 1);
    private readonly TranslateTransform _translateA = new(0, 0);
    private readonly ScaleTransform _scaleB = new(1, 1);
    private readonly TranslateTransform _translateB = new(0, 0);

    private Grid ActiveHost => _activeLayer == ActiveLayer.A ? LayerHostA : LayerHostB;
    private Grid InactiveHost => _activeLayer == ActiveLayer.A ? LayerHostB : LayerHostA;
    private Image ActiveImage => _activeLayer == ActiveLayer.A ? ImageLayerA : ImageLayerB;
    private Image InactiveImage => _activeLayer == ActiveLayer.A ? ImageLayerB : ImageLayerA;
    private ScaleTransform ActiveScale => _activeLayer == ActiveLayer.A ? _scaleA : _scaleB;
    private TranslateTransform ActiveTranslate => _activeLayer == ActiveLayer.A ? _translateA : _translateB;
    private ScaleTransform InactiveScale => _activeLayer == ActiveLayer.A ? _scaleB : _scaleA;
    private TranslateTransform InactiveTranslate => _activeLayer == ActiveLayer.A ? _translateB : _translateA;

    public double CurrentScale => _currentScale;
    public int NaturalPixelWidth => (int)_naturalWidth;
    public int NaturalPixelHeight => (int)_naturalHeight;
    public bool HasImage => _activeLayer == ActiveLayer.A ? ImageLayerA.Source != null : ImageLayerB.Source != null;
    public string? ActiveDecodeBackend => (_activeLayer == ActiveLayer.A ? _leaseA : _leaseB)?.DecodeBackend;

    public event Action<double>? ScaleChanged;
    public event EventHandler? ImageCleared;

    static PhotoViewer()
    {
        IsLoadingProperty.Changed.AddClassHandler<PhotoViewer>((viewer, _) =>
            viewer.UpdateLoadingOverlayVisual());
        ShowInternalLoadingOverlayProperty.Changed.AddClassHandler<PhotoViewer>((viewer, _) =>
            viewer.UpdateLoadingOverlayVisual());
    }

    public PhotoViewer()
    {
        InitializeComponent();
        LayerHostA.RenderTransform = new TransformGroup { Children = { _scaleA, _translateA } };
        LayerHostB.RenderTransform = new TransformGroup { Children = { _scaleB, _translateB } };
        LayerHostA.IsVisible = true;
        LayerHostA.Opacity = 1;
        LayerHostB.IsVisible = false;
        LayerHostB.Opacity = 0;
        LayoutUpdated += OnLayoutUpdated;
        UpdateLoadingOverlayVisual();
    }

    private void UpdateLoadingOverlayVisual()
    {
        bool visible = IsLoading && ShowInternalLoadingOverlay;
        if (LoadingOverlay != null)
            LoadingOverlay.IsVisible = visible;
        if (LoadingRing != null)
            LoadingRing.IsActive = visible;
    }

    private void ScheduleLoadingSpinner()
    {
        int gen = ++_loadingSpinnerGen;
        _loadingSpinnerTimer?.Stop();
        _loadingSpinnerTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _loadingSpinnerTimer.Tick -= OnLoadingSpinnerTimerTick;
        _loadingSpinnerTimer.Tick += OnLoadingSpinnerTimerTick;
        _loadingSpinnerTimer.Tag = gen;
        _loadingSpinnerTimer.Start();
    }

    private void OnLoadingSpinnerTimerTick(object? sender, EventArgs e)
    {
        _loadingSpinnerTimer?.Stop();
        if (_loadingSpinnerTimer?.Tag is int gen && gen == _loadingSpinnerGen && _loadCts != null)
            IsLoading = true;
    }

    private void CancelLoadingSpinner()
    {
        _loadingSpinnerGen++;
        _loadingSpinnerTimer?.Stop();
        IsLoading = false;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _pendingZoomPan = null;
        CancelPendingLoad();
        CancelLoadingSpinner();
        EndDrag();
        ClearImage();
        if (LoadingOverlay != null)
            LoadingOverlay.IsVisible = false;
        if (LoadingRing != null)
            LoadingRing.IsActive = false;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Asynchronously loads an image via ThumbnailCacheService and takes ownership of the resulting BitmapLease.
    /// </summary>
    public async Task<bool> LoadImageAsync(
        string filePath,
        int bucketPx = ThumbnailBuckets.PreviewLarge,
        bool resetTransform = true,
        CancellationToken externalCt = default)
    {
        CancelPendingLoad();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        _loadCts = cts;
        CancellationToken token = cts.Token;

        // Instant synchronous hit avoids flicker and spinner entirely
        BitmapLease? cached = ThumbnailCacheService.Instance.TryAcquireCached(filePath, bucketPx);
        if (cached != null)
        {
            _loadCts = null;
            cts.Dispose();
            CancelLoadingSpinner();
            SetBitmapLease(cached, resetTransform);
            return true;
        }

        ScheduleLoadingSpinner();
        try
        {
            BitmapLease? lease = await ThumbnailCacheService.Instance
                .AcquireAsync(filePath, bucketPx, token);

            if (token.IsCancellationRequested)
            {
                lease?.Dispose();
                return false;
            }

            CancelLoadingSpinner();
            if (lease != null)
                SetBitmapLease(lease, resetTransform);
            else
                ClearImage();

            return lease != null;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                CancelLoadingSpinner();
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Displays a BitmapLease with double-buffered swap. PhotoViewer takes ownership of the lease
    /// and disposes the replaced lease only after detaching it from the Image control.
    /// </summary>
    public void SetBitmapLease(BitmapLease? lease, bool resetTransform = true)
    {
        if (lease == null || lease.IsDisposed)
        {
            ClearImage();
            return;
        }

        Bitmap bitmap = lease.Bitmap;
        Image nextImage = InactiveImage;
        Image prevImage = ActiveImage;
        Grid nextHost = InactiveHost;
        Grid prevHost = ActiveHost;

        // Assign bitmap to inactive buffer first
        nextImage.Source = bitmap;
        InactiveScale.ScaleX = ActiveScale.ScaleX;
        InactiveScale.ScaleY = ActiveScale.ScaleY;
        InactiveTranslate.X = ActiveTranslate.X;
        InactiveTranslate.Y = ActiveTranslate.Y;

        // Swap visibility atomically on UI thread
        nextHost.IsVisible = true;
        nextHost.Opacity = 1;
        prevHost.Opacity = 0;
        prevHost.IsVisible = false;

        // Detach previous image source BEFORE disposing previous lease (strict use-after-free barrier)
        prevImage.Source = null;

        if (_activeLayer == ActiveLayer.A)
        {
            _leaseB?.Dispose();
            _leaseB = lease;
            _leaseA?.Dispose();
            _leaseA = null;
            _activeLayer = ActiveLayer.B;
        }
        else
        {
            _leaseA?.Dispose();
            _leaseA = lease;
            _leaseB?.Dispose();
            _leaseB = null;
            _activeLayer = ActiveLayer.A;
        }

        _naturalWidth = lease.PixelWidth;
        _naturalHeight = lease.PixelHeight;

        if (resetTransform)
        {
            ResetToFit();
        }
        else if (!TryFlushPendingZoomPan())
        {
            UpdatePixelScale();
            var (tx, ty) = ClampTranslation(_currentScale, ActiveTranslate.X, ActiveTranslate.Y);
            ApplyTransform(_currentScale, tx, ty);
        }
    }

    /// <summary>
    /// Displays an externally-managed Bitmap (e.g. a pinned frame from TimelineFrameCacheService)
    /// with double-buffered swap. PhotoViewer does NOT dispose the external bitmap, while still
    /// deterministically releasing any previously held BitmapLease.
    /// </summary>
    public void SetExternalBitmap(Bitmap? bitmap, bool resetTransform = false)
    {
        CancelPendingLoad();
        if (bitmap == null)
        {
            ClearImage();
            return;
        }

        Image nextImage = InactiveImage;
        Image prevImage = ActiveImage;
        Grid nextHost = InactiveHost;
        Grid prevHost = ActiveHost;

        nextImage.Source = bitmap;
        InactiveScale.ScaleX = ActiveScale.ScaleX;
        InactiveScale.ScaleY = ActiveScale.ScaleY;
        InactiveTranslate.X = ActiveTranslate.X;
        InactiveTranslate.Y = ActiveTranslate.Y;

        nextHost.IsVisible = true;
        nextHost.Opacity = 1;
        prevHost.Opacity = 0;
        prevHost.IsVisible = false;
        prevImage.Source = null;

        if (_activeLayer == ActiveLayer.A)
        {
            _leaseB?.Dispose();
            _leaseB = null;
            _leaseA?.Dispose();
            _leaseA = null;
            _activeLayer = ActiveLayer.B;
        }
        else
        {
            _leaseA?.Dispose();
            _leaseA = null;
            _leaseB?.Dispose();
            _leaseB = null;
            _activeLayer = ActiveLayer.A;
        }

        _naturalWidth = bitmap.PixelSize.Width;
        _naturalHeight = bitmap.PixelSize.Height;

        if (resetTransform)
        {
            ResetToFit();
        }
        else if (!TryFlushPendingZoomPan())
        {
            UpdatePixelScale();
            var (tx, ty) = ClampTranslation(_currentScale, ActiveTranslate.X, ActiveTranslate.Y);
            ApplyTransform(_currentScale, tx, ty);
        }
    }

    public void ClearImage()
    {
        CancelPendingLoad();
        ImageLayerA.Source = null;
        ImageLayerB.Source = null;
        LayerHostA.IsVisible = true;
        LayerHostA.Opacity = 1;
        LayerHostB.Opacity = 0;
        LayerHostB.IsVisible = false;
        _activeLayer = ActiveLayer.A;

        _leaseA?.Dispose();
        _leaseA = null;
        _leaseB?.Dispose();
        _leaseB = null;

        _naturalWidth = 0;
        _naturalHeight = 0;
        ResetToFit();
        ImageCleared?.Invoke(this, EventArgs.Empty);
    }

    public void ResetToFit()
    {
        _pendingZoomPan = null;
        UpdatePixelScale();
        ApplyTransform(1.0, 0, 0);
    }

    public void ZoomIn() => PerformZoom(_currentScale * 1.5, GetViewportCenter());

    public void ZoomOut() => PerformZoom(_currentScale / 1.5, GetViewportCenter());

    public void ToggleFitVsPixel()
    {
        if (_naturalWidth <= 0 || _naturalHeight <= 0) return;
        UpdatePixelScale();
        bool isAtFit = Math.Abs(_currentScale - 1.0) < 0.01;
        double target = isAtFit ? Math.Clamp(_pixelScale, 1.8, Math.Min(MaxZoom, 5.0)) : 1.0;
        PerformZoom(target, GetViewportCenter());
    }

    public void SetScale(double scale) => PerformZoom(scale, GetViewportCenter());

    /// <summary>
    /// Returns true if the given point (relative to <paramref name="relativeTo"/>) falls inside
    /// the currently rendered image rectangle (accounting for Uniform aspect fit, zoom, and pan).
    /// Returns false when clicking on empty letterbox/pillarbox blank space around the photo.
    /// </summary>
    public bool IsPointOverImage(Visual relativeTo, Point point)
    {
        if (!HasImage || _naturalWidth <= 0 || _naturalHeight <= 0)
            return false;

        Image active = ActiveImage;
        if (active.Bounds.Width > 0.5 && active.Bounds.Height > 0.5 &&
            relativeTo.TranslatePoint(point, active) is { } imgPt)
        {
            return imgPt.X >= 0 && imgPt.X <= active.Bounds.Width &&
                   imgPt.Y >= 0 && imgPt.Y <= active.Bounds.Height;
        }

        if (relativeTo.TranslatePoint(point, ViewportGrid) is { } vpPt)
        {
            var (cl, ct, cw, ch) = GetContentLayout();
            var rect = new Rect(
                cl * _currentScale + ActiveTranslate.X,
                ct * _currentScale + ActiveTranslate.Y,
                cw * _currentScale,
                ch * _currentScale);
            return rect.Contains(vpPt);
        }

        return false;
    }

    public (double Scale, double PanX, double PanY) GetZoomPanState()
    {
        if (_pendingZoomPan is { } pending)
            return pending;

        var (cl, ct, cw, ch) = GetContentLayout();
        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        double s = _currentScale;
        double sw = cw * s;
        double sh = ch * s;

        double px = 0.5, py = 0.5;
        if (sw > vw + 0.01)
        {
            double min = vw - sw - cl * s;
            double max = -cl * s;
            px = max > min ? (ActiveTranslate.X - min) / (max - min) : 0.5;
        }
        if (sh > vh + 0.01)
        {
            double min = vh - sh - ct * s;
            double max = -ct * s;
            py = max > min ? (ActiveTranslate.Y - min) / (max - min) : 0.5;
        }
        return (s, Math.Clamp(px, 0, 1), Math.Clamp(py, 0, 1));
    }

    public void ApplyZoomPanState(double scale, double panX, double panY)
    {
        double clampedScale = Math.Clamp(scale, 1.0, MaxZoom);
        double clampedPanX = Math.Clamp(panX, 0.0, 1.0);
        double clampedPanY = Math.Clamp(panY, 0.0, 1.0);

        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        if (!IsEffectivelyVisible || _naturalWidth <= 0 || _naturalHeight <= 0 || vw <= 0 || vh <= 0)
        {
            _pendingZoomPan = (clampedScale, clampedPanX, clampedPanY);
            if (clampedScale <= 1.001)
                ApplyTransform(1.0, 0.0, 0.0);
            InvalidateArrange();
            return;
        }

        _pendingZoomPan = null;
        ApplyZoomPanCore(clampedScale, clampedPanX, clampedPanY);
    }

    private bool TryFlushPendingZoomPan()
    {
        if (_pendingZoomPan is not { } pending)
            return false;

        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        if (!IsEffectivelyVisible || _naturalWidth <= 0 || _naturalHeight <= 0 || vw <= 0 || vh <= 0)
            return false;

        _pendingZoomPan = null;
        ApplyZoomPanCore(pending.Scale, pending.PanX, pending.PanY);
        return true;
    }

    private void ApplyZoomPanCore(double scale, double panX, double panY)
    {
        UpdatePixelScale();
        var (cl, ct, cw, ch) = GetContentLayout();
        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        double sw = cw * scale;
        double sh = ch * scale;

        double tx = sw > vw + 0.01
            ? (vw - sw - cl * scale) + panX * (sw - vw)
            : (vw - sw) / 2.0 - cl * scale;
        double ty = sh > vh + 0.01
            ? (vh - sh - ct * scale) + panY * (sh - vh)
            : (vh - sh) / 2.0 - ct * scale;

        ApplyTransform(scale, tx, ty);
    }

    private void CancelPendingLoad()
    {
        CancellationTokenSource? old = _loadCts;
        _loadCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }

    internal void SetCanvasCrop(bool crop)
    {
        var stretch = crop ? Avalonia.Media.Stretch.UniformToFill : Avalonia.Media.Stretch.Uniform;
        if (ImageLayerA.Stretch == stretch) return;
        ImageLayerA.Stretch = ImageLayerB.Stretch = stretch;
        ResetToFit();
    }

    private (double Left, double Top, double Width, double Height) GetContentLayout()
    {
        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        if (vw <= 0 || vh <= 0 || _naturalWidth <= 0 || _naturalHeight <= 0)
            return (0, 0, vw, vh);

        double imgAspect = _naturalWidth / _naturalHeight;
        double viewAspect = vw / vh;
        double cw, ch;

        if ((viewAspect >= imgAspect) != (ImageLayerA.Stretch == Avalonia.Media.Stretch.UniformToFill))
        {
            ch = vh;
            cw = vh * imgAspect;
        }
        else
        {
            cw = vw;
            ch = vw / imgAspect;
        }

        return ((vw - cw) / 2.0, (vh - ch) / 2.0, cw, ch);
    }

    private void UpdatePixelScale()
    {
        var (_, _, cw, _) = GetContentLayout();
        double renderScale = VisualRoot is TopLevel tl ? tl.RenderScaling : 1.0;
        if (cw > 0 && _naturalWidth > 0)
            _pixelScale = _naturalWidth / (cw * renderScale);
        else
            _pixelScale = 1.0;
    }

    private Point GetViewportCenter() =>
        new(ViewportGrid.Bounds.Width / 2.0, ViewportGrid.Bounds.Height / 2.0);

    private void PerformZoom(double targetScale, Point anchor)
    {
        if (!ZoomEnabled || !HasImage) return;

        _pendingZoomPan = null;
        double newScale = Math.Clamp(targetScale, 1.0, MaxZoom);
        if (Math.Abs(newScale - 1.0) < 0.015)
        {
            ApplyTransform(1.0, 0, 0);
            return;
        }

        double oldScale = _currentScale;
        double oldTx = ActiveTranslate.X;
        double oldTy = ActiveTranslate.Y;

        // Point in Image element space before transform: imgX = (anchor.X - oldTx) / oldScale
        double imgX = (anchor.X - oldTx) / oldScale;
        double imgY = (anchor.Y - oldTy) / oldScale;

        double newTx = anchor.X - imgX * newScale;
        double newTy = anchor.Y - imgY * newScale;

        var (clampedX, clampedY) = ClampTranslation(newScale, newTx, newTy);
        ApplyTransform(newScale, clampedX, clampedY);
    }

    private (double Tx, double Ty) ClampTranslation(double scale, double tx, double ty)
    {
        if (scale <= 1.001)
            return (0, 0);

        double vw = ViewportGrid.Bounds.Width;
        double vh = ViewportGrid.Bounds.Height;
        if (vw <= 0 || vh <= 0)
            return (0, 0);

        var (cl, ct, cw, ch) = GetContentLayout();
        double scaledW = cw * scale;
        double scaledH = ch * scale;
        double scaledLeft = cl * scale;
        double scaledTop = ct * scale;

        double finalTx;
        if (scaledW <= vw)
        {
            finalTx = (vw - scaledW) / 2.0 - scaledLeft;
        }
        else
        {
            double minTx = vw - scaledLeft - scaledW;
            double maxTx = -scaledLeft;
            finalTx = Math.Clamp(tx, minTx, maxTx);
        }

        double finalTy;
        if (scaledH <= vh)
        {
            finalTy = (vh - scaledH) / 2.0 - scaledTop;
        }
        else
        {
            double minTy = vh - scaledTop - scaledH;
            double maxTy = -scaledTop;
            finalTy = Math.Clamp(ty, minTy, maxTy);
        }

        return (finalTx, finalTy);
    }

    private void ApplyTransform(double scale, double tx, double ty)
    {
        bool changed = Math.Abs(scale - _currentScale) > 0.0005;
        _currentScale = scale;

        ActiveScale.ScaleX = scale;
        ActiveScale.ScaleY = scale;
        ActiveTranslate.X = tx;
        ActiveTranslate.Y = ty;

        Cursor targetCursor = scale > 1.01
            ? (_isDragging ? HandCursor : SizeAllCursor)
            : Cursor.Default;
        if (!ReferenceEquals(ViewportGrid.Cursor, targetCursor))
            ViewportGrid.Cursor = targetCursor;

        if (changed)
            ScaleChanged?.Invoke(_currentScale);
    }

    // ── Input Handlers ────────────────────────────────────────────

    private void OnViewportPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!ZoomEnabled || !HasImage) return;

        bool ctrlHeld = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (!ConsumeWheelAtFit && !ctrlHeld && _currentScale <= 1.005)
            return;

        double delta = e.Delta.Y;
        if (Math.Abs(delta) < 0.001) return;

        // Proportional zoom prevents Precision Touchpad fractional scroll explosions.
        double factor = Math.Pow(1.18, Math.Clamp(delta, -3.0, 3.0));
        Point pos = e.GetPosition(ViewportGrid);
        PerformZoom(_currentScale * factor, pos);
        e.Handled = true;
    }

    private void OnViewportPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ZoomEnabled || !HasImage || _currentScale <= 1.005) return;

        PointerPoint pt = e.GetCurrentPoint(ViewportGrid);
        if (!pt.Properties.IsLeftButtonPressed) return;
        if (!IsPointOverImage(ViewportGrid, pt.Position)) return;

        _isDragging = true;
        _dragStartPoint = pt.Position;
        _dragStartTx = ActiveTranslate.X;
        _dragStartTy = ActiveTranslate.Y;
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(ViewportGrid);
        ViewportGrid.Cursor = HandCursor;
        e.Handled = true;
    }

    private void OnViewportPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isDragging) return;

        Point pt = e.GetPosition(ViewportGrid);
        double nextTx = _dragStartTx + (pt.X - _dragStartPoint.X);
        double nextTy = _dragStartTy + (pt.Y - _dragStartPoint.Y);
        var (clampedX, clampedY) = ClampTranslation(_currentScale, nextTx, nextTy);
        ApplyTransform(_currentScale, clampedX, clampedY);
        e.Handled = true;
    }

    private void OnViewportPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDragging) return;
        EndDrag();
        e.Handled = true;
    }

    private void OnViewportPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        EndDrag();
    }

    private void EndDrag()
    {
        _isDragging = false;
        if (_capturedPointer != null)
        {
            try { _capturedPointer.Capture(null); } catch { }
            _capturedPointer = null;
        }
        ViewportGrid.Cursor = _currentScale > 1.01 ? SizeAllCursor : Cursor.Default;
    }

    private void OnViewportDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!ZoomEnabled || !HasImage) return;
        Point anchor = e.GetPosition(ViewportGrid);
        if (!IsPointOverImage(ViewportGrid, anchor)) return;

        UpdatePixelScale();
        bool isAtFit = Math.Abs(_currentScale - 1.0) < 0.015;
        double target = isAtFit ? Math.Clamp(_pixelScale, 2.0, Math.Min(MaxZoom, 5.0)) : 1.0;
        PerformZoom(target, anchor);
        e.Handled = true;
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (!HasImage) return;
        if (TryFlushPendingZoomPan())
            return;
        UpdatePixelScale();
        var (tx, ty) = ClampTranslation(_currentScale, ActiveTranslate.X, ActiveTranslate.Y);
        ApplyTransform(_currentScale, tx, ty);
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_pendingZoomPan.HasValue)
            TryFlushPendingZoomPan();
    }
}
