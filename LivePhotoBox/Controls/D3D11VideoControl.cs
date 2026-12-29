using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using LivePhotoBox.Media;

namespace LivePhotoBox.Controls;

public sealed record D3D11SurfaceCapabilities(
    bool IsSupported,
    ulong AdapterLuid,
    bool PreferNtHandle,
    bool PreferKeyedMutex,
    string BackendInfo);

/// <summary>
/// Pure Direct3D 11 CompositionDrawingSurface monitor control (zero OpenGL, zero Airspace occlusion).
/// Imports shared ID3D11Texture2D handles produced by LivePhotoBox.Video.Libav.dll directly into Avalonia's compositor,
/// and supports interactive cursor-anchored wheel zoom, clamped panning, and Fit &lt;-&gt; 1:1 toggle matching PhotoViewer.
/// </summary>
public sealed class D3D11VideoControl : Control
{
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor SizeAllCursor = new(StandardCursorType.SizeAll);

    public static readonly StyledProperty<double> MaxZoomProperty =
        AvaloniaProperty.Register<D3D11VideoControl, double>(nameof(MaxZoom), 10.0);

    public static readonly StyledProperty<bool> ZoomEnabledProperty =
        AvaloniaProperty.Register<D3D11VideoControl, bool>(nameof(ZoomEnabled), true);

    public static readonly StyledProperty<bool> ConsumeWheelAtFitProperty =
        AvaloniaProperty.Register<D3D11VideoControl, bool>(nameof(ConsumeWheelAtFit), true);

    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<D3D11VideoControl, Stretch>(nameof(Stretch), Stretch.Uniform);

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

    public bool ConsumeWheelAtFit
    {
        get => GetValue(ConsumeWheelAtFitProperty);
        set => SetValue(ConsumeWheelAtFitProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    private TaskCompletionSource<D3D11SurfaceCapabilities> _surfaceReadyTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Compositor? _compositor;
    private ICompositionGpuInterop? _gpuInterop;
    private CompositionDrawingSurface? _drawingSurface;
    private CompositionSurfaceVisual? _surfaceVisual;
    private readonly ICompositionImportedGpuImage?[] _slotImages = new ICompositionImportedGpuImage?[2];
    private readonly nint[] _slotHandles = new nint[2];
    private ulong _importedGeneration;
    private int _importedWidth;
    private int _importedHeight;

    private NativeD3D11VideoPlayer? _player;
    private int _frameUpdatePending;
    private int _attachGeneration;
    private int _playerGeneration;
    private bool _isPresenting;
    private bool _reschedulePending;
    private bool _initializing;
    private bool _disposed;
    private bool _hasPresentedFirstFrame;
    private int _consecutivePresentErrors;
    private bool _needsSlotReset;

    private double _currentScale = 1.0;
    private double _panTx;
    private double _panTy;
    private (double Scale, double PanX, double PanY)? _pendingZoomPan;
    private bool _isDragging;
    private Point _dragStartPoint;
    private double _dragStartTx;
    private double _dragStartTy;
    private IPointer? _capturedPointer;

    static D3D11VideoControl()
    {
        StretchProperty.Changed.AddClassHandler<D3D11VideoControl>((c, _) => c.OnStretchChanged());
    }

    public D3D11VideoControl()
    {
        ClipToBounds = true;
        DoubleTapped += OnControlDoubleTapped;
        LayoutUpdated += OnLayoutUpdated;
    }

    private void OnStretchChanged()
    {
        var (tx, ty) = ClampTranslation(_currentScale, _panTx, _panTy);
        ApplyTransform(_currentScale, tx, ty);
    }

    public void ResetPresentationState()
    {
        _hasPresentedFirstFrame = false;
        _consecutivePresentErrors = 0;
    }

    public bool HasPresentedCurrentSource => _hasPresentedFirstFrame;
    public double CurrentScale => _currentScale;

    public event Action<double>? ScaleChanged;
    public event EventHandler? FirstFramePresented;
    public event EventHandler? FramePresented;
    public event EventHandler<string>? InteropError;
    public string? LastError { get; private set; }
    public Task<D3D11SurfaceCapabilities> SurfaceReadyTask => _surfaceReadyTcs.Task;

    public override void Render(DrawingContext context)
    {
        // Fill transparent hit-test surface so Avalonia routes wheel/drag/double-tap events cleanly.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        base.Render(context);
    }

    public bool IsPointOverVideo(Point localPoint)
    {
        var (cl, ct, cw, ch) = GetContentLayout();
        if (cw <= 0 || ch <= 0)
            return false;

        var rect = new Rect(
            cl * _currentScale + _panTx,
            ct * _currentScale + _panTy,
            cw * _currentScale,
            ch * _currentScale);
        return rect.Contains(localPoint);
    }

    public NativeD3D11VideoPlayer? Player
    {
        get => _player;
        set
        {
            if (ReferenceEquals(_player, value))
                return;

            if (_player != null)
                _player.FrameReady -= OnPlayerFrameReady;

            _player = value;
            _playerGeneration++;
            _hasPresentedFirstFrame = false;
            _consecutivePresentErrors = 0;
            // Invalidate imported shared handles so Windows LIFO kernel handle reuse never aliases an old player's slot.
            _needsSlotReset = true;
            _importedGeneration = 0;
            _importedWidth = 0;
            _importedHeight = 0;

            if (_player != null)
            {
                _player.FrameReady += OnPlayerFrameReady;
                RequestFramePresent();
            }
        }
    }

    public void ResetToFit()
    {
        _pendingZoomPan = null;
        ApplyTransform(1.0, 0.0, 0.0);
    }

    public void ZoomIn() => PerformZoom(_currentScale * 1.5, GetViewportCenter());

    public void ZoomOut() => PerformZoom(_currentScale / 1.5, GetViewportCenter());

    public void SetScale(double scale) => PerformZoom(scale, GetViewportCenter());

    public (double Scale, double PanX, double PanY) GetZoomPanState()
    {
        if (_pendingZoomPan is { } pending)
            return pending;

        var (cl, ct, cw, ch) = GetContentLayout();
        double vw = Bounds.Width;
        double vh = Bounds.Height;
        double s = _currentScale;
        double sw = cw * s;
        double sh = ch * s;

        double px = 0.5, py = 0.5;
        if (sw > vw + 0.01)
        {
            double min = vw - sw - cl * s;
            double max = -cl * s;
            px = max > min ? (_panTx - min) / (max - min) : 0.5;
        }
        if (sh > vh + 0.01)
        {
            double min = vh - sh - ct * s;
            double max = -ct * s;
            py = max > min ? (_panTy - min) / (max - min) : 0.5;
        }
        return (s, Math.Clamp(px, 0.0, 1.0), Math.Clamp(py, 0.0, 1.0));
    }

    public void ApplyZoomPanState(double scale, double panX, double panY)
    {
        double clampedScale = Math.Clamp(scale, 1.0, MaxZoom);
        double clampedPanX = Math.Clamp(panX, 0.0, 1.0);
        double clampedPanY = Math.Clamp(panY, 0.0, 1.0);

        var (vwPx, vhPx) = GetEffectiveVideoDimensions();
        if (!IsEffectivelyVisible || Bounds.Width <= 0 || Bounds.Height <= 0 || vwPx <= 0 || vhPx <= 0)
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

        var (vwPx, vhPx) = GetEffectiveVideoDimensions();
        if (!IsEffectivelyVisible || Bounds.Width <= 0 || Bounds.Height <= 0 || vwPx <= 0 || vhPx <= 0)
            return false;

        _pendingZoomPan = null;
        ApplyZoomPanCore(pending.Scale, pending.PanX, pending.PanY);
        return true;
    }

    private void ApplyZoomPanCore(double scale, double panX, double panY)
    {
        var (cl, ct, cw, ch) = GetContentLayout();
        double vw = Bounds.Width;
        double vh = Bounds.Height;
        double sw = cw * scale;
        double sh = ch * scale;

        double tx = sw > vw + 0.01
            ? (vw - sw - cl * scale) + panX * (sw - vw)
            : (vw - sw) * 0.5 - cl * scale;
        double ty = sh > vh + 0.01
            ? (vh - sh - ct * scale) + panY * (sh - vh)
            : (vh - sh) * 0.5 - ct * scale;

        ApplyTransform(scale, tx, ty);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed)
        {
            _disposed = false;
            _initializing = false;
            _hasPresentedFirstFrame = false;
            _consecutivePresentErrors = 0;
            _needsSlotReset = true;
            _surfaceReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_player != null)
            {
                _player.FrameReady -= OnPlayerFrameReady;
                _player.FrameReady += OnPlayerFrameReady;
            }
        }
        if (!_initializing && _gpuInterop == null)
        {
            _initializing = true;
            int attachGen = ++_attachGeneration;
            _ = InitializeCompositionAsync(attachGen);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attachGeneration++;
        _disposed = true;
        _initializing = false;
        _pendingZoomPan = null;
        _surfaceReadyTcs.TrySetResult(new D3D11SurfaceCapabilities(false, 0, true, true, "Detached"));
        EndDrag();
        if (_player != null)
            _player.FrameReady -= OnPlayerFrameReady;

        ReleaseGpuResources();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (TryFlushPendingZoomPan())
            return;
        var (tx, ty) = ClampTranslation(_currentScale, _panTx, _panTy);
        ApplyTransform(_currentScale, tx, ty);
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_pendingZoomPan.HasValue)
        {
            TryFlushPendingZoomPan();
            return;
        }

        if (_surfaceVisual != null &&
            (_surfaceVisual.Size.X <= 0 || _surfaceVisual.Size.Y <= 0) &&
            IsEffectivelyVisible &&
            Bounds.Width > 0 && Bounds.Height > 0)
        {
            UpdateVisualLayout(_importedWidth, _importedHeight);
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!ZoomEnabled || e.Handled)
            return;

        var (vwPx, vhPx) = GetEffectiveVideoDimensions();
        if (vwPx <= 0 || vhPx <= 0)
            return;

        bool ctrlHeld = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        if (!ConsumeWheelAtFit && !ctrlHeld && _currentScale <= 1.005)
            return;

        double delta = e.Delta.Y;
        if (Math.Abs(delta) < 0.001)
            return;

        // Scale proportionally so Windows Precision Touchpad fractional deltas zoom smoothly.
        double factor = Math.Pow(1.18, Math.Clamp(delta, -3.0, 3.0));
        PerformZoom(_currentScale * factor, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!ZoomEnabled || _currentScale <= 1.005 || e.Handled)
            return;

        PointerPoint pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed)
            return;
        if (!IsPointOverVideo(pt.Position))
            return;

        _isDragging = true;
        _dragStartPoint = pt.Position;
        _dragStartTx = _panTx;
        _dragStartTy = _panTy;
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(this);
        Cursor = HandCursor;
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_isDragging)
            return;

        Point pt = e.GetPosition(this);
        double nextTx = _dragStartTx + (pt.X - _dragStartPoint.X);
        double nextTy = _dragStartTy + (pt.Y - _dragStartPoint.Y);
        var (clampedX, clampedY) = ClampTranslation(_currentScale, nextTx, nextTy);
        ApplyTransform(_currentScale, clampedX, clampedY);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDragging)
            return;
        EndDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    private void OnControlDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!ZoomEnabled)
            return;

        Point anchor = e.GetPosition(this);
        if (!IsPointOverVideo(anchor))
            return;

        bool isAtFit = Math.Abs(_currentScale - 1.0) < 0.015;
        double target = isAtFit ? Math.Clamp(ComputePixelScale(), 2.0, Math.Min(MaxZoom, 5.0)) : 1.0;
        PerformZoom(target, anchor);
        e.Handled = true;
    }

    private void EndDrag()
    {
        _isDragging = false;
        if (_capturedPointer != null)
        {
            try { _capturedPointer.Capture(null); } catch { }
            _capturedPointer = null;
        }
        Cursor = _currentScale > 1.01 ? SizeAllCursor : Cursor.Default;
    }

    private (int Width, int Height) GetEffectiveVideoDimensions()
    {
        int w = _importedWidth > 0 ? _importedWidth : (_player?.VideoWidth ?? 0);
        int h = _importedHeight > 0 ? _importedHeight : (_player?.VideoHeight ?? 0);
        return (w, h);
    }

    private (double Left, double Top, double Width, double Height) GetContentLayout()
    {
        double vw = Bounds.Width;
        double vh = Bounds.Height;
        var (videoW, videoH) = GetEffectiveVideoDimensions();
        if (vw <= 0 || vh <= 0 || videoW <= 0 || videoH <= 0)
            return (0.0, 0.0, vw, vh);

        double fitScale = Stretch == Stretch.UniformToFill
            ? Math.Max(vw / videoW, vh / videoH)
            : Math.Min(vw / videoW, vh / videoH);
        double cw = videoW * fitScale;
        double ch = videoH * fitScale;
        return ((vw - cw) * 0.5, (vh - ch) * 0.5, cw, ch);
    }

    private double ComputePixelScale()
    {
        var (_, _, cw, _) = GetContentLayout();
        var (videoW, _) = GetEffectiveVideoDimensions();
        double renderScale = VisualRoot is TopLevel tl ? tl.RenderScaling : 1.0;
        if (cw > 0 && videoW > 0)
            return videoW / (cw * renderScale);
        return 2.0;
    }

    private Point GetViewportCenter() => new(Bounds.Width * 0.5, Bounds.Height * 0.5);

    private void PerformZoom(double targetScale, Point anchor)
    {
        if (!ZoomEnabled)
            return;

        _pendingZoomPan = null;
        var (videoW, videoH) = GetEffectiveVideoDimensions();
        if (videoW <= 0 || videoH <= 0)
            return;

        double newScale = Math.Clamp(targetScale, 1.0, MaxZoom);
        if (Math.Abs(newScale - 1.0) < 0.015)
        {
            ApplyTransform(1.0, 0.0, 0.0);
            return;
        }

        double oldScale = _currentScale;
        double imgX = (anchor.X - _panTx) / oldScale;
        double imgY = (anchor.Y - _panTy) / oldScale;
        double newTx = anchor.X - imgX * newScale;
        double newTy = anchor.Y - imgY * newScale;

        var (clampedX, clampedY) = ClampTranslation(newScale, newTx, newTy);
        ApplyTransform(newScale, clampedX, clampedY);
    }

    private (double Tx, double Ty) ClampTranslation(double scale, double tx, double ty)
    {
        if (scale <= 1.001)
            return (0.0, 0.0);

        double vw = Bounds.Width;
        double vh = Bounds.Height;
        if (vw <= 0 || vh <= 0)
            return (0.0, 0.0);

        var (cl, ct, cw, ch) = GetContentLayout();
        double scaledW = cw * scale;
        double scaledH = ch * scale;
        double scaledLeft = cl * scale;
        double scaledTop = ct * scale;

        double finalTx = scaledW <= vw
            ? (vw - scaledW) * 0.5 - scaledLeft
            : Math.Clamp(tx, vw - scaledLeft - scaledW, -scaledLeft);

        double finalTy = scaledH <= vh
            ? (vh - scaledH) * 0.5 - scaledTop
            : Math.Clamp(ty, vh - scaledTop - scaledH, -scaledTop);

        return (finalTx, finalTy);
    }

    private void ApplyTransform(double scale, double tx, double ty)
    {
        bool changed = Math.Abs(scale - _currentScale) > 0.0005;
        _currentScale = scale;
        _panTx = tx;
        _panTy = ty;

        Cursor targetCursor = scale > 1.01
            ? (_isDragging ? HandCursor : SizeAllCursor)
            : Cursor.Default;
        if (!ReferenceEquals(Cursor, targetCursor))
            Cursor = targetCursor;

        UpdateVisualLayout(_importedWidth, _importedHeight);

        if (changed)
            ScaleChanged?.Invoke(_currentScale);
    }

    private async Task InitializeCompositionAsync(int attachGen)
    {
        var readyTcs = _surfaceReadyTcs;
        try
        {
            var selfVisual = ElementComposition.GetElementVisual(this);
            var compositor = selfVisual?.Compositor;
            if (compositor == null)
            {
                readyTcs.TrySetResult(new D3D11SurfaceCapabilities(false, 0, true, true, "No compositor"));
                return;
            }

            var gpuInterop = await compositor.TryGetCompositionGpuInterop();
            if (_disposed || attachGen != _attachGeneration)
            {
                readyTcs.TrySetResult(new D3D11SurfaceCapabilities(false, 0, true, true, "Detached"));
                return;
            }
            if (gpuInterop == null)
            {
                readyTcs.TrySetResult(new D3D11SurfaceCapabilities(false, 0, true, true, "GPU interop unavailable"));
                return;
            }

            var supported = gpuInterop.SupportedImageHandleTypes;
            bool supportsNt = supported.Contains(KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle);
            bool supportsGlobal = supported.Contains(KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle);

            if (!supportsNt && !supportsGlobal)
            {
                readyTcs.TrySetResult(new D3D11SurfaceCapabilities(
                    false, 0, false, false, $"Unsupported handles: {string.Join(", ", supported)}"));
                return;
            }

            string selectedType = supportsNt
                ? KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle
                : KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;

            var syncCaps = gpuInterop.GetSynchronizationCapabilities(selectedType);
            bool preferKeyedMutex = syncCaps.HasFlag(CompositionGpuImportedImageSynchronizationCapabilities.KeyedMutex);

            ulong luid = 0;
            if (gpuInterop.DeviceLuid is { Length: >= 8 } luidBytes)
                luid = BitConverter.ToUInt64(luidBytes, 0);

            if (_disposed || attachGen != _attachGeneration)
            {
                readyTcs.TrySetResult(new D3D11SurfaceCapabilities(false, 0, true, true, "Detached"));
                return;
            }

            _compositor = compositor;
            _gpuInterop = gpuInterop;
            _drawingSurface = compositor.CreateDrawingSurface();
            _surfaceVisual = compositor.CreateSurfaceVisual();
            _surfaceVisual.Surface = _drawingSurface;
            ElementComposition.SetElementChildVisual(this, _surfaceVisual);

            UpdateVisualLayout(0, 0);

            string info = $"D3D11 {(supportsNt ? "NT" : "Global")}+PingPongKeyedMutex(0→0)";
            readyTcs.TrySetResult(new D3D11SurfaceCapabilities(true, luid, supportsNt, preferKeyedMutex, info));
            if (_player != null)
                RequestFramePresent();
        }
        catch (Exception ex)
        {
            readyTcs.TrySetResult(new D3D11SurfaceCapabilities(false, 0, true, true, ex.Message));
        }
    }

    private void OnPlayerFrameReady(object? sender, EventArgs e)
    {
        RequestFramePresent();
    }

    private void RequestFramePresent()
    {
        if (_disposed || _drawingSurface == null || _gpuInterop == null)
            return;

        if (Interlocked.Exchange(ref _frameUpdatePending, 1) == 0)
        {
            Dispatcher.UIThread.Post(PresentLatestFrame, DispatcherPriority.Render);
        }
    }

    private async void PresentLatestFrame()
    {
        Interlocked.Exchange(ref _frameUpdatePending, 0);

        if (_disposed || _player == null || _drawingSurface == null || _gpuInterop == null)
            return;

        if (_isPresenting)
        {
            _reschedulePending = true;
            return;
        }

        _isPresenting = true;
        try
        {
            do
            {
                _reschedulePending = false;
                if (_disposed || _player == null || _drawingSurface == null || _gpuInterop == null)
                    break;

                try
                {
                    var activePlayer = _player;
                    int playerGen = _playerGeneration;
                    int attachGen = _attachGeneration;
                    SharedD3D11SurfaceSnapshot? snap = activePlayer.GetSharedSurface();
                    if (snap == null || snap.SharedHandle == nint.Zero || snap.Width <= 0 || snap.Height <= 0 ||
                        snap.SlotIndex is < 0 or >= 2)
                    {
                        continue;
                    }

                    bool sizeOrGenChanged = _needsSlotReset ||
                                            _importedGeneration != snap.SurfaceGeneration ||
                                            _importedWidth != snap.Width ||
                                            _importedHeight != snap.Height;
                    if (sizeOrGenChanged)
                    {
                        _needsSlotReset = false;
                        await DisposeAllSlotImagesAsync();
                        if (_disposed || attachGen != _attachGeneration || playerGen != _playerGeneration || _drawingSurface == null || _gpuInterop == null)
                            break;
                        _importedGeneration = snap.SurfaceGeneration;
                        _importedWidth = snap.Width;
                        _importedHeight = snap.Height;
                        if (!TryFlushPendingZoomPan())
                        {
                            var (clampedX, clampedY) = ClampTranslation(_currentScale, _panTx, _panTy);
                            _panTx = clampedX;
                            _panTy = clampedY;
                            UpdateVisualLayout(snap.Width, snap.Height);
                        }
                    }

                    int slot = snap.SlotIndex;
                    if (_slotImages[slot] == null || _slotHandles[slot] != snap.SharedHandle)
                    {
                        var staleImg = _slotImages[slot];
                        _slotImages[slot] = null;
                        _slotHandles[slot] = nint.Zero;
                        await DisposeImportedImageAsync(staleImg);
                        if (_disposed || attachGen != _attachGeneration || playerGen != _playerGeneration || _drawingSurface == null || _gpuInterop == null)
                            break;

                        string handleType = snap.IsNtHandle
                            ? KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureNtHandle
                            : KnownPlatformGraphicsExternalImageHandleTypes.D3D11TextureGlobalSharedHandle;

                        var props = new PlatformGraphicsExternalImageProperties
                        {
                            Width = snap.Width,
                            Height = snap.Height,
                            Format = PlatformGraphicsExternalImageFormat.R8G8B8A8UNorm,
                            MemorySize = (ulong)snap.Width * (ulong)snap.Height * 4UL,
                            TopLeftOrigin = true
                        };

                        ICompositionImportedGpuImage imported = _gpuInterop.ImportImage(
                            new PlatformHandle(snap.SharedHandle, handleType),
                            props);
                        await imported.ImportCompleted;
                        if (_disposed || attachGen != _attachGeneration || playerGen != _playerGeneration || _drawingSurface == null || _gpuInterop == null)
                        {
                            await DisposeImportedImageAsync(imported);
                            break;
                        }
                        _slotImages[slot] = imported;
                        _slotHandles[slot] = snap.SharedHandle;
                    }

                    if (_surfaceVisual != null &&
                        (_surfaceVisual.Size.X <= 0 || _surfaceVisual.Size.Y <= 0) &&
                        Bounds.Width > 0 && Bounds.Height > 0)
                    {
                        UpdateVisualLayout(snap.Width, snap.Height);
                    }

                    ICompositionImportedGpuImage? img = _slotImages[slot];
                    if (img != null && !_disposed && attachGen == _attachGeneration && _drawingSurface != null)
                    {
                        await _drawingSurface.UpdateWithKeyedMutexAsync(img, acquireIndex: 0u, releaseIndex: 0u);
                        if (_disposed || attachGen != _attachGeneration || playerGen != _playerGeneration || !ReferenceEquals(_player, activePlayer))
                            break;
                        _consecutivePresentErrors = 0;
                        if (!_hasPresentedFirstFrame)
                        {
                            _hasPresentedFirstFrame = true;
                            FirstFramePresented?.Invoke(this, EventArgs.Empty);
                        }
                        FramePresented?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch (Exception ex)
                {
                    if (_disposed)
                        break;
                    LastError = ex.Message;
                    InteropError?.Invoke(this, ex.Message);
                    await DisposeAllSlotImagesAsync();
                    _importedGeneration = 0;
                    _importedWidth = 0;
                    _importedHeight = 0;
                    if (++_consecutivePresentErrors >= 5)
                    {
                        _reschedulePending = false;
                        break;
                    }
                    await Task.Delay(100);
                }
            }
            while (_reschedulePending && !_disposed);
        }
        finally
        {
            _isPresenting = false;
        }
    }

    private void UpdateVisualLayout(int videoW, int videoH)
    {
        if (_surfaceVisual == null) return;

        double boundsW = Bounds.Width;
        double boundsH = Bounds.Height;
        if (boundsW <= 0 || boundsH <= 0)
        {
            _surfaceVisual.Size = Vector2.Zero;
            return;
        }

        if (videoW <= 0 && _player != null)
        {
            videoW = _player.VideoWidth;
            videoH = _player.VideoHeight;
        }

        if (videoW <= 0 || videoH <= 0)
        {
            _surfaceVisual.Offset = Vector3.Zero;
            _surfaceVisual.Size = new Vector2((float)boundsW, (float)boundsH);
            return;
        }

        double fitScale = Stretch == Stretch.UniformToFill
            ? Math.Max(boundsW / videoW, boundsH / videoH)
            : Math.Min(boundsW / videoW, boundsH / videoH);
        double cw = videoW * fitScale;
        double ch = videoH * fitScale;
        double cl = (boundsW - cw) * 0.5;
        double ct = (boundsH - ch) * 0.5;

        double drawW = cw * _currentScale;
        double drawH = ch * _currentScale;
        double offsetX = cl * _currentScale + _panTx;
        double offsetY = ct * _currentScale + _panTy;

        _surfaceVisual.Offset = new Vector3((float)offsetX, (float)offsetY, 0f);
        _surfaceVisual.Size = new Vector2((float)drawW, (float)drawH);
    }

    private void ReleaseGpuResources()
    {
        try { ElementComposition.SetElementChildVisual(this, null); } catch { }
        var surfaceToDispose = _drawingSurface;
        // Snapshot and clear instance slot arrays synchronously so rapid re-attach never has its new slots disposed by old teardown.
        var detachedSlots = new ICompositionImportedGpuImage?[_slotImages.Length];
        for (int i = 0; i < _slotImages.Length; i++)
        {
            detachedSlots[i] = _slotImages[i];
            _slotImages[i] = null;
            _slotHandles[i] = nint.Zero;
        }
        _drawingSurface = null;
        _surfaceVisual = null;
        _gpuInterop = null;
        _compositor = null;
        _importedGeneration = 0;
        _importedWidth = 0;
        _importedHeight = 0;
        _ = ReleaseGpuResourcesAsync(surfaceToDispose, detachedSlots);
    }

    private static async Task ReleaseGpuResourcesAsync(
        CompositionDrawingSurface? surfaceToDispose,
        ICompositionImportedGpuImage?[] detachedSlots)
    {
        for (int i = 0; i < detachedSlots.Length; i++)
        {
            await DisposeImportedImageAsync(detachedSlots[i]);
            detachedSlots[i] = null;
        }
        try { surfaceToDispose?.Dispose(); } catch { }
    }

    private async Task DisposeAllSlotImagesAsync()
    {
        var snapshot = new ICompositionImportedGpuImage?[_slotImages.Length];
        for (int i = 0; i < _slotImages.Length; i++)
        {
            snapshot[i] = _slotImages[i];
            _slotImages[i] = null;
            _slotHandles[i] = nint.Zero;
        }
        for (int i = 0; i < snapshot.Length; i++)
            await DisposeImportedImageAsync(snapshot[i]);
    }

    private static async Task DisposeImportedImageAsync(ICompositionImportedGpuImage? image)
    {
        if (image == null) return;
        try
        {
            await image.DisposeAsync();
        }
        catch
        {
            // Ignore errors during teardown.
        }
    }
}
