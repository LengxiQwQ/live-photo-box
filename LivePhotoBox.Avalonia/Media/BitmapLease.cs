using System;
using System.Threading;
using Avalonia.Media.Imaging;

namespace LivePhotoBox.Avalonia.Media;

/// <summary>
/// Reference-counted lease over a cached Avalonia Bitmap.
/// While at least one BitmapLease is live, the underlying Bitmap is pinned in the Active region
/// and will NEVER be evicted or disposed by the LRU cache. Disposing the lease decrements the
/// reference count; when it reaches zero, the entry moves to the evictable Unpinned LRU queue
/// (or is immediately disposed if the entry was already detached).
/// </summary>
public sealed class BitmapLease : IDisposable
{
    private readonly ThumbnailCacheService _owner;
    private readonly ThumbnailCacheService.CacheEntry _entry;
    private int _disposed;

    internal BitmapLease(ThumbnailCacheService owner, ThumbnailCacheService.CacheEntry entry)
    {
        _owner = owner;
        _entry = entry;
    }

    public ThumbnailCacheKey Key => _entry.Key;
    public int PixelWidth => _entry.PixelWidth;
    public int PixelHeight => _entry.PixelHeight;
    public long EstimatedBytes => _entry.EstimatedBytes;
    public string DecodeBackend => _entry.DecodeBackend;
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>
    /// Returns the pinned Avalonia Bitmap. Throws ObjectDisposedException if this lease was disposed.
    /// </summary>
    public Bitmap Bitmap
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _entry.Bitmap;
        }
    }

    /// <summary>
    /// Creates an additional independent lease pinning the same underlying Bitmap.
    /// Returns null if this lease has already been disposed.
    /// </summary>
    public BitmapLease? TryRetain()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return null;

        return _owner.TryRetainFromEntry(_entry);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _owner.ReleaseEntry(_entry);
        }
    }
}
