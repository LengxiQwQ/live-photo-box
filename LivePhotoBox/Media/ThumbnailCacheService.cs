using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;

namespace LivePhotoBox.Media;

public sealed record ThumbnailCacheStats(
    int ActiveCount,
    int UnpinnedCount,
    long ActiveBytes,
    long UnpinnedBytes,
    long BudgetBytes,
    long HitCount,
    long MissCount,
    long SingleFlightCoalescedCount,
    long EvictionCount,
    long DisposedBitmapCount,
    int CurrentGeneration,
    int StaticConcurrency,
    int VideoConcurrency)
{
    public long TotalBytes => ActiveBytes + UnpinnedBytes;
}

/// <summary>
/// Byte-bounded, reference-counted thumbnail and preview bitmap cache.
/// - Active (RefCount > 0) entries are pinned and immune to eviction.
/// - Unpinned (RefCount == 0) entries reside in an LRU queue and are deterministically Disposed
///   when TotalBytes exceeds BudgetBytes.
/// - Composite key: (NormalizedPath, LastWriteTimeUtc, FileSize, BucketPx).
/// - Single-Flight deduplication shares one decode task across concurrent callers without
///   allowing one caller's cancellation to abort another caller's request.
/// - Separate concurrency limiters: static images min(4, max(2, CPU/2)), video first frames = 2.
/// - Generation token cancels queued work on folder switch / file close.
/// </summary>
public sealed class ThumbnailCacheService : IDisposable
{
    public const long DefaultBudgetBytes = 160L * 1024 * 1024; // 160 MB (within 128-192 MB target)

    public static ThumbnailCacheService Instance { get; } = new(DefaultBudgetBytes);

    internal sealed class CacheEntry
    {
        public ThumbnailCacheKey Key { get; }
        public Bitmap Bitmap { get; }
        public int PixelWidth { get; }
        public int PixelHeight { get; }
        public long EstimatedBytes { get; }
        public string DecodeBackend { get; }

        public int RefCount;
        public bool IsDetached;
        public bool IsBitmapDisposed;
        public LinkedListNode<CacheEntry>? UnpinnedNode;

        public CacheEntry(ThumbnailCacheKey key, DecodedBitmapResult decoded)
        {
            Key = key;
            Bitmap = decoded.Bitmap;
            PixelWidth = decoded.PixelWidth;
            PixelHeight = decoded.PixelHeight;
            EstimatedBytes = Math.Max(1024L, (long)decoded.PixelWidth * decoded.PixelHeight * 4L);
            DecodeBackend = decoded.Backend;
        }
    }

    private sealed class InFlightRequest
    {
        public Task<CacheEntry?> Task { get; set; } = System.Threading.Tasks.Task.FromResult<CacheEntry?>(null);
        public int Generation { get; }
        public CancellationTokenSource DecodeCts { get; }
        public int ActiveWaiters;
        public bool Completed;
        public CacheEntry? CompletedEntry;

        public InFlightRequest(int generation, CancellationTokenSource decodeCts)
        {
            Generation = generation;
            DecodeCts = decodeCts;
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<ThumbnailCacheKey, CacheEntry> _entries = new();
    private readonly LinkedList<CacheEntry> _unpinnedLru = new();
    private readonly Dictionary<ThumbnailCacheKey, InFlightRequest> _inflight = new();
    private readonly ConcurrentDictionary<ThumbnailCacheKey, int> _failedAtGeneration = new();

    private volatile SemaphoreSlim _staticLimiter;
    private readonly SemaphoreSlim _heifLimiter = new(1, 1);
    private readonly SemaphoreSlim _videoLimiter;
    private volatile int _staticConcurrency;
    private readonly int _videoConcurrency;

    private CancellationTokenSource _generationCts = new();
    private int _currentGeneration = 1;
    private long _budgetBytes;
    private long _activeBytes;
    private long _unpinnedBytes;
    private int _activeCount;
    private long _hitCount;
    private long _missCount;
    private long _singleFlightCoalescedCount;
    private long _evictionCount;
    private long _disposedBitmapCount;
    private bool _disposed;

    public ThumbnailCacheService(
        long budgetBytes = DefaultBudgetBytes,
        int? staticConcurrency = null,
        int videoConcurrency = 2)
    {
        _budgetBytes = Math.Max(16L * 1024 * 1024, budgetBytes);
        int defaultStatic = LivePhotoBox.Services.AppSettingsService.GetValue(
            "HeicConcurrency",
            Math.Clamp(Environment.ProcessorCount / 2, 2, 8));
        _staticConcurrency = Math.Clamp(staticConcurrency ?? defaultStatic, 1, 64);
        _videoConcurrency = Math.Clamp(videoConcurrency, 1, 4);
        _staticLimiter = new SemaphoreSlim(_staticConcurrency, _staticConcurrency);
        _videoLimiter = new SemaphoreSlim(_videoConcurrency, _videoConcurrency);
    }

    public void SetStaticConcurrency(int concurrency)
    {
        int clamped = Math.Clamp(concurrency, 1, 64);
        lock (_lock)
        {
            if (_disposed || _staticConcurrency == clamped)
                return;
            _staticConcurrency = clamped;
            // Replace reference without disposing in-flight semaphore so active waiters release cleanly.
            _staticLimiter = new SemaphoreSlim(clamped, clamped);
        }
    }

    public int CurrentGeneration => Volatile.Read(ref _currentGeneration);

    public long BudgetBytes
    {
        get => Interlocked.Read(ref _budgetBytes);
        set
        {
            Interlocked.Exchange(ref _budgetBytes, Math.Max(16L * 1024 * 1024, value));
            List<Bitmap> toDispose;
            lock (_lock)
            {
                toDispose = TrimUnpinnedLocked();
            }
            DisposeBitmaps(toDispose);
        }
    }

    /// <summary>
    /// Increments the active generation and cancels all queued/unstarted decode operations
    /// from earlier generations (e.g. when switching folders or closing a session).
    /// Existing pinned BitmapLeases remain valid until disposed by their holders.
    /// </summary>
    public int AdvanceGeneration()
    {
        CancellationTokenSource oldCts;
        int nextGen;
        lock (_lock)
        {
            if (_disposed) return _currentGeneration;
            nextGen = Interlocked.Increment(ref _currentGeneration);
            oldCts = _generationCts;
            _generationCts = new CancellationTokenSource();
            _failedAtGeneration.Clear();
        }

        try { oldCts.Cancel(); } catch { }
        oldCts.Dispose();
        return nextGen;
    }

    /// <summary>
    /// Synchronous cache lookup. If present, pins the entry and returns a new BitmapLease.
    /// </summary>
    public BitmapLease? TryAcquireCached(string filePath, int bucketPx)
    {
        if (!ThumbnailCacheKey.TryCreate(filePath, bucketPx, out ThumbnailCacheKey key))
            return null;

        lock (_lock)
        {
            if (_disposed) return null;
            if (_entries.TryGetValue(key, out CacheEntry? entry) && !entry.IsBitmapDisposed)
            {
                PinEntryLocked(entry);
                _hitCount++;
                return new BitmapLease(this, entry);
            }
        }

        return null;
    }

    /// <summary>
    /// Acquires a reference-counted BitmapLease for the given file and resolution bucket.
    /// Coalesces concurrent requests for the same composite key via Single-Flight.
    /// </summary>
    public async Task<BitmapLease?> AcquireAsync(
        string filePath,
        int bucketPx,
        CancellationToken ct = default,
        int? expectedGeneration = null)
    {
        if (ct.IsCancellationRequested)
            return null;

        if (!ThumbnailCacheKey.TryCreate(filePath, bucketPx, out ThumbnailCacheKey key))
            return null;

        InFlightRequest? inflight;
        int activeGen;
        CancellationToken genToken;

        lock (_lock)
        {
            if (_disposed) return null;

            activeGen = _currentGeneration;
            if (expectedGeneration.HasValue && expectedGeneration.Value != activeGen)
                return null;

            if (_entries.TryGetValue(key, out CacheEntry? existing) && !existing.IsBitmapDisposed)
            {
                PinEntryLocked(existing);
                _hitCount++;
                return new BitmapLease(this, existing);
            }

            if (_failedAtGeneration.TryGetValue(key, out int failedGen) && failedGen == activeGen)
            {
                return null;
            }

            if (_inflight.TryGetValue(key, out inflight) && inflight.Generation == activeGen && !inflight.Completed)
            {
                _singleFlightCoalescedCount++;
                inflight.ActiveWaiters++;
            }
            else
            {
                _missCount++;
                genToken = _generationCts.Token;
                var decodeCts = CancellationTokenSource.CreateLinkedTokenSource(genToken);
                inflight = new InFlightRequest(activeGen, decodeCts) { ActiveWaiters = 1 };
                _inflight[key] = inflight;
                inflight.Task = DecodeAndStoreAsync(key, activeGen, inflight);
            }
        }

        bool callerCancelled = false;
        try
        {
            await inflight.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            callerCancelled = true;
        }
        catch
        {
            callerCancelled = true;
        }

        List<Bitmap>? toDispose = null;
        BitmapLease? lease = null;
        bool cancelOrphanedDecode = false;

        lock (_lock)
        {
            if (!inflight.Completed)
            {
                // Caller cancelled before decode completed; unregister so decode won't reserve a ref for us.
                inflight.ActiveWaiters = Math.Max(0, inflight.ActiveWaiters - 1);
                if (inflight.ActiveWaiters == 0)
                {
                    cancelOrphanedDecode = true;
                    // Immediately remove from _inflight so a fresh caller arriving before native decode unwinds
                    // starts a clean request instead of coalescing onto an about-to-cancel one.
                    if (_inflight.TryGetValue(key, out var current) && ReferenceEquals(current, inflight))
                        _inflight.Remove(key);
                }
            }
            else if (inflight.CompletedEntry is { } completedEntry)
            {
                // Decode already pinned one ref for this waiter under _lock.
                bool valid = !callerCancelled &&
                             !ct.IsCancellationRequested &&
                             !_disposed &&
                             !completedEntry.IsBitmapDisposed &&
                             (!expectedGeneration.HasValue || expectedGeneration.Value == _currentGeneration);

                if (valid)
                {
                    lease = new BitmapLease(this, completedEntry);
                }
                else
                {
                    toDispose = ReleaseEntryLocked(completedEntry);
                }
            }
        }

        if (cancelOrphanedDecode)
        {
            try { inflight.DecodeCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        if (toDispose != null)
            DisposeBitmaps(toDispose);

        return lease;
    }

    /// <summary>
    /// Fire-and-forget warm prefetch into the Unpinned LRU without pinning.
    /// </summary>
    public void Prefetch(string filePath, int bucketPx, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || ct.IsCancellationRequested)
            return;

        int gen = CurrentGeneration;
        _ = Task.Run(async () =>
        {
            using BitmapLease? lease = await AcquireAsync(filePath, bucketPx, ct, gen).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    /// <summary>
    /// Evicts all Unpinned entries immediately and detaches any currently Pinned entries so they
    /// dispose deterministically the moment their last BitmapLease is disposed.
    /// </summary>
    public void Clear()
    {
        AdvanceGeneration();

        List<Bitmap> toDispose = [];
        lock (_lock)
        {
            foreach (CacheEntry entry in _entries.Values)
            {
                entry.IsDetached = true;
                if (entry.UnpinnedNode != null)
                {
                    _unpinnedLru.Remove(entry.UnpinnedNode);
                    entry.UnpinnedNode = null;
                    _unpinnedBytes -= entry.EstimatedBytes;
                }

                if (entry.RefCount == 0 && !entry.IsBitmapDisposed)
                {
                    entry.IsBitmapDisposed = true;
                    _disposedBitmapCount++;
                    toDispose.Add(entry.Bitmap);
                }
            }

            _entries.Clear();
            _unpinnedLru.Clear();
            _unpinnedBytes = 0;
            _failedAtGeneration.Clear();
        }

        DisposeBitmaps(toDispose);
    }

    /// <summary>
    /// Trims Unpinned LRU entries down to the specified target byte ceiling.
    /// </summary>
    public void TrimToBytes(long targetBytes)
    {
        List<Bitmap> toDispose;
        lock (_lock)
        {
            toDispose = TrimUnpinnedLocked(Math.Max(0L, targetBytes));
        }
        DisposeBitmaps(toDispose);
    }

    public ThumbnailCacheStats GetStats()
    {
        lock (_lock)
        {
            return new ThumbnailCacheStats(
                ActiveCount: _activeCount,
                UnpinnedCount: _unpinnedLru.Count,
                ActiveBytes: _activeBytes,
                UnpinnedBytes: _unpinnedBytes,
                BudgetBytes: Interlocked.Read(ref _budgetBytes),
                HitCount: _hitCount,
                MissCount: _missCount,
                SingleFlightCoalescedCount: _singleFlightCoalescedCount,
                EvictionCount: _evictionCount,
                DisposedBitmapCount: _disposedBitmapCount,
                CurrentGeneration: _currentGeneration,
                StaticConcurrency: _staticConcurrency,
                VideoConcurrency: _videoConcurrency);
        }
    }

    internal BitmapLease? TryRetainFromEntry(CacheEntry entry)
    {
        lock (_lock)
        {
            if (_disposed || entry.IsBitmapDisposed)
                return null;

            PinEntryLocked(entry);
            return new BitmapLease(this, entry);
        }
    }

    internal void ReleaseEntry(CacheEntry entry)
    {
        List<Bitmap>? toDispose;
        lock (_lock)
        {
            toDispose = ReleaseEntryLocked(entry);
        }

        if (toDispose != null)
            DisposeBitmaps(toDispose);
    }

    private List<Bitmap>? ReleaseEntryLocked(CacheEntry entry)
    {
        if (entry.RefCount <= 0)
            return null;

        entry.RefCount--;
        if (entry.RefCount > 0)
            return null;

        // Transition Active -> Unpinned (or immediate Dispose if detached / service disposed)
        _activeCount--;
        _activeBytes -= entry.EstimatedBytes;

        if (_disposed || entry.IsDetached)
        {
            if (!entry.IsBitmapDisposed)
            {
                entry.IsBitmapDisposed = true;
                _disposedBitmapCount++;
                return [entry.Bitmap];
            }
            return null;
        }

        entry.UnpinnedNode = _unpinnedLru.AddFirst(entry);
        _unpinnedBytes += entry.EstimatedBytes;
        return TrimUnpinnedLocked();
    }

    private static readonly int[] DescendingPyramidBuckets =
    [
        ThumbnailBuckets.PreviewUltra,
        ThumbnailBuckets.PreviewLarge,
        ThumbnailBuckets.PreviewMedium,
        ThumbnailBuckets.GridThumb,
        ThumbnailBuckets.ListThumb
    ];

    private CacheEntry? TryPinLargerCachedEntry(ThumbnailCacheKey targetKey)
    {
        lock (_lock)
        {
            if (_disposed) return null;
            foreach (int largerBucket in DescendingPyramidBuckets)
            {
                if (largerBucket <= targetKey.BucketPx)
                    continue;
                var candidateKey = new ThumbnailCacheKey(
                    targetKey.NormalizedPath,
                    targetKey.LastWriteTimeUtcTicks,
                    targetKey.FileSize,
                    largerBucket);
                if (_entries.TryGetValue(candidateKey, out CacheEntry? existing) && !existing.IsBitmapDisposed)
                {
                    // Avoid cross-thread WriteableBitmap.Lock() race when the larger bitmap is actively displayed on UI/RenderThread.
                    if (existing.Bitmap is WriteableBitmap && existing.RefCount > 0)
                        continue;

                    PinEntryLocked(existing);
                    _singleFlightCoalescedCount++;
                    return existing;
                }
            }
            return null;
        }
    }

    private Task<CacheEntry?>? TryFindLargerInFlightTask(ThumbnailCacheKey targetKey, int requestGeneration)
    {
        lock (_lock)
        {
            if (_disposed) return null;
            foreach (int largerBucket in DescendingPyramidBuckets)
            {
                if (largerBucket <= targetKey.BucketPx)
                    continue;
                var candidateKey = new ThumbnailCacheKey(
                    targetKey.NormalizedPath,
                    targetKey.LastWriteTimeUtcTicks,
                    targetKey.FileSize,
                    largerBucket);
                if (_inflight.TryGetValue(candidateKey, out InFlightRequest? req) &&
                    req.Generation == requestGeneration &&
                    !req.Completed)
                {
                    return req.Task;
                }
            }
            return null;
        }
    }

    private static DecodedBitmapResult DownsampleFromLargerEntry(CacheEntry larger, int targetBucketPx) =>
        MediaImageDecoder.DownsampleCachedBitmap(
            larger.Bitmap,
            larger.PixelWidth,
            larger.PixelHeight,
            larger.DecodeBackend,
            targetBucketPx);

    private async Task<CacheEntry?> DecodeAndStoreAsync(
        ThumbnailCacheKey key,
        int requestGeneration,
        InFlightRequest inflight)
    {
        CancellationTokenSource decodeCts = inflight.DecodeCts;
        bool isVideo = MediaFileClassifier.IsVideoFile(key.NormalizedPath);
        bool isHeif = !isVideo && MediaFileClassifier.IsHeifLikeFile(key.NormalizedPath);
        SemaphoreSlim limiter = isVideo ? _videoLimiter : _staticLimiter;
        bool acquired = false;
        bool acquiredHeif = false;
        DecodedBitmapResult? decoded = null;
        List<Bitmap>? toDispose = null;

        try
        {
            // Mipmap Pyramid Downsample Reuse: if a larger bucket (e.g. 1920px stage cover) is already cached
            // or currently decoding, derive the smaller thumbnail (e.g. 256px inspector slot) in ~1ms in RAM
            // instead of decoding a 50MP HEIC file twice through Libheif.
            if (!isVideo)
            {
                CacheEntry? largerPinned = TryPinLargerCachedEntry(key);
                if (largerPinned == null)
                {
                    Task<CacheEntry?>? largerTask = TryFindLargerInFlightTask(key, requestGeneration);
                    if (largerTask != null)
                    {
                        try
                        {
                            await largerTask.WaitAsync(decodeCts.Token).ConfigureAwait(false);
                            largerPinned = TryPinLargerCachedEntry(key);
                        }
                        catch (OperationCanceledException) when (decodeCts.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                        }
                    }
                }

                if (largerPinned != null)
                {
                    try
                    {
                        decoded = await Task.Run(
                            () => DownsampleFromLargerEntry(largerPinned, key.BucketPx),
                            decodeCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (decodeCts.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        decoded = null;
                    }
                    finally
                    {
                        ReleaseEntry(largerPinned);
                    }
                }
            }

            if (decoded == null)
            {
                // Serialize Libheif asynchronously BEFORE acquiring _staticLimiter so HEIC decodes never starve JPG/PNG slots.
                if (isHeif)
                {
                    await _heifLimiter.WaitAsync(decodeCts.Token).ConfigureAwait(false);
                    acquiredHeif = true;
                }

                await limiter.WaitAsync(decodeCts.Token).ConfigureAwait(false);
                acquired = true;
                decodeCts.Token.ThrowIfCancellationRequested();

                decoded = await Task.Run(
                    () => MediaImageDecoder.DecodeAsync(key.NormalizedPath, key.BucketPx, decodeCts.Token),
                    decodeCts.Token).ConfigureAwait(false);
            }

            if (decoded == null)
            {
                _failedAtGeneration[key] = requestGeneration;
                return null;
            }

            CacheEntry? finalEntry = null;

            lock (_lock)
            {
                if (_disposed || requestGeneration != _currentGeneration)
                {
                    // Stale generation result: do not pollute cache, dispose immediately.
                    toDispose = [decoded.Bitmap];
                    _disposedBitmapCount++;
                    decoded = null;
                    inflight.Completed = true;
                    inflight.CompletedEntry = null;
                    return null;
                }

                if (_entries.TryGetValue(key, out CacheEntry? alreadyStored) && !alreadyStored.IsBitmapDisposed)
                {
                    toDispose = [decoded.Bitmap];
                    _disposedBitmapCount++;
                    decoded = null;
                    finalEntry = alreadyStored;
                }
                else
                {
                    finalEntry = new CacheEntry(key, decoded);
                    decoded = null; // Ownership transferred to CacheEntry
                    _entries[key] = finalEntry;
                }

                // Atomically reserve pins for all active waiters so eviction cannot race with continuations.
                int waiters = inflight.ActiveWaiters;
                if (waiters > 0)
                {
                    for (int i = 0; i < waiters; i++)
                        PinEntryLocked(finalEntry);
                }
                else if (finalEntry.RefCount == 0 && finalEntry.UnpinnedNode == null)
                {
                    finalEntry.UnpinnedNode = _unpinnedLru.AddFirst(finalEntry);
                    _unpinnedBytes += finalEntry.EstimatedBytes;
                }

                inflight.Completed = true;
                inflight.CompletedEntry = finalEntry;

                List<Bitmap> evicted = TrimUnpinnedLocked(protectEntry: finalEntry);
                if (evicted.Count > 0)
                {
                    toDispose ??= [];
                    toDispose.AddRange(evicted);
                }
            }

            return finalEntry;
        }
        catch (OperationCanceledException)
        {
            decoded?.Bitmap.Dispose();
            return null;
        }
        catch
        {
            decoded?.Bitmap.Dispose();
            _failedAtGeneration[key] = requestGeneration;
            return null;
        }
        finally
        {
            if (acquired)
                limiter.Release();
            if (acquiredHeif)
                _heifLimiter.Release();

            lock (_lock)
            {
                inflight.Completed = true;
                if (_inflight.TryGetValue(key, out InFlightRequest? current) && ReferenceEquals(current, inflight))
                {
                    _inflight.Remove(key);
                }
            }

            if (toDispose != null)
                DisposeBitmaps(toDispose);

            try { decodeCts.Dispose(); } catch { }
        }
    }

    private void PinEntryLocked(CacheEntry entry)
    {
        if (entry.RefCount == 0)
        {
            if (entry.UnpinnedNode != null)
            {
                _unpinnedLru.Remove(entry.UnpinnedNode);
                entry.UnpinnedNode = null;
                _unpinnedBytes -= entry.EstimatedBytes;
            }

            _activeCount++;
            _activeBytes += entry.EstimatedBytes;
        }

        entry.RefCount++;
    }

    private List<Bitmap> TrimUnpinnedLocked(long? customCeilingBytes = null, CacheEntry? protectEntry = null)
    {
        long ceiling = customCeilingBytes ?? Interlocked.Read(ref _budgetBytes);
        List<Bitmap> toDispose = [];

        while ((_activeBytes + _unpinnedBytes) > ceiling && _unpinnedLru.Last != null)
        {
            LinkedListNode<CacheEntry>? candidateNode = _unpinnedLru.Last;
            if (ReferenceEquals(candidateNode.Value, protectEntry))
            {
                candidateNode = candidateNode.Previous;
                if (candidateNode == null)
                    break;
            }

            CacheEntry victim = candidateNode.Value;
            _unpinnedLru.Remove(candidateNode);
            victim.UnpinnedNode = null;
            _unpinnedBytes -= victim.EstimatedBytes;

            if (_entries.TryGetValue(victim.Key, out CacheEntry? current) && ReferenceEquals(current, victim))
            {
                _entries.Remove(victim.Key);
            }

            victim.IsDetached = true;
            if (victim.RefCount == 0 && !victim.IsBitmapDisposed)
            {
                victim.IsBitmapDisposed = true;
                _evictionCount++;
                _disposedBitmapCount++;
                toDispose.Add(victim.Bitmap);
            }
        }

        return toDispose;
    }

    private static void DisposeBitmaps(List<Bitmap> bitmaps)
    {
        foreach (Bitmap bmp in bitmaps)
        {
            try { bmp.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource ctsToDispose;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ctsToDispose = _generationCts;
        }

        try { ctsToDispose.Cancel(); } catch { }
        ctsToDispose.Dispose();
        Clear();
        // Do not dispose SemaphoreSlims while in-flight decodes may still execute Release() in finally.
    }
}
