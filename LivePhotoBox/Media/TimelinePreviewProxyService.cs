using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Media;

/// <summary>
/// 后台智能预览渲染代理服务（路线 1）：
///   1. 未剪辑单段源素材直接返回原视频（零开销）；
///   2. 只要时间轴出现换序、波纹删、拖边裁、插图/定格、外部视频拼接或独立音频编辑，
///      后台防抖 + GPU 硬件加速调用 Native EDL 管线生成轻量预览 .mp4；
///   3. 按 EDL 内容 SHA256 哈希缓存（Undo / Redo 秒命中免重算），会话结束自动清理临时文件。
/// </summary>
public sealed class TimelinePreviewProxyService : IDisposable
{
    private const int DebounceMs = 220;
    private const int MaxCachedProxyFiles = 6;

    private string _sessionDir;
    private int _sessionGeneration;
    private readonly Dictionary<string, string> _hashToPath = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _proxyLru = new();
    private readonly Dictionary<string, HashSet<Task>> _activeTasksByDir = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredDeletePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deferredDeleteDirs = new(StringComparer.OrdinalIgnoreCase);
    private string? _pinnedProxyPath;
    private readonly object _gate = new();
    private CancellationTokenSource? _bgCts;
    private string? _inFlightHash;
    private bool _inFlightDebounced;
    private Task<string?>? _inFlightTask;
    private bool _isRendering;
    private bool _notifiedRendering;
    private bool _isNotifyingRendering;
    private bool _disposed;

    public bool IsRendering
    {
        get { lock (_gate) return _isRendering; }
    }

    public event Action<bool>? RenderingStateChanged;
    public event Action<string, string>? ProxyReady;

    public TimelinePreviewProxyService()
    {
        _sessionDir = Path.Combine(
            PreviewTempFiles.CurrentSession,
            "timeline-preview-cache",
            Guid.NewGuid().ToString("N")[..12]);
    }

    public void PinActiveProxyPath(string? proxyPath)
    {
        string? normalized = NormalizePathOrNull(proxyPath);
        bool changed;
        lock (_gate)
        {
            changed = !string.Equals(_pinnedProxyPath, normalized, StringComparison.OrdinalIgnoreCase);
            _pinnedProxyPath = normalized;
        }

        if (changed)
            RetryDeferredDeletes();
    }

    public void ClearPinnedProxyPath()
    {
        bool hadPin;
        lock (_gate)
        {
            hadPin = _pinnedProxyPath != null;
            _pinnedProxyPath = null;
        }

        if (hadPin)
            RetryDeferredDeletes();
    }

    public static bool NeedsProxy(EditDraftState draft, EditDocument? document)
    {
        if (draft.HasModifiedTimelineClips(document))
            return true;

        return draft.CanvasFitMode != SequenceCanvasFitMode.ContainLetterbox &&
               draft.VideoClips.Any(c =>
                   c.Kind is TimelineClipKind.ExternalImage or TimelineClipKind.ExternalVideo ||
                   c.DisplayImagePath != null);
    }

    public static string ComputeEdlHash(string sourceVideoPath, EditDraftState draft)
    {
        var sb = new StringBuilder(512);
        sb.Append("v6|src=");
        AppendFileStamp(sb, sourceVideoPath);
        sb.Append("|fit=").Append((uint)draft.CanvasFitMode);

        sb.Append("|V[");
        foreach (var vc in draft.VideoClips)
        {
            sb.Append((int)vc.Kind).Append(',')
              .Append(vc.SourceStartUs).Append(',')
              .Append(vc.SourceEndUs).Append(',')
              .Append(vc.FreezeSourceFrameIndex).Append(',');
            AppendFileStamp(sb, vc.AssetPath);
            sb.Append(',');
            AppendFileStamp(sb, vc.DisplayImagePath);
            sb.Append(';');
        }
        sb.Append("]|A[");
        foreach (var audio in TimelineProjection.Build(draft.VideoClips, draft.AudioClips).AudioClips)
        {
            var ac = audio.Clip;
            sb.Append(audio.TimelineStartUs).Append(',');
            sb.Append(ac.SourceStartUs).Append(',')
              .Append(ac.SourceEndUs).Append(',')
              .Append(ac.IsMuted ? '1' : '0').Append(',')
              .Append(ac.IsSilenceSpacer ? '1' : '0').Append(',')
              .Append(ac.VolumePercent).Append(',');
            AppendFileStamp(sb, ac.AssetPath);
            sb.Append(';');
        }
        sb.Append(']');

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hashBytes)[..24];
    }

    private static void AppendFileStamp(StringBuilder sb, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        sb.Append(path.ToLowerInvariant());
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
                sb.Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks);
        }
        catch
        {
        }
    }

    public bool TryGetCachedProxy(string sourceVideoPath, EditDraftState draft, out string? proxyPath)
    {
        if (IsDisposed() || string.IsNullOrWhiteSpace(sourceVideoPath))
        {
            proxyPath = null;
            return false;
        }

        string hash = ComputeEdlHash(sourceVideoPath, draft);
        return TryGetCachedProxyByHash(hash, out proxyPath);
    }

    /// <summary>
    /// 剪辑状态变化后触发后台防抖预渲染（若命中缓存则零耗时直接返回）。
    /// </summary>
    public void ScheduleBackgroundRender(string sourceVideoPath, EditDraftState draft, EditDocument? document)
    {
        if (IsDisposed() || string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
            return;

        if (!NeedsProxy(draft, document))
        {
            CancelInFlight();
            return;
        }

        string hash = ComputeEdlHash(sourceVideoPath, draft);
        if (TryGetCachedProxyByHash(hash, out string? existing) && existing != null)
        {
            CancelInFlight();
            ProxyReady?.Invoke(hash, existing);
            return;
        }

        lock (_gate)
        {
            if (_disposed) return;
            if (_inFlightHash == hash && _inFlightTask != null && !_inFlightTask.IsCompleted)
                return;

            _ = StartRenderLocked(sourceVideoPath, draft, hash, debounce: true);
        }
    }

    /// <summary>
    /// 点击播放时立即获取（或等待完成）当前 EDL 的预览代理文件。
    /// </summary>
    public async Task<string?> GetOrBuildProxyAsync(
        string sourceVideoPath,
        EditDraftState draft,
        EditDocument? document,
        CancellationToken ct = default)
    {
        if (IsDisposed() || string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
            return null;

        if (!NeedsProxy(draft, document))
            return sourceVideoPath;

        string hash = ComputeEdlHash(sourceVideoPath, draft);
        if (TryGetCachedProxyByHash(hash, out string? cached) && cached != null)
            return cached;

        Task<string?> task;
        lock (_gate)
        {
            if (_disposed) return null;
            // If an existing render for the same hash is still sleeping in debounce, restart immediately.
            if (_inFlightHash == hash && !_inFlightDebounced && _inFlightTask != null && !_inFlightTask.IsCompleted)
            {
                task = _inFlightTask;
            }
            else
            {
                task = StartRenderLocked(sourceVideoPath, draft, hash, debounce: false);
            }
        }

        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private Task<string?> StartRenderLocked(
        string sourceVideoPath,
        EditDraftState draft,
        string hash,
        bool debounce)
    {
        try { _bgCts?.Cancel(); } catch { }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(BatchWorkCoordinator.Instance.Work.Token);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string sessionDir = _sessionDir;
        int sessionGen = _sessionGeneration;

        if (!_activeTasksByDir.TryGetValue(sessionDir, out HashSet<Task>? activeSet))
        {
            activeSet = [];
            _activeTasksByDir[sessionDir] = activeSet;
        }
        activeSet.Add(completion.Task);

        _bgCts = cts;
        _inFlightHash = hash;
        _inFlightDebounced = debounce;
        Task<string?> task = Task.Run(() => RenderCoreAsync(
            sourceVideoPath,
            draft,
            hash,
            debounce,
            cts,
            sessionDir,
            sessionGen,
            completion));
        _inFlightTask = task;
        return task;
    }

    private async Task<string?> RenderCoreAsync(
        string sourceVideoPath,
        EditDraftState draft,
        string hash,
        bool debounce,
        CancellationTokenSource ownedCts,
        string sessionDir,
        int sessionGen,
        TaskCompletionSource completion)
    {
        CancellationToken ct = ownedCts.Token;
        try
        {
            using var lease = BatchWorkCoordinator.Instance.Work.TryBegin("TimelinePreview");
            if (lease == null) return null;
            if (debounce)
                await Task.Delay(DebounceMs, ct).ConfigureAwait(false);

            string? cachedCandidate = null;
            lock (_gate)
            {
                if (!ReferenceEquals(_bgCts, ownedCts) || _sessionGeneration != sessionGen || _disposed || ct.IsCancellationRequested)
                    return null;
                _inFlightDebounced = false;
                _hashToPath.TryGetValue(hash, out cachedCandidate);
            }

            if (!string.IsNullOrWhiteSpace(cachedCandidate) && File.Exists(cachedCandidate))
            {
                if (TryPromoteCachedProxyForGeneration(hash, cachedCandidate, sessionGen))
                    return cachedCandidate;
            }

            bool shouldNotifyStart = false;
            lock (_gate)
            {
                if (!ReferenceEquals(_bgCts, ownedCts) || _sessionGeneration != sessionGen || _disposed || ct.IsCancellationRequested)
                    return null;
                if (!_isRendering)
                {
                    _isRendering = true;
                    shouldNotifyStart = TryBeginNotifyLocked();
                }
            }
            if (shouldNotifyStart)
                DrainRenderingStateNotifications();

            Directory.CreateDirectory(sessionDir);

            string finalPath = Path.Combine(sessionDir, $"proxy_{hash}.mp4");
            string tempPath = Path.Combine(sessionDir, $"proxy_{hash}_{Guid.NewGuid():N}.tmp.mp4");

            var editOptions = new NativeMediaService.EditVideoOptions
            {
                TargetContainer = VideoContainer.Mp4,
                TargetCodec = VideoCodec.H264,
                Crf = 23,
                RotationDegrees = 0,
                FlipHorizontal = false,
                RemoveAudio = false,
                VolumePercent = 100,
                PreferHardware = HardwareService.ShouldPreferHardwareAcceleration(),
                TrimStartUs = 0L,
                TrimEndUs = 0L,
                FitMode = (uint)draft.CanvasFitMode
            };

            List<NativeMediaService.EditVideoFrameOp> ops = EditSavePipeline.BuildFrameEditOps(draft with { RemoveAudioTrack = false });
            var attempt = await NativeMediaService.TryEditVideoFramesAsync(
                sourceVideoPath,
                tempPath,
                editOptions,
                ops,
                ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested || !attempt.Succeeded || !File.Exists(tempPath))
            {
                if (!ct.IsCancellationRequested)
                    LogService.Warn($"Timeline preview render did not produce a file: {attempt.Diagnostic ?? attempt.Failure?.Message ?? "missing output"}",
                        source: LogSource.UI);
                TryDeleteFileOrDefer(tempPath);
                return null;
            }

            try
            {
                File.Move(tempPath, finalPath, overwrite: true);
            }
            catch
            {
                if (!File.Exists(finalPath))
                {
                    TryDeleteFileOrDefer(tempPath);
                    return null;
                }
                TryDeleteFileOrDefer(tempPath);
            }

            List<string>? evictedPaths = null;
            bool published = false;
            lock (_gate)
            {
                if (!_disposed && !ct.IsCancellationRequested && _sessionGeneration == sessionGen)
                {
                    _hashToPath[hash] = finalPath;
                    PromoteLruLocked(hash);

                    LinkedListNode<string>? cursor = _proxyLru.Last;
                    while (_proxyLru.Count > MaxCachedProxyFiles && cursor != null)
                    {
                        LinkedListNode<string>? prev = cursor.Previous;
                        string oldHash = cursor.Value;
                        if (!string.Equals(oldHash, hash, StringComparison.Ordinal))
                        {
                            bool isPinned = _hashToPath.TryGetValue(oldHash, out string? candidatePath) &&
                                            IsPinnedPathLocked(candidatePath);
                            if (!isPinned)
                            {
                                _proxyLru.Remove(cursor);
                                if (_hashToPath.Remove(oldHash, out string? oldFile) &&
                                    !string.IsNullOrWhiteSpace(oldFile))
                                {
                                    evictedPaths ??= [];
                                    evictedPaths.Add(oldFile);
                                }
                            }
                        }
                        cursor = prev;
                    }
                    published = true;
                }
            }
            if (!published)
            {
                TryDeleteFileOrDefer(finalPath);
                return null;
            }
            if (evictedPaths != null)
            {
                foreach (string oldFile in evictedPaths)
                    TryDeleteFileOrDefer(oldFile);
            }
            RetryDeferredDeletes();
            ProxyReady?.Invoke(hash, finalPath);
            return finalPath;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogService.Warn($"TimelinePreviewProxyService render failed: {ex.Message}", source: LogSource.UI);
            return null;
        }
        finally
        {
            bool shouldNotifyStop = false;
            lock (_gate)
            {
                if (_activeTasksByDir.TryGetValue(sessionDir, out HashSet<Task>? activeSet))
                {
                    activeSet.Remove(completion.Task);
                    if (activeSet.Count == 0)
                        _activeTasksByDir.Remove(sessionDir);
                }

                if (ReferenceEquals(_bgCts, ownedCts))
                {
                    _bgCts = null;
                    _inFlightHash = null;
                    _inFlightTask = null;
                    _inFlightDebounced = false;
                    if (_isRendering)
                    {
                        _isRendering = false;
                        shouldNotifyStop = TryBeginNotifyLocked();
                    }
                }
            }
            try { ownedCts.Dispose(); } catch { }
            completion.TrySetResult();
            if (shouldNotifyStop)
                DrainRenderingStateNotifications();
        }
    }

    public void CancelInFlight()
    {
        bool shouldNotifyStop = false;
        lock (_gate)
        {
            try { _bgCts?.Cancel(); } catch { }
            _bgCts = null;
            _inFlightHash = null;
            _inFlightTask = null;
            _inFlightDebounced = false;
            if (_isRendering)
            {
                _isRendering = false;
                shouldNotifyStop = TryBeginNotifyLocked();
            }
        }
        if (shouldNotifyStop)
            DrainRenderingStateNotifications();
    }

    public void ResetSession() => ResetSessionInternal(markDisposed: false);

    public void Dispose() => ResetSessionInternal(markDisposed: true);

    private void ResetSessionInternal(bool markDisposed)
    {
        Task[]? pendingTasks = null;
        string retiredDir;
        bool shouldNotifyStop = false;
        lock (_gate)
        {
            if (markDisposed)
            {
                if (_disposed) return;
                _disposed = true;
            }
            else if (_disposed)
            {
                return;
            }

            try { _bgCts?.Cancel(); } catch { }
            _bgCts = null;
            _inFlightHash = null;
            _inFlightTask = null;
            _inFlightDebounced = false;
            if (_isRendering)
            {
                _isRendering = false;
                shouldNotifyStop = TryBeginNotifyLocked();
            }

            _pinnedProxyPath = null;
            _proxyLru.Clear();
            _hashToPath.Clear();
            _sessionGeneration++;
            retiredDir = _sessionDir;
            if (_activeTasksByDir.TryGetValue(retiredDir, out HashSet<Task>? activeSet) && activeSet.Count > 0)
            {
                pendingTasks = new Task[activeSet.Count];
                activeSet.CopyTo(pendingTasks);
            }
            if (!markDisposed)
            {
                _sessionDir = Path.Combine(
                    PreviewTempFiles.CurrentSession,
                    "timeline-preview-cache",
                    Guid.NewGuid().ToString("N")[..12]);
            }
        }

        if (shouldNotifyStop)
            DrainRenderingStateNotifications();

        if (pendingTasks != null && pendingTasks.Length > 0)
        {
            _ = Task.WhenAll(pendingTasks).ContinueWith(_ =>
            {
                TryDeleteDirectoryOrDefer(retiredDir);
                RetryDeferredDeletes();
            }, TaskScheduler.Default);
        }
        else
        {
            TryDeleteDirectoryOrDefer(retiredDir);
            RetryDeferredDeletes();
        }
    }

    private bool IsDisposed()
    {
        lock (_gate) return _disposed;
    }

    private bool TryBeginNotifyLocked()
    {
        if (_isNotifyingRendering || _notifiedRendering == _isRendering)
            return false;
        _isNotifyingRendering = true;
        return true;
    }

    private void DrainRenderingStateNotifications()
    {
        bool completed = false;
        try
        {
            while (true)
            {
                bool nextValue;
                lock (_gate)
                {
                    if (_notifiedRendering == _isRendering)
                    {
                        _isNotifyingRendering = false;
                        completed = true;
                        return;
                    }
                    nextValue = _isRendering;
                    _notifiedRendering = nextValue;
                }
                RenderingStateChanged?.Invoke(nextValue);
            }
        }
        finally
        {
            if (!completed)
            {
                lock (_gate)
                {
                    _isNotifyingRendering = false;
                }
            }
        }
    }

    private bool TryGetCachedProxyByHash(string hash, out string? proxyPath)
    {
        int gen;
        string? candidate;
        lock (_gate)
        {
            if (_disposed)
            {
                proxyPath = null;
                return false;
            }
            gen = _sessionGeneration;
            if (!_hashToPath.TryGetValue(hash, out candidate))
            {
                proxyPath = null;
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            if (TryPromoteCachedProxyForGeneration(hash, candidate, gen))
            {
                proxyPath = candidate;
                return true;
            }
        }
        else
        {
            lock (_gate)
            {
                if (_sessionGeneration == gen &&
                    _hashToPath.TryGetValue(hash, out string? current) &&
                    string.Equals(current, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    _hashToPath.Remove(hash);
                    _proxyLru.Remove(hash);
                }
            }
        }

        proxyPath = null;
        return false;
    }

    private bool TryPromoteCachedProxyForGeneration(string hash, string expectedPath, int expectedGeneration)
    {
        lock (_gate)
        {
            if (_disposed || _sessionGeneration != expectedGeneration)
                return false;
            if (!_hashToPath.TryGetValue(hash, out string? current) ||
                !string.Equals(current, expectedPath, StringComparison.OrdinalIgnoreCase))
                return false;

            PromoteLruLocked(hash);
            return true;
        }
    }

    private void PromoteLruLocked(string hash)
    {
        LinkedListNode<string>? node = _proxyLru.Find(hash);
        if (node != null)
        {
            if (node != _proxyLru.First)
            {
                _proxyLru.Remove(node);
                _proxyLru.AddFirst(node);
            }
        }
        else
        {
            _proxyLru.AddFirst(hash);
        }
    }

    private bool IsPinnedPathLocked(string? path)
    {
        if (_pinnedProxyPath == null || string.IsNullOrWhiteSpace(path))
            return false;

        string? normalized = NormalizePathOrNull(path);
        return normalized != null &&
               string.Equals(_pinnedProxyPath, normalized, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsDirectoryContainingPinnedPathLocked(string dir)
    {
        if (_pinnedProxyPath == null || string.IsNullOrWhiteSpace(dir))
            return false;

        string normalizedDir = NormalizePathOrNull(dir) ?? dir;
        if (!normalizedDir.EndsWith(Path.DirectorySeparatorChar) &&
            !normalizedDir.EndsWith(Path.AltDirectorySeparatorChar))
        {
            normalizedDir += Path.DirectorySeparatorChar;
        }
        return _pinnedProxyPath.StartsWith(normalizedDir, StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizePathOrNull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private void TryDeleteFileOrDefer(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        string normalized = NormalizePathOrNull(path) ?? path;
        lock (_gate)
        {
            if (IsPinnedPathLocked(normalized))
            {
                _deferredDeletePaths.Add(normalized);
                return;
            }
        }

        if (!TryDeleteFile(normalized))
        {
            lock (_gate)
            {
                _deferredDeletePaths.Add(normalized);
            }
        }
    }

    private void TryDeleteDirectoryOrDefer(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir))
            return;

        string normalized = NormalizePathOrNull(dir) ?? dir;
        lock (_gate)
        {
            if (IsDirectoryContainingPinnedPathLocked(normalized))
            {
                _deferredDeleteDirs.Add(normalized);
                return;
            }
        }

        if (!TryDeleteDirectory(normalized))
        {
            lock (_gate)
            {
                _deferredDeleteDirs.Add(normalized);
            }
        }
    }

    private void RetryDeferredDeletes()
    {
        List<string>? fileCandidates = null;
        List<string>? dirCandidates = null;
        lock (_gate)
        {
            if (_deferredDeletePaths.Count > 0)
            {
                fileCandidates = new List<string>(_deferredDeletePaths.Count);
                foreach (string path in _deferredDeletePaths)
                {
                    if (!IsPinnedPathLocked(path))
                        fileCandidates.Add(path);
                }
            }
            if (_deferredDeleteDirs.Count > 0)
            {
                dirCandidates = new List<string>(_deferredDeleteDirs.Count);
                foreach (string dir in _deferredDeleteDirs)
                {
                    if (!IsDirectoryContainingPinnedPathLocked(dir))
                        dirCandidates.Add(dir);
                }
            }
        }

        List<string>? deletedFiles = null;
        if (fileCandidates != null)
        {
            foreach (string path in fileCandidates)
            {
                if (TryDeleteFile(path))
                {
                    deletedFiles ??= [];
                    deletedFiles.Add(path);
                }
            }
        }

        List<string>? deletedDirs = null;
        if (dirCandidates != null)
        {
            foreach (string dir in dirCandidates)
            {
                if (TryDeleteDirectory(dir))
                {
                    deletedDirs ??= [];
                    deletedDirs.Add(dir);
                }
            }
        }

        if (deletedFiles != null || deletedDirs != null)
        {
            lock (_gate)
            {
                if (deletedFiles != null)
                {
                    foreach (string path in deletedFiles)
                        _deferredDeletePaths.Remove(path);
                }
                if (deletedDirs != null)
                {
                    foreach (string dir in deletedDirs)
                        _deferredDeleteDirs.Remove(dir);
                }
            }
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return true;
            File.Delete(path);
            return !File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDeleteDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return true;
            Directory.Delete(dir, recursive: true);
            return !Directory.Exists(dir);
        }
        catch
        {
            return false;
        }
    }
}
