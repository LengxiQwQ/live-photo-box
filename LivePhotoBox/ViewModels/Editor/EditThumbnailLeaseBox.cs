using System;
using System.Threading;
using Avalonia.Media.Imaging;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 独立拥有的 Avalonia Bitmap 轻量租约（用于临时内存/文件解码，绝不污染全局 ThumbnailCacheService）。
/// </summary>
public sealed class OwnedBitmapLease : IDisposable
{
    private Bitmap? _bitmap;

    public OwnedBitmapLease(Bitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        _bitmap = bitmap;
    }

    public bool IsDisposed => Volatile.Read(ref _bitmap) == null;

    public Bitmap? BitmapOrNull => Volatile.Read(ref _bitmap);

    public void Dispose()
    {
        Bitmap? bmp = Interlocked.Exchange(ref _bitmap, null);
        try { bmp?.Dispose(); }
        catch { }
    }
}

/// <summary>
/// 严格执行「先通知 UI 解绑，再释放旧租约」生命周期不变量的缩略图租约容器，
/// 从根源杜绝 Avalonia RenderThread 对已释放位图的 Use-After-Dispose 崩溃。
/// </summary>
public sealed class EditThumbnailLeaseBox<TLease> : IDisposable
    where TLease : class, IDisposable
{
    private readonly Func<TLease, Bitmap?> _bitmapAccessor;
    private readonly Action _notifyChanged;
    private TLease? _current;
    private bool _disposed;

    public EditThumbnailLeaseBox(Func<TLease, Bitmap?> bitmapAccessor, Action notifyChanged)
    {
        _bitmapAccessor = bitmapAccessor ?? throw new ArgumentNullException(nameof(bitmapAccessor));
        _notifyChanged = notifyChanged ?? throw new ArgumentNullException(nameof(notifyChanged));
    }

    public TLease? CurrentLease => _current;

    public Bitmap? Bitmap
    {
        get
        {
            TLease? lease = _current;
            if (lease == null)
                return null;
            try
            {
                return _bitmapAccessor(lease);
            }
            catch (ObjectDisposedException)
            {
                return null;
            }
        }
    }

    public bool HasBitmap => Bitmap != null;

    /// <summary>
    /// 用新租约替换当前租约：先切换引用并触发通知让 UI 立即解绑旧位图，再安全 Dispose 旧租约。
    /// </summary>
    public void Replace(TLease? next)
    {
        if (_disposed)
        {
            next?.Dispose();
            return;
        }

        if (ReferenceEquals(_current, next))
            return;

        TLease? previous = _current;
        _current = next;
        try
        {
            _notifyChanged();
        }
        finally
        {
            previous?.Dispose();
        }
    }

    public void Clear() => Replace(null);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        TLease? previous = _current;
        _current = null;
        try
        {
            _notifyChanged();
        }
        finally
        {
            previous?.Dispose();
        }
    }
}
