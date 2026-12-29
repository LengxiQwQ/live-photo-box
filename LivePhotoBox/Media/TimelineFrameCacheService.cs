using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using LivePhotoBox.Models;

namespace LivePhotoBox.Media;

public sealed record TimelineCacheStats(
    int FilmstripEntryCount,
    long FilmstripBytes,
    long FilmstripBudgetBytes,
    int ActiveGeneration,
    int WaveformBucketCount);

/// <summary>
/// 轻量纯粹的底部胶片条缩略图（240px，D3D11VA 硬解加速）与纯 Libav 音频频谱缓存服务。
/// 中央主舞台视频播放/暂停/逐帧/拖拽已 100% 统一由原生 D3D11VideoControl + GOP 环形帧池承担，
/// 本服务不再维护任何冗余 CPU 舞台预览解码栈。
/// </summary>
public sealed class TimelineFrameCacheService : IDisposable
{
    public const int FilmstripMaxDimension = 240;
    public const long DefaultFilmstripBudgetBytes = 44L * 1024 * 1024;

    internal sealed class LruBitmapEntry
    {
        private int _references = 1; // The cache owns the initial reference.
        private int _disposed;

        public int FrameIndex { get; }
        public WriteableBitmap Bitmap { get; }
        public long EstimatedBytes { get; }
        public LinkedListNode<LruBitmapEntry>? LruNode { get; set; }

        public LruBitmapEntry(int frameIndex, WriteableBitmap bitmap)
        {
            FrameIndex = frameIndex;
            Bitmap = bitmap;
            EstimatedBytes = Math.Max(1024L, (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4L);
        }

        // Called with the cache lock held, while the cache still owns a reference.
        public FilmstripBitmapLease? TryAcquire()
        {
            while (true)
            {
                int current = Volatile.Read(ref _references);
                if (current <= 0)
                    return null;
                if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
                    return new FilmstripBitmapLease(this);
            }
        }

        public void Release()
        {
            while (true)
            {
                int current = Volatile.Read(ref _references);
                if (current <= 0)
                    return;
                int next = current - 1;
                if (Interlocked.CompareExchange(ref _references, next, current) == current)
                {
                    if (next == 0 && Interlocked.Exchange(ref _disposed, 1) == 0)
                    {
                        try { Bitmap.Dispose(); } catch { }
                    }
                    return;
                }
            }
        }
    }

    internal sealed class FilmstripBitmapLease : IDisposable
    {
        private LruBitmapEntry? _entry;

        internal FilmstripBitmapLease(LruBitmapEntry entry) => _entry = entry;

        public Bitmap Bitmap
        {
            get
            {
                LruBitmapEntry? entry = Volatile.Read(ref _entry);
                if (entry == null)
                    throw new ObjectDisposedException(nameof(FilmstripBitmapLease));
                return entry.Bitmap;
            }
        }

        public void Dispose() => Interlocked.Exchange(ref _entry, null)?.Release();
    }

    private sealed class SessionCtsHolder
    {
        private readonly CancellationTokenSource _cts = new();
        // Starts at 1 for the active session owner; each background task adds +1 before start and releases in finally.
        private int _refCount = 1;
        private int _disposed;

        public CancellationToken Token => _cts.Token;

        public bool TryAddRef()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                    return false;
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                    return true;
            }
        }

        public void CancelAndReleaseOwner()
        {
            try { _cts.Cancel(); } catch { }
            Release();
        }

        public void Release()
        {
            while (true)
            {
                int current = Volatile.Read(ref _refCount);
                if (current <= 0)
                    return;
                int next = current - 1;
                if (Interlocked.CompareExchange(ref _refCount, next, current) == current)
                {
                    if (next == 0 && Interlocked.Exchange(ref _disposed, 1) == 0)
                    {
                        try { _cts.Dispose(); } catch { }
                    }
                    return;
                }
            }
        }
    }

    private readonly object _lock = new();
    private readonly long _filmstripBudgetBytes;

    private readonly Dictionary<int, LruBitmapEntry> _filmstripCache = new();
    private readonly LinkedList<LruBitmapEntry> _filmstripLru = new();
    private long _filmstripBytes;

    private readonly SemaphoreSlim _filmstripSemaphore = new(1, 1);
    private readonly HashSet<int> _filmstripInFlight = new();

    private NativeVideoFrameSession? _filmstripSession;
    private string? _videoPath;
    private long[] _framePtsUs = Array.Empty<long>();
    private bool[] _keyframeFlags = Array.Empty<bool>();
    private int _generation;
    private SessionCtsHolder? _sessionCts;
    private float[] _waveformPeaks = Array.Empty<float>();
    private TimelineWaveformState _waveformState = TimelineWaveformState.None;
    private bool _disposed;

    public TimelineFrameCacheService(long filmstripBudgetBytes = DefaultFilmstripBudgetBytes)
    {
        _filmstripBudgetBytes = Math.Max(8L * 1024 * 1024, filmstripBudgetBytes);
    }

    public event Action? FilmstripUpdated;
    public event Action<IReadOnlyList<float>>? WaveformUpdated;

    public IReadOnlyList<float> AudioWaveformPeaks
    {
        get
        {
            lock (_lock)
                return _waveformPeaks;
        }
    }

    public TimelineWaveformState WaveformState
    {
        get
        {
            lock (_lock)
                return _waveformState;
        }
    }

    public int CurrentGeneration
    {
        get
        {
            lock (_lock)
                return _generation;
        }
    }

    public string? ActiveVideoPath
    {
        get
        {
            lock (_lock)
                return _videoPath;
        }
    }

    /// <summary>
    /// 一步完成常驻 D3D11VA 硬解胶片会话打开、帧时间戳/关键帧索引探测与分级缓存初始化（单次 avformat_open_input）。
    /// </summary>
    public VideoFrameIndexProbeResult? OpenAndBeginVideoSession(string videoPath, bool loadWaveform = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath) || cancellationToken.IsCancellationRequested)
            return null;

        NativeVideoFrameSession? filmSession = NativeVideoFrameSession.TryOpen(videoPath);
        if (filmSession == null || filmSession.Probe.FramePtsUs.Length == 0)
        {
            filmSession?.Dispose();
            return null;
        }

        VideoFrameIndexProbeResult probe = filmSession.Probe;
        var gen = BeginVideoSessionInternal(videoPath, probe.FramePtsUs, probe.KeyframeFlags, filmSession,
            loadWaveform && probe.HasAudio, cancellationToken);
        return gen.HasValue ? probe : null;
    }

    /// <summary>
    /// 绑定新的视频会话：递增代际、取消所有旧预取任务、确定性释放旧位图与旧原生会话。
    /// </summary>
    public int BeginVideoSession(string videoPath, IReadOnlyList<long> framePtsUs, bool loadWaveform = true)
    {
        NativeVideoFrameSession? filmSession = !string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath)
            ? NativeVideoFrameSession.TryOpen(videoPath)
            : null;
        bool[]? keyFlags = filmSession?.Probe.KeyframeFlags;
        return BeginVideoSessionInternal(videoPath, framePtsUs, keyFlags, filmSession, loadWaveform) ?? CurrentGeneration;
    }

    private int? BeginVideoSessionInternal(
        string videoPath,
        IReadOnlyList<long> framePtsUs,
        bool[]? keyframeFlags,
        NativeVideoFrameSession? preOpenedFilmstripSession,
        bool loadWaveform,
        CancellationToken cancellationToken = default)
    {
        SessionCtsHolder? oldCts;
        SessionCtsHolder? warmupCts = null;
        NativeVideoFrameSession? oldFilmSession;
        List<LruBitmapEntry> toRelease;
        int gen;
        long[] ptsCopy = framePtsUs.ToArray();
        bool[] keysCopy = keyframeFlags != null && keyframeFlags.Length == ptsCopy.Length
            ? keyframeFlags.ToArray()
            : new bool[ptsCopy.Length];
        bool shouldWarmup = !string.IsNullOrWhiteSpace(videoPath) && ptsCopy.Length > 0 && File.Exists(videoPath);

        lock (_lock)
        {
            if (_disposed || cancellationToken.IsCancellationRequested)
            {
                preOpenedFilmstripSession?.Dispose();
                return null;
            }

            gen = ++_generation;
            oldCts = _sessionCts;
            var newCts = new SessionCtsHolder();
            _sessionCts = newCts;
            if (shouldWarmup && newCts.TryAddRef())
                warmupCts = newCts;

            oldFilmSession = _filmstripSession;
            _filmstripSession = preOpenedFilmstripSession;

            _videoPath = videoPath;
            _framePtsUs = ptsCopy;
            _keyframeFlags = keysCopy;
            _waveformPeaks = Array.Empty<float>();
            _waveformState = loadWaveform ? TimelineWaveformState.Loading : TimelineWaveformState.NoAudio;
            _filmstripInFlight.Clear();

            toRelease = DrainAllLocked();
        }

        bool warmupStarted = false;
        try
        {
            oldCts?.CancelAndReleaseOwner();
            DisposeSessionInBackground(oldFilmSession);
            ReleaseEntries(toRelease);
            FilmstripUpdated?.Invoke();
            WaveformUpdated?.Invoke(Array.Empty<float>());

            if (warmupCts != null)
            {
                // T1 -> T2 严格分级流水线：优先用 D3D11VA 硬解首屏胶片关键骨架瓦片，完成后再低优解析音频频谱，杜绝首屏磁盘/CPU 竞争。
                int[] skeleton = BuildSkeletonIndices(ptsCopy.Length, keysCopy, maxAnchors: 10);
                _ = WarmupSkeletonThenWaveformAsync(videoPath, skeleton, loadWaveform, gen, warmupCts);
                warmupStarted = true;
            }
        }
        finally
        {
            if (!warmupStarted)
                warmupCts?.Release();
        }

        return gen;
    }

    private async Task WarmupSkeletonThenWaveformAsync(
        string videoPath,
        int[] skeletonIndices,
        bool loadWaveform,
        int gen,
        SessionCtsHolder ctsHolder)
    {
        try
        {
            CancellationToken ct = ctsHolder.Token;
            // Complete first-screen skeleton thumbnails strictly BEFORE starting waveform decode to avoid CPU/disk contention.
            await EnqueueFilmstripIndicesCoreAsync(skeletonIndices, expectedGeneration: gen).ConfigureAwait(false);
            if (loadWaveform && !ct.IsCancellationRequested && gen == CurrentGeneration)
            {
                await LoadWaveformAsync(videoPath, gen, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LivePhotoBox.Services.LogService.Debug($"Timeline warmup skipped: {ex.Message}", LivePhotoBox.Models.LogSource.UI);
        }
        finally
        {
            ctsHolder.Release();
        }
    }

    /// <summary>
    /// 清空当前会话并立即释放全部有界帧缓存、波形与常驻原生会话。
    /// </summary>
    public void ResetSession()
    {
        SessionCtsHolder? oldCts;
        NativeVideoFrameSession? oldFilmSession;
        List<LruBitmapEntry> toRelease;

        lock (_lock)
        {
            _generation++;
            oldCts = _sessionCts;
            _sessionCts = null;
            oldFilmSession = _filmstripSession;
            _filmstripSession = null;

            _videoPath = null;
            _framePtsUs = Array.Empty<long>();
            _keyframeFlags = Array.Empty<bool>();
            _waveformPeaks = Array.Empty<float>();
            _waveformState = TimelineWaveformState.None;
            _filmstripInFlight.Clear();
            toRelease = DrainAllLocked();
        }

        oldCts?.CancelAndReleaseOwner();
        DisposeSessionInBackground(oldFilmSession);
        ReleaseEntries(toRelease);
        FilmstripUpdated?.Invoke();
        WaveformUpdated?.Invoke(Array.Empty<float>());
    }

    /// <summary>
    /// 同步获取指定帧的精确 240px 胶片带缩略图。
    /// </summary>
    internal FilmstripBitmapLease? TryAcquireFilmstripBitmap(int frameIndex)
    {
        lock (_lock)
        {
            if (_disposed) return null;
            if (_filmstripCache.TryGetValue(frameIndex, out LruBitmapEntry? entry))
            {
                TouchLruLocked(_filmstripLru, entry);
                return entry.TryAcquire();
            }
            return null;
        }
    }

    /// <summary>
    /// 同步获取指定帧的 240px 缩略图；若精确帧尚在后台解码中，返回最近邻已缓存骨架帧（消除灰格子闪烁）。
    /// </summary>
    internal FilmstripBitmapLease? TryAcquireFilmstripBitmapOrNearest(int frameIndex, out bool isExactHit, int maxFallbackDistance = 32)
    {
        lock (_lock)
        {
            isExactHit = false;
            if (_disposed || _filmstripCache.Count == 0)
                return null;

            if (_filmstripCache.TryGetValue(frameIndex, out LruBitmapEntry? exact))
            {
                FilmstripBitmapLease? exactLease = exact.TryAcquire();
                if (exactLease != null)
                {
                    isExactHit = true;
                    TouchLruLocked(_filmstripLru, exact);
                    return exactLease;
                }
            }

            int maxDist = Math.Max(1, maxFallbackDistance);
            for (int d = 1; d <= maxDist; d++)
            {
                if (_filmstripCache.TryGetValue(frameIndex - d, out LruBitmapEntry? left))
                {
                    FilmstripBitmapLease? leftLease = left.TryAcquire();
                    if (leftLease != null)
                        return leftLease;
                }
                if (_filmstripCache.TryGetValue(frameIndex + d, out LruBitmapEntry? right))
                {
                    FilmstripBitmapLease? rightLease = right.TryAcquire();
                    if (rightLease != null)
                        return rightLease;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// 按需请求一组离散代表帧索引（用于智能关键瓦片胶片与悬停放大镜，跳过已缓存与进行中的索引）。
    /// </summary>
    public void RequestFilmstripIndices(IReadOnlyList<int> desiredIndices)
    {
        _ = EnqueueFilmstripIndicesCoreAsync(desiredIndices);
    }

    private Task EnqueueFilmstripIndicesCoreAsync(IReadOnlyList<int> desiredIndices, int? expectedGeneration = null)
    {
        if (desiredIndices == null || desiredIndices.Count == 0)
            return Task.CompletedTask;

        string videoPath;
        int gen;
        SessionCtsHolder ctsHolder;
        NativeVideoFrameSession? session;
        var missing = new List<int>(desiredIndices.Count);

        lock (_lock)
        {
            if (_disposed ||
                _videoPath is not { Length: > 0 } activePath ||
                string.IsNullOrWhiteSpace(activePath) ||
                _framePtsUs.Length == 0 ||
                _sessionCts is not { } activeCts)
            {
                return Task.CompletedTask;
            }
            if (expectedGeneration.HasValue && _generation != expectedGeneration.Value)
                return Task.CompletedTask;

            videoPath = activePath;
            gen = _generation;
            session = _filmstripSession;
            int maxIdx = _framePtsUs.Length - 1;

            for (int i = 0; i < desiredIndices.Count; i++)
            {
                int idx = desiredIndices[i];
                if (idx < 0 || idx > maxIdx) continue;
                if (!_filmstripCache.ContainsKey(idx) && _filmstripInFlight.Add(idx))
                {
                    missing.Add(idx);
                }
            }

            if (missing.Count == 0)
                return Task.CompletedTask;

            if (!activeCts.TryAddRef())
            {
                foreach (int idx in missing)
                    _filmstripInFlight.Remove(idx);
                return Task.CompletedTask;
            }
            ctsHolder = activeCts;
        }

        missing.Sort();
        return FetchFilmstripIndicesAsync(videoPath, session, missing, gen, ctsHolder);
    }

    /// <summary>
    /// 请求按需预取指定闭区间内的 240px 胶片小图（兼容区间调用与自动化全帧校验）。
    /// </summary>
    public void RequestFilmstripRange(TimelineFrameRange visibleRange)
    {
        if (visibleRange.IsEmpty)
            return;

        int maxLen;
        lock (_lock)
        {
            if (_disposed || _framePtsUs.Length == 0)
                return;
            maxLen = _framePtsUs.Length;
        }

        int first = Math.Clamp(visibleRange.FirstFrameIndex, 0, maxLen - 1);
        int last = Math.Clamp(visibleRange.LastFrameIndex, first, maxLen - 1);
        var list = new List<int>(last - first + 1);
        for (int i = first; i <= last; i++)
            list.Add(i);

        RequestFilmstripIndices(list);
    }

    public TimelineCacheStats GetStats()
    {
        lock (_lock)
        {
            return new TimelineCacheStats(
                FilmstripEntryCount: _filmstripCache.Count,
                FilmstripBytes: _filmstripBytes,
                FilmstripBudgetBytes: _filmstripBudgetBytes,
                ActiveGeneration: _generation,
                WaveformBucketCount: _waveformPeaks.Length);
        }
    }

    private async Task FetchFilmstripIndicesAsync(
        string videoPath,
        NativeVideoFrameSession? session,
        List<int> sortedIndices,
        int gen,
        SessionCtsHolder ctsHolder)
    {
        bool acquired = false;
        try
        {
            CancellationToken ct = ctsHolder.Token;
            await _filmstripSemaphore.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;

            if (ct.IsCancellationRequested || gen != CurrentGeneration)
                return;

            int[] pending;
            long[] ptsSnapshot;
            lock (_lock)
            {
                if (_disposed || gen != _generation)
                    return;
                ptsSnapshot = _framePtsUs;
                session ??= _filmstripSession;
                pending = sortedIndices.Where(i => !_filmstripCache.ContainsKey(i)).ToArray();
            }

            if (pending.Length == 0)
                return;

            long lastNotifyTick = Stopwatch.GetTimestamp();
            long notifyIntervalTicks = Stopwatch.Frequency / 28; // ~35ms progressive UI refresh
            int unnotifiedCount = 0;

            await Task.Run(() =>
            {
                if (session != null)
                {
                    session.ExtractIndicesBgra32(
                        pending,
                        FilmstripMaxDimension,
                        (frameIdx, item) =>
                        {
                            if (ct.IsCancellationRequested || gen != CurrentGeneration)
                            {
                                item.Bitmap.Dispose();
                                return false;
                            }

                            List<LruBitmapEntry>? toRelease = null;
                            bool discarded = false;
                            lock (_lock)
                            {
                                if (_disposed || gen != _generation)
                                {
                                    discarded = true;
                                }
                                else
                                {
                                    toRelease = StoreBitmapLocked(
                                        _filmstripCache,
                                        _filmstripLru,
                                        ref _filmstripBytes,
                                        _filmstripBudgetBytes,
                                        frameIdx,
                                        item.Bitmap);
                                }
                            }
                            if (discarded)
                            {
                                try { item.Bitmap.Dispose(); } catch { }
                                return false;
                            }
                            if (toRelease != null)
                                ReleaseEntries(toRelease);

                            unnotifiedCount++;
                            long now = Stopwatch.GetTimestamp();
                            if (unnotifiedCount >= 6 || (now - lastNotifyTick) >= notifyIntervalTicks)
                            {
                                unnotifiedCount = 0;
                                lastNotifyTick = now;
                                FilmstripUpdated?.Invoke();
                            }
                            return true;
                        },
                        ct);
                    return;
                }

                foreach (int idx in pending)
                {
                    if (ct.IsCancellationRequested || gen != CurrentGeneration)
                        break;

                    var single = NativeVideoFrameExtractor.TryExtractFrameBgra32(
                        videoPath,
                        ptsSnapshot[idx],
                        idx == 0 ? 0 : -1,
                        FilmstripMaxDimension,
                        exactSeek: true,
                        ct: ct);
                    if (single == null)
                        continue;

                    List<LruBitmapEntry>? toRelease = null;
                    bool discarded = false;
                    lock (_lock)
                    {
                        if (_disposed || gen != _generation)
                        {
                            discarded = true;
                        }
                        else
                        {
                            toRelease = StoreBitmapLocked(
                                _filmstripCache,
                                _filmstripLru,
                                ref _filmstripBytes,
                                _filmstripBudgetBytes,
                                idx,
                                single.Bitmap);
                        }
                    }
                    if (discarded)
                    {
                        try { single.Bitmap.Dispose(); } catch { }
                        break;
                    }
                    if (toRelease != null)
                        ReleaseEntries(toRelease);
                    unnotifiedCount++;
                }
            }, CancellationToken.None).ConfigureAwait(false);

            if (unnotifiedCount > 0 && !ct.IsCancellationRequested && gen == CurrentGeneration)
                FilmstripUpdated?.Invoke();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            lock (_lock)
            {
                if (gen == _generation)
                {
                    foreach (int idx in sortedIndices)
                        _filmstripInFlight.Remove(idx);
                }
            }
            if (acquired)
                _filmstripSemaphore.Release();
            ctsHolder.Release();
        }
    }

    private async Task LoadWaveformAsync(string videoPath, int gen, CancellationToken ct)
    {
        try
        {
            ExtractedWaveformResult wf = await Task.Run(
                () => NativeVideoFrameExtractor.ExtractWaveformLibav(videoPath, bucketCount: 480),
                ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return;

            lock (_lock)
            {
                if (_disposed || gen != _generation)
                    return;
                _waveformState = wf.State;
                _waveformPeaks = wf.Peaks;
            }

            WaveformUpdated?.Invoke(wf.Peaks);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            bool shouldNotify = false;
            lock (_lock)
            {
                if (!_disposed && gen == _generation)
                {
                    _waveformState = TimelineWaveformState.Unavailable;
                    shouldNotify = true;
                }
            }
            if (shouldNotify)
                WaveformUpdated?.Invoke(Array.Empty<float>());
        }
    }

    private static int[] BuildSkeletonIndices(int totalFrames, bool[] keyframeFlags, int maxAnchors)
    {
        if (totalFrames <= 0)
            return Array.Empty<int>();
        if (totalFrames <= 4)
            return Enumerable.Range(0, totalFrames).ToArray();

        var keyframes = new List<int>();
        for (int i = 0; i < totalFrames && i < keyframeFlags.Length; i++)
        {
            if (keyframeFlags[i])
                keyframes.Add(i);
        }

        // GOP-aware skeleton:
        // - Multi-GOP videos: sample true I-frames only (1-packet decode per anchor, zero P/B walk).
        // - Single-GOP clips (typical 1.5s-3s Live Photos): decode only the leading 4 contiguous frames [0..3]
        //   so the persistent decoder cursor stays at the front and subsequent filmstrip tile requests advance
        //   in a single O(N) forward pass without rewinding or discarding intermediate frames.
        if (keyframes.Count >= 2)
        {
            var chosen = new SortedSet<int> { 0 };
            double step = Math.Max(1.0, (double)keyframes.Count / Math.Max(2, maxAnchors));
            for (double pos = 0; pos < keyframes.Count && chosen.Count < maxAnchors; pos += step)
            {
                chosen.Add(keyframes[(int)Math.Floor(pos)]);
            }
            chosen.Add(keyframes[^1]);
            return chosen.ToArray();
        }

        int leadCount = Math.Min(totalFrames, 4);
        var contiguousLead = new int[leadCount];
        for (int i = 0; i < leadCount; i++)
            contiguousLead[i] = i;
        return contiguousLead;
    }

    private static List<LruBitmapEntry> StoreBitmapLocked(
        Dictionary<int, LruBitmapEntry> map,
        LinkedList<LruBitmapEntry> lru,
        ref long currentBytes,
        long budgetBytes,
        int frameIndex,
        WriteableBitmap bitmap)
    {
        var toRelease = new List<LruBitmapEntry>();
        if (map.TryGetValue(frameIndex, out LruBitmapEntry? existing))
        {
            if (existing.LruNode != null)
                lru.Remove(existing.LruNode);
            existing.LruNode = null;
            currentBytes = Math.Max(0L, currentBytes - existing.EstimatedBytes);
            toRelease.Add(existing);
            map.Remove(frameIndex);
        }

        var entry = new LruBitmapEntry(frameIndex, bitmap);
        entry.LruNode = lru.AddFirst(entry);
        map[frameIndex] = entry;
        currentBytes += entry.EstimatedBytes;

        while (currentBytes > budgetBytes && lru.Last != null)
        {
            LinkedListNode<LruBitmapEntry> node = lru.Last;
            LruBitmapEntry victim = node.Value;
            lru.Remove(node);
            victim.LruNode = null;
            map.Remove(victim.FrameIndex);
            currentBytes = Math.Max(0L, currentBytes - victim.EstimatedBytes);
            toRelease.Add(victim);
        }

        return toRelease;
    }

    private static void TouchLruLocked(LinkedList<LruBitmapEntry> lru, LruBitmapEntry entry)
    {
        if (entry.LruNode != null && entry.LruNode != lru.First)
        {
            lru.Remove(entry.LruNode);
            entry.LruNode = lru.AddFirst(entry);
        }
    }

    private List<LruBitmapEntry> DrainAllLocked()
    {
        var list = new List<LruBitmapEntry>(_filmstripCache.Values);
        foreach (LruBitmapEntry entry in list)
            entry.LruNode = null;

        _filmstripCache.Clear();
        _filmstripLru.Clear();
        _filmstripBytes = 0;
        return list;
    }

    private static void DisposeSessionInBackground(NativeVideoFrameSession? session)
    {
        if (session == null) return;
        _ = Task.Run(() =>
        {
            try { session.Dispose(); } catch { }
        });
    }

    private static void ReleaseEntries(List<LruBitmapEntry> entries)
    {
        foreach (LruBitmapEntry entry in entries)
        {
            try { entry.Release(); } catch { }
        }
    }

    public void Dispose()
    {
        SessionCtsHolder? oldCts;
        NativeVideoFrameSession? oldFilm;
        List<LruBitmapEntry> toRelease;

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
            oldCts = _sessionCts;
            _sessionCts = null;
            oldFilm = _filmstripSession;
            _filmstripSession = null;
            _filmstripInFlight.Clear();
            toRelease = DrainAllLocked();
        }

        oldCts?.CancelAndReleaseOwner();
        DisposeSessionInBackground(oldFilm);
        ReleaseEntries(toRelease);
        // Do not dispose _filmstripSemaphore while in-flight fetches may still Release() in finally.
    }
}
