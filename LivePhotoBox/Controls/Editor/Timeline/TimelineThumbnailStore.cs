using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LivePhotoBox.Media;

namespace LivePhotoBox.Controls.Editor.Timeline;

/// <summary>
/// Owns bounded LRU caches for external image thumbnails, 4-bucket external video thumbnails,
/// waveform spectrum sampling, aspect-fill crop geometry, and <see cref="FormattedText"/> caches.
/// Exposes <see cref="TryGetExternalImageThumb"/> so the Stage Hover Loupe shares the same decoded bitmaps.
/// </summary>
internal sealed class TimelineThumbnailStore : IDisposable
{
    private const int MaxExternalImageThumbs = 48;
    private const int ExternalVideoBucketCount = 4;
    private const int MaxTextCacheEntries = 256;

    private readonly Func<bool> _isAttached;
    private readonly Action _invalidateVisual;

    private readonly Dictionary<(string Text, bool IsDark, Color BrushColor), FormattedText> _rulerTextCache = new();
    private readonly Dictionary<(string Text, bool IsDark, Color BrushColor), FormattedText> _badgeTextCache = new();

    private readonly Dictionary<string, Bitmap?> _externalImageThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _externalImageLastUsedEpoch = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _externalImageThumbLru = new();
    private string? _lastSharedExternalLookupKey;
    private int _renderPassEpoch;

    private readonly Dictionary<(string Path, int Bucket), WriteableBitmap?> _externalVideoThumbCache = new();
    private readonly HashSet<(string Path, int Bucket)> _externalVideoThumbPending = new();
    private int _externalCacheGeneration;
    private bool _disposed;

    public TimelineThumbnailStore(Func<bool> isAttached, Action invalidateVisual)
    {
        _isAttached = isAttached ?? throw new ArgumentNullException(nameof(isAttached));
        _invalidateVisual = invalidateVisual ?? throw new ArgumentNullException(nameof(invalidateVisual));
    }

    public void AdvanceRenderPass()
    {
        _renderPassEpoch++;
    }

    /// <summary>
    /// Returns a cached external image thumbnail if decoded, or schedules bounded off-thread decoding
    /// without blocking Render(). Also safely shared with Stage Hover Loupe.
    /// </summary>
    public Bitmap? TryGetExternalImageThumb(string? path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path))
            return null;

        string cacheKey = path.ToLowerInvariant();
        _lastSharedExternalLookupKey = cacheKey;
        if (_externalImageThumbCache.TryGetValue(cacheKey, out var cached))
        {
            _externalImageLastUsedEpoch[cacheKey] = _renderPassEpoch;
            return cached;
        }

        // Zero synchronous disk I/O or decoding on UI thread; schedule bounded async decode off-thread.
        _externalImageThumbCache[cacheKey] = null;
        _externalImageLastUsedEpoch[cacheKey] = _renderPassEpoch;
        int expectedGen = _externalCacheGeneration;
        string capturedPath = path;
        string capturedKey = cacheKey;
        _ = Task.Run(async () =>
        {
            try
            {
                var decoded = await MediaImageDecoder.DecodeAsync(capturedPath, 180, default).ConfigureAwait(false);
                if (decoded != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed || expectedGen != _externalCacheGeneration || !_isAttached())
                        {
                            decoded.Bitmap.Dispose();
                            return;
                        }

                        if (_externalImageThumbCache.TryGetValue(capturedKey, out var existing))
                            existing?.Dispose();
                        _externalImageThumbCache[capturedKey] = decoded.Bitmap;
                        _externalImageThumbLru.Remove(capturedKey);
                        _externalImageThumbLru.AddFirst(capturedKey);

                        // Evict only entries NOT drawn in the latest render pass and NOT pinned by latest lookup.
                        if (_externalImageThumbLru.Count > MaxExternalImageThumbs)
                        {
                            var node = _externalImageThumbLru.Last;
                            while (node != null && _externalImageThumbLru.Count > MaxExternalImageThumbs)
                            {
                                var prev = node.Previous;
                                string oldKey = node.Value;
                                bool usedInLatestPass = _externalImageLastUsedEpoch.TryGetValue(oldKey, out int ep) && ep == _renderPassEpoch;
                                bool pinnedBySharedLookup = string.Equals(oldKey, _lastSharedExternalLookupKey, StringComparison.Ordinal);
                                if (!usedInLatestPass && !pinnedBySharedLookup && !string.Equals(oldKey, capturedKey, StringComparison.Ordinal))
                                {
                                    _externalImageThumbLru.Remove(node);
                                    _externalImageLastUsedEpoch.Remove(oldKey);
                                    if (_externalImageThumbCache.Remove(oldKey, out var oldBmp))
                                        oldBmp?.Dispose();
                                }
                                node = prev;
                            }
                        }
                        _invalidateVisual();
                    });
                }
            }
            catch
            {
                // Keep null placeholder entry to avoid hot retry loops for corrupt/missing files.
            }
        });
        return null;
    }

    public Bitmap? TryGetOrRequestExternalVideoThumb(string? assetPath, long srcUs, long sourceDurationUs)
    {
        if (_disposed || string.IsNullOrWhiteSpace(assetPath))
            return null;

        long total = Math.Max(1L, sourceDurationUs);
        int bucket = Math.Clamp(
            (int)((double)Math.Clamp(srcUs, 0L, total) / total * ExternalVideoBucketCount),
            0,
            ExternalVideoBucketCount - 1);
        string normPath = assetPath.ToLowerInvariant();
        var key = (normPath, bucket);

        if (_externalVideoThumbCache.TryGetValue(key, out var cached))
            return cached;

        if (_externalVideoThumbPending.Add(key))
        {
            int expectedGen = _externalCacheGeneration;
            long sampleUs = (long)Math.Round((bucket + 0.5) / ExternalVideoBucketCount * total);
            string capturedPath = assetPath;
            _ = Task.Run(() =>
            {
                ExtractedBgraFrame? frame = null;
                try
                {
                    if (File.Exists(capturedPath))
                    {
                        frame = NativeVideoFrameExtractor.TryExtractFrameBgra32(
                            capturedPath, sampleUs, -1, maxDimension: 240, exactSeek: false);
                    }
                }
                catch
                {
                }

                Dispatcher.UIThread.Post(() =>
                {
                    _externalVideoThumbPending.Remove(key);
                    if (_disposed || expectedGen != _externalCacheGeneration || !_isAttached())
                    {
                        frame?.Bitmap.Dispose();
                        return;
                    }
                    if (_externalVideoThumbCache.TryGetValue(key, out var old))
                        old?.Dispose();
                    _externalVideoThumbCache[key] = frame?.Bitmap;
                    _invalidateVisual();
                });
            });
        }

        // Fall back to any cached bucket for the same video while this bucket decodes.
        for (int b = 0; b < ExternalVideoBucketCount; b++)
        {
            if (_externalVideoThumbCache.TryGetValue((normPath, b), out var fallback) && fallback != null)
                return fallback;
        }
        return null;
    }

    public FormattedText GetOrCreateRulerText(string text, bool isDark, IBrush brush)
    {
        var key = (text, isDark, BrushColorKey(brush));
        if (!_rulerTextCache.TryGetValue(key, out var ft))
        {
            ft = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                TimelinePalette.UiTypeface,
                LpbTypography.Micro,
                brush);
            if (_rulerTextCache.Count > MaxTextCacheEntries)
                _rulerTextCache.Clear();
            _rulerTextCache[key] = ft;
        }
        return ft;
    }

    public FormattedText GetOrCreateBadgeText(string text, bool isDark, IBrush brush)
    {
        var key = (text, isDark, BrushColorKey(brush));
        if (!_badgeTextCache.TryGetValue(key, out var ft))
        {
            ft = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                TimelinePalette.UiSemiBoldTypeface,
                LpbTypography.Micro,
                brush);
            if (_badgeTextCache.Count > MaxTextCacheEntries)
                _badgeTextCache.Clear();
            _badgeTextCache[key] = ft;
        }
        return ft;
    }

    public void ClearTextCaches()
    {
        _rulerTextCache.Clear();
        _badgeTextCache.Clear();
    }

    public void Clear()
    {
        _externalCacheGeneration++;
        _lastSharedExternalLookupKey = null;

        foreach (var kv in _externalImageThumbCache)
            kv.Value?.Dispose();
        _externalImageThumbCache.Clear();
        _externalImageLastUsedEpoch.Clear();
        _externalImageThumbLru.Clear();

        foreach (var kv in _externalVideoThumbCache)
            kv.Value?.Dispose();
        _externalVideoThumbCache.Clear();
        _externalVideoThumbPending.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Clear();
        ClearTextCaches();
    }

    public static double SampleSpectrumPeak(IReadOnlyList<float> peaks, double u0, double u1)
    {
        int n = peaks.Count;
        if (n <= 0) return 0.0;
        if (n == 1) return Math.Clamp(peaks[0], 0.0f, 1.0f);

        double f0 = Math.Clamp(u0, 0.0, 1.0) * (n - 1);
        double f1 = Math.Clamp(u1, 0.0, 1.0) * (n - 1);
        int i0 = (int)Math.Floor(f0);
        int i1 = (int)Math.Floor(f1);
        if (i1 > i0)
        {
            float maxVal = 0f;
            int end = Math.Min(n - 1, i1);
            for (int i = Math.Max(0, i0); i <= end; i++)
            {
                if (peaks[i] > maxVal)
                    maxVal = peaks[i];
            }
            return Math.Clamp(maxVal, 0.0f, 1.0f);
        }

        double fm = (f0 + f1) * 0.5;
        int lo = Math.Clamp((int)Math.Floor(fm), 0, n - 1);
        int hi = Math.Min(n - 1, lo + 1);
        double t = fm - lo;
        return Math.Clamp(peaks[lo] * (1.0 - t) + peaks[hi] * t, 0.0, 1.0);
    }

    public static Rect ComputeAspectFillSourceRect(Bitmap bmp, double destW, double destH)
    {
        double sw = bmp.PixelSize.Width;
        double sh = bmp.PixelSize.Height;
        if (sw <= 0 || sh <= 0 || destW <= 0 || destH <= 0)
            return new Rect(0, 0, sw, sh);

        double srcAspect = sw / sh;
        double dstAspect = destW / destH;
        if (srcAspect > dstAspect)
        {
            double cropW = sh * dstAspect;
            return new Rect((sw - cropW) * 0.5, 0, cropW, sh);
        }
        double cropH = sw / dstAspect;
        return new Rect(0, (sh - cropH) * 0.5, sw, cropH);
    }

    private static Color BrushColorKey(IBrush brush) =>
        brush is ISolidColorBrush sb ? sb.Color : default;
}
