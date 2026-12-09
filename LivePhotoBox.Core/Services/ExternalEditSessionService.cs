using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Services;

/// <summary>
/// 外部应用编辑的目标素材类型。
/// </summary>
public enum ExternalEditTargetKind
{
    CoverImage = 0,
    MotionVideo = 1,
    SingleFrame = 2
}

/// <summary>
/// 准备或复用外部编辑监听会话的请求。
/// </summary>
public sealed class ExternalEditPrepareRequest
{
    public required EditDocument Document { get; init; }
    public required EditDraftState Draft { get; init; }
    public required ExternalEditTargetKind TargetKind { get; init; }
    public int? FrameIndex { get; init; }
    internal string? FrameImagePath { get; init; }
    internal string? FrameVideoPath { get; init; }
    internal long FrameVideoTimeUs { get; init; }
    public int DebounceMs { get; init; } = 350;
    public string? SessionRootOverride { get; init; }
}

/// <summary>
/// 外部应用保存并确认新版本快照后的事件参数。
/// </summary>
public sealed record ExternalEditRevisionEventArgs(
    string SessionId,
    ExternalEditTargetKind TargetKind,
    int? FrameIndex,
    string WorkingFilePath,
    string SnapshotPath,
    int RevisionNumber,
    string Sha256,
    DateTime TimestampUtc);

/// <summary>
/// 单个外部编辑监听会话：持有临时工作文件、文件监听器、防抖计时器及不可变历史快照。
/// </summary>
public sealed class ExternalEditSession : IDisposable
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly string _workingFileName;
    private readonly string _snapshotsDirectory;
    private readonly int _debounceMs;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private bool _disposed;
    private bool _watching;

    public string SessionId { get; }
    public ExternalEditTargetKind TargetKind { get; }
    public int? FrameIndex { get; }
    public string SessionDirectory { get; }
    public string WorkingFilePath { get; }
    public string BaselineSha256 { get; }
    public string LastCommittedSha256 { get; private set; }
    public int RevisionCount { get; private set; }
    public DateTime? LastSyncedUtc { get; private set; }
    public string? LastSnapshotPath { get; private set; }
    public bool IsWatching
    {
        get
        {
            lock (_sync)
                return _watching && !_disposed;
        }
    }

    public event EventHandler<ExternalEditRevisionEventArgs>? RevisionCommitted;

    internal ExternalEditSession(
        string sessionId,
        ExternalEditTargetKind targetKind,
        int? frameIndex,
        string sessionDirectory,
        string workingFilePath,
        string baselineSha256,
        int debounceMs)
    {
        SessionId = sessionId;
        TargetKind = targetKind;
        FrameIndex = frameIndex;
        SessionDirectory = sessionDirectory;
        WorkingFilePath = workingFilePath;
        _workingFileName = Path.GetFileName(workingFilePath);
        _snapshotsDirectory = Path.Combine(sessionDirectory, "snapshots");
        Directory.CreateDirectory(_snapshotsDirectory);
        BaselineSha256 = baselineSha256;
        LastCommittedSha256 = baselineSha256;
        _debounceMs = Math.Clamp(debounceMs, 50, 5000);

        StartWatcher();
    }

    private void StartWatcher()
    {
        lock (_sync)
        {
            if (_disposed) return;

            var watcher = new FileSystemWatcher(SessionDirectory)
            {
                Filter = "*.*",
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime
            };
            watcher.Changed += OnWatcherEvent;
            watcher.Created += OnWatcherEvent;
            watcher.Renamed += OnWatcherRenamed;
            watcher.EnableRaisingEvents = true;

            _watcher = watcher;
            _debounceTimer = new Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _watching = true;
        }
    }

    private void OnWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (!string.Equals(Path.GetFileName(e.FullPath), _workingFileName, StringComparison.OrdinalIgnoreCase))
            return;
        ScheduleDebouncedCheck();
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (!string.Equals(Path.GetFileName(e.FullPath), _workingFileName, StringComparison.OrdinalIgnoreCase))
            return;
        ScheduleDebouncedCheck();
    }

    private void ScheduleDebouncedCheck()
    {
        lock (_sync)
        {
            if (_disposed || !_watching || _debounceTimer == null)
                return;
            _debounceTimer.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceTimerElapsed(object? state)
    {
        if (!IsWatching) return;
        _ = CheckForChangesNowAsync();
    }

    /// <summary>
    /// 主动检测工作文件是否已被外部应用修改（等待文件锁释放与大小稳定，计算 SHA-256 确认变更后生成不可变快照）。
    /// </summary>
    public async Task<ExternalEditRevisionEventArgs?> CheckForChangesNowAsync(CancellationToken token = default)
    {
        if (_disposed) return null;

        await _checkGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_disposed || !File.Exists(WorkingFilePath))
                return null;

            string? currentSha = await TryComputeStableSha256Async(WorkingFilePath, token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(currentSha) ||
                string.Equals(currentSha, LastCommittedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            int nextRev = RevisionCount + 1;
            string ext = Path.GetExtension(WorkingFilePath);
            string snapshotPath = Path.Combine(_snapshotsDirectory, $"rev_{nextRev:D3}_{DateTime.UtcNow:HHmmssfff}{ext}");

            await CopyStableWithRetryAsync(WorkingFilePath, snapshotPath, token).ConfigureAwait(false);

            RevisionCount = nextRev;
            LastCommittedSha256 = currentSha;
            LastSnapshotPath = snapshotPath;
            LastSyncedUtc = DateTime.UtcNow;

            var args = new ExternalEditRevisionEventArgs(
                SessionId,
                TargetKind,
                FrameIndex,
                WorkingFilePath,
                snapshotPath,
                nextRev,
                currentSha,
                LastSyncedUtc.Value);

            RevisionCommitted?.Invoke(this, args);
            return args;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogService.Warn($"[ExternalEdit] Session {SessionId} check failed for '{WorkingFilePath}': {ex.Message}", ex.ToString(), LogSource.System);
            return null;
        }
        finally
        {
            _checkGate.Release();
        }
    }

    /// <summary>
    /// 停止自动监听但保留会话目录与已提交快照，确保撤销/重做与保存副本引用仍然有效。
    /// </summary>
    public void StopWatching()
    {
        FileSystemWatcher? watcherToDispose;
        Timer? timerToDispose;
        lock (_sync)
        {
            _watching = false;
            watcherToDispose = _watcher;
            _watcher = null;
            timerToDispose = _debounceTimer;
            _debounceTimer = null;
        }

        if (watcherToDispose != null)
        {
            watcherToDispose.EnableRaisingEvents = false;
            watcherToDispose.Changed -= OnWatcherEvent;
            watcherToDispose.Created -= OnWatcherEvent;
            watcherToDispose.Renamed -= OnWatcherRenamed;
            watcherToDispose.Dispose();
        }

        timerToDispose?.Dispose();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }

        StopWatching();
        try
        {
            if (Directory.Exists(SessionDirectory))
                Directory.Delete(SessionDirectory, recursive: true);
        }
        catch
        {
        }

        _checkGate.Dispose();
    }

    internal static async Task<string?> TryComputeStableSha256Async(string filePath, CancellationToken token)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!File.Exists(filePath))
                {
                    await Task.Delay(120, token).ConfigureAwait(false);
                    continue;
                }

                var info1 = new FileInfo(filePath);
                long size1 = info1.Length;
                if (size1 <= 0)
                {
                    await Task.Delay(120, token).ConfigureAwait(false);
                    continue;
                }

                await Task.Delay(35, token).ConfigureAwait(false);
                var info2 = new FileInfo(filePath);
                if (info2.Length != size1)
                {
                    await Task.Delay(100, token).ConfigureAwait(false);
                    continue;
                }

                await using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read);
                byte[] hash = await SHA256.HashDataAsync(stream, token).ConfigureAwait(false);
                return Convert.ToHexString(hash);
            }
            catch (IOException)
            {
                await Task.Delay(120, token).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(120, token).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static async Task CopyStableWithRetryAsync(string sourcePath, string destPath, CancellationToken token)
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await src.CopyToAsync(dst, token).ConfigureAwait(false);
                await dst.FlushAsync(token).ConfigureAwait(false);
                return;
            }
            catch (IOException) when (attempt < 9)
            {
                await Task.Delay(120, token).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// 管理编辑页所有外部应用编辑会话（中性解包 → 隔离目录 → 监听防抖回写 → 安全清理）。
/// 绝不将用户原始实况文件直接暴露给第三方外部编辑软件。
/// </summary>
public sealed class ExternalEditSessionService : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<(ExternalEditTargetKind Kind, int FrameKey), ExternalEditSession> _activeSessions = new();
    private readonly List<ExternalEditSession> _retiredSessions = new();
    private bool _disposed;

    public event EventHandler<ExternalEditRevisionEventArgs>? SessionRevisionCommitted;

    public ExternalEditSession? GetActiveSession(ExternalEditTargetKind kind, int? frameIndex = null)
    {
        int key = frameIndex ?? -1;
        lock (_sync)
        {
            if (_activeSessions.TryGetValue((kind, key), out var session) &&
                session.IsWatching &&
                File.Exists(session.WorkingFilePath))
            {
                return session;
            }
            return null;
        }
    }

    public async Task<ExternalEditSession> PrepareOrGetSessionAsync(
        ExternalEditPrepareRequest request,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        int frameKey = request.TargetKind == ExternalEditTargetKind.SingleFrame
            ? (request.FrameIndex ?? throw new ArgumentException("FrameIndex is required for SingleFrame target.", nameof(request)))
            : -1;

        var existing = GetActiveSession(request.TargetKind, request.FrameIndex);
        if (existing != null)
            return existing;

        string root = string.IsNullOrWhiteSpace(request.SessionRootOverride)
            ? GetDefaultSessionsRoot()
            : request.SessionRootOverride;
        string sessionId = Guid.NewGuid().ToString("N");
        string sessionDir = Path.Combine(root, sessionId);
        Directory.CreateDirectory(sessionDir);

        string workingFilePath;
        try
        {
            workingFilePath = await MaterializeCleanWorkingFileAsync(request, sessionDir, token).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                if (Directory.Exists(sessionDir))
                    Directory.Delete(sessionDir, recursive: true);
            }
            catch
            {
            }
            throw;
        }

        string baselineSha = await ExternalEditSession.TryComputeStableSha256Async(workingFilePath, token)
            .ConfigureAwait(false)
            ?? throw new IOException($"Failed to compute baseline hash for '{workingFilePath}'.");

        var session = new ExternalEditSession(
            sessionId,
            request.TargetKind,
            request.FrameIndex,
            sessionDir,
            workingFilePath,
            baselineSha,
            request.DebounceMs);
        session.RevisionCommitted += OnSessionRevisionCommitted;

        lock (_sync)
        {
            if (_disposed)
            {
                session.Dispose();
                throw new ObjectDisposedException(nameof(ExternalEditSessionService));
            }

            if (_activeSessions.TryGetValue((request.TargetKind, frameKey), out var prev))
            {
                prev.StopWatching();
                _retiredSessions.Add(prev);
            }

            _activeSessions[(request.TargetKind, frameKey)] = session;
        }

        return session;
    }

    public void StopSessionWatching(ExternalEditTargetKind kind, int? frameIndex = null)
    {
        int key = frameIndex ?? -1;
        lock (_sync)
        {
            if (_activeSessions.Remove((kind, key), out var session))
            {
                session.StopWatching();
                _retiredSessions.Add(session);
            }
        }
    }

    public void CloseAllSessions()
    {
        List<ExternalEditSession> toDispose;
        lock (_sync)
        {
            toDispose = new List<ExternalEditSession>(_activeSessions.Count + _retiredSessions.Count);
            toDispose.AddRange(_activeSessions.Values);
            toDispose.AddRange(_retiredSessions);
            _activeSessions.Clear();
            _retiredSessions.Clear();
        }

        foreach (var session in toDispose)
        {
            session.RevisionCommitted -= OnSessionRevisionCommitted;
            session.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseAllSessions();
    }

    public static string GetDefaultSessionsRoot() =>
        Path.Combine(Path.GetTempPath(), "LivePhotoBox", "ExternalEdit");

    public static void CleanupStaleSessions(TimeSpan maxAge, string? rootOverride = null)
    {
        string root = string.IsNullOrWhiteSpace(rootOverride) ? GetDefaultSessionsRoot() : rootOverride;
        if (!Directory.Exists(root)) return;

        DateTime cutoff = DateTime.UtcNow - maxAge;
        try
        {
            foreach (string dir in Directory.GetDirectories(root))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private void OnSessionRevisionCommitted(object? sender, ExternalEditRevisionEventArgs e)
    {
        SessionRevisionCommitted?.Invoke(this, e);
    }

    private static async Task<string> MaterializeCleanWorkingFileAsync(
        ExternalEditPrepareRequest request,
        string sessionDir,
        CancellationToken token)
    {
        EditDocument doc = request.Document;
        EditDraftState draft = request.Draft;

        return request.TargetKind switch
        {
            ExternalEditTargetKind.CoverImage => await MaterializeCoverWorkingFileAsync(doc, draft, sessionDir, token).ConfigureAwait(false),
            ExternalEditTargetKind.MotionVideo => await MaterializeVideoWorkingFileAsync(doc, draft, sessionDir, token).ConfigureAwait(false),
            ExternalEditTargetKind.SingleFrame => await MaterializeSingleFrameWorkingFileAsync(request, sessionDir, token).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
    }

    private static async Task<string> MaterializeCoverWorkingFileAsync(
        EditDocument doc,
        EditDraftState draft,
        string sessionDir,
        CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(draft.ReplacedCoverPath) && File.Exists(draft.ReplacedCoverPath))
        {
            string ext = NormalizeImageExt(Path.GetExtension(draft.ReplacedCoverPath));
            string dest = Path.Combine(sessionDir, "work_cover" + ext);
            File.Copy(draft.ReplacedCoverPath, dest, overwrite: true);
            return dest;
        }

        if (doc.MediaKind == EditMediaKind.Video)
        {
            if (draft.SelectedCoverFrameIndex.HasValue || draft.SelectedCoverTimestampUs.HasValue)
            {
                string videoPath = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath) && File.Exists(draft.ReplacedVideoPath)
                    ? draft.ReplacedVideoPath
                    : doc.PrimaryPath;
                string dest = Path.Combine(sessionDir, "work_cover.jpg");
                var extractAttempt = await NativeMediaService.TryExtractVideoFrameAsync(
                    videoPath,
                    dest,
                    ImageContainer.Jpeg,
                    draft.SelectedCoverTimestampUs ?? 0L,
                    draft.SelectedCoverFrameIndex ?? -1,
                    metadataSourceImagePath: null,
                    maxDimension: 0,
                    quality: 96,
                    token: token).ConfigureAwait(false);

                if (!extractAttempt.Succeeded || !File.Exists(dest))
                {
                    throw extractAttempt.Failure ?? new InvalidOperationException(
                        extractAttempt.Diagnostic ?? "Failed to extract cover frame for external edit.");
                }
                return dest;
            }

            throw new InvalidOperationException("No cover image is available for external edit on a standalone video without a selected cover.");
        }

        if (!doc.IsLivePhoto)
        {
            string ext = NormalizeImageExt(Path.GetExtension(doc.PrimaryPath));
            string dest = Path.Combine(sessionDir, "work_cover" + ext);
            File.Copy(doc.PrimaryPath, dest, overwrite: true);
            return dest;
        }

        var prep = await ExtractNeutralBundleAsync(doc, token).ConfigureAwait(false);
        using (prep.Workspace)
        {
            if (draft.SelectedCoverFrameIndex.HasValue || draft.SelectedCoverTimestampUs.HasValue)
            {
                string videoPath = ResolveBundleVideoPath(doc, prep.Bundle);
                ImageContainer imgContainer = doc.ImageContainer == ImageContainer.Heic ? ImageContainer.Heic : ImageContainer.Jpeg;
                string ext = imgContainer == ImageContainer.Heic ? ".heic" : ".jpg";
                string dest = Path.Combine(sessionDir, "work_cover" + ext);

                var extractAttempt = await NativeMediaService.TryExtractVideoFrameAsync(
                    videoPath,
                    dest,
                    imgContainer,
                    draft.SelectedCoverTimestampUs ?? 0L,
                    draft.SelectedCoverFrameIndex ?? -1,
                    metadataSourceImagePath: doc.PrimaryPath,
                    maxDimension: 0,
                    quality: 96,
                    token: token).ConfigureAwait(false);

                if (!extractAttempt.Succeeded || !File.Exists(dest))
                {
                    throw extractAttempt.Failure ?? new InvalidOperationException(
                        extractAttempt.Diagnostic ?? "Failed to extract cover frame for external edit.");
                }
                return dest;
            }

            if (prep.Bundle.PrimaryImage is { Path: { Length: > 0 } cleanPrimary } && File.Exists(cleanPrimary))
            {
                string ext = NormalizeImageExt(Path.GetExtension(cleanPrimary));
                string dest = Path.Combine(sessionDir, "work_cover" + ext);
                File.Copy(cleanPrimary, dest, overwrite: true);
                return dest;
            }

            throw new InvalidDataException("Prepared neutral bundle did not produce a clean primary image.");
        }
    }

    private static async Task<string> MaterializeVideoWorkingFileAsync(
        EditDocument doc,
        EditDraftState draft,
        string sessionDir,
        CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(draft.ReplacedVideoPath) && File.Exists(draft.ReplacedVideoPath))
        {
            string ext = NormalizeVideoExt(Path.GetExtension(draft.ReplacedVideoPath));
            string dest = Path.Combine(sessionDir, "work_video" + ext);
            File.Copy(draft.ReplacedVideoPath, dest, overwrite: true);
            return dest;
        }

        if (!string.IsNullOrWhiteSpace(doc.MotionPath) && File.Exists(doc.MotionPath))
        {
            string ext = NormalizeVideoExt(Path.GetExtension(doc.MotionPath));
            string dest = Path.Combine(sessionDir, "work_video" + ext);
            File.Copy(doc.MotionPath, dest, overwrite: true);
            return dest;
        }

        if (doc.MediaKind == EditMediaKind.Video && File.Exists(doc.PrimaryPath))
        {
            string ext = NormalizeVideoExt(Path.GetExtension(doc.PrimaryPath));
            string dest = Path.Combine(sessionDir, "work_video" + ext);
            File.Copy(doc.PrimaryPath, dest, overwrite: true);
            return dest;
        }

        var prep = await ExtractNeutralBundleAsync(doc, token).ConfigureAwait(false);
        using (prep.Workspace)
        {
            string videoPath = ResolveBundleVideoPath(doc, prep.Bundle);
            string ext = NormalizeVideoExt(Path.GetExtension(videoPath));
            string dest = Path.Combine(sessionDir, "work_video" + ext);
            File.Copy(videoPath, dest, overwrite: true);
            return dest;
        }
    }

    private static async Task<string> MaterializeSingleFrameWorkingFileAsync(
        ExternalEditPrepareRequest request,
        string sessionDir,
        CancellationToken token)
    {
        var doc = request.Document;
        var draft = request.Draft;
        int frameIndex = request.FrameIndex!.Value;
        string? existingFrame = request.FrameImagePath;
        if (string.IsNullOrWhiteSpace(existingFrame) && string.IsNullOrWhiteSpace(request.FrameVideoPath))
            draft.ExternallyEditedFrames.TryGetValue(frameIndex, out existingFrame);
        if (!string.IsNullOrWhiteSpace(existingFrame) && File.Exists(existingFrame))
        {
            string ext = NormalizeImageExt(Path.GetExtension(existingFrame));
            string existingDest = Path.Combine(sessionDir, $"work_frame_{frameIndex:D6}{ext}");
            File.Copy(existingFrame, existingDest, overwrite: true);
            return existingDest;
        }

        MediaWorkspace? tempWorkspace = null;
        try
        {
            string videoPath;
            if (!string.IsNullOrWhiteSpace(request.FrameVideoPath))
            {
                videoPath = request.FrameVideoPath;
            }
            else if (!string.IsNullOrWhiteSpace(draft.ReplacedVideoPath) && File.Exists(draft.ReplacedVideoPath))
            {
                videoPath = draft.ReplacedVideoPath;
            }
            else if (!string.IsNullOrWhiteSpace(doc.MotionPath) && File.Exists(doc.MotionPath))
            {
                videoPath = doc.MotionPath;
            }
            else if (doc.MediaKind == EditMediaKind.Video && File.Exists(doc.PrimaryPath))
            {
                videoPath = doc.PrimaryPath;
            }
            else
            {
                var prep = await ExtractNeutralBundleAsync(doc, token).ConfigureAwait(false);
                tempWorkspace = prep.Workspace;
                videoPath = ResolveBundleVideoPath(doc, prep.Bundle);
            }

            string dest = Path.Combine(sessionDir, $"work_frame_{frameIndex:D6}.jpg");
            string? metadataImage = doc.MediaKind == EditMediaKind.Video ? null : doc.PrimaryPath;
            var extractAttempt = await NativeMediaService.TryExtractVideoFrameAsync(
                videoPath,
                dest,
                ImageContainer.Jpeg,
                targetPtsUs: request.FrameVideoTimeUs,
                targetFrameIndex: request.FrameVideoPath is null ? frameIndex : -1,
                metadataSourceImagePath: metadataImage,
                maxDimension: 0,
                quality: 96,
                token: token).ConfigureAwait(false);

            if (!extractAttempt.Succeeded || !File.Exists(dest))
            {
                throw extractAttempt.Failure ?? new InvalidOperationException(
                    extractAttempt.Diagnostic ?? $"Failed to extract frame #{frameIndex} for external edit.");
            }
            return dest;
        }
        finally
        {
            tempWorkspace?.Dispose();
        }
    }

    private static async Task<(MediaWorkspace Workspace, NeutralMediaBundle Bundle)> ExtractNeutralBundleAsync(
        EditDocument doc,
        CancellationToken token)
    {
        var wsAttempt = MediaWorkspace.TryCreate(token);
        if (wsAttempt.Failure is { } wsFailure)
            throw wsFailure;

        var workspace = wsAttempt.Workspace!;
        try
        {
            var req = SplitMediaRequirements.Get(SplitMediaFormat.KeepSource) with
            {
                KeepVideoStabilizationEdges = true,
                UnspecifiedImageOrientationHandling = UnspecifiedImageOrientationHandling.UseStoredPixels,
                PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration()
            };

            var attempt = await new NeutralMediaService().TryCreateNeutralBundleAsync(
                doc.PrimaryPath,
                doc.MotionPath,
                workspace,
                req,
                PreservationPolicy.BestEffort,
                token).ConfigureAwait(false);

            if (!attempt.Succeeded || attempt.Bundle is null)
            {
                throw attempt.Failure ?? new InvalidDataException(
                    "Failed to unpack neutral media bundle for external edit.");
            }

            return (workspace, attempt.Bundle);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    private static string ResolveBundleVideoPath(EditDocument doc, NeutralMediaBundle bundle)
    {
        if (bundle.MotionVideo is { Path: { Length: > 0 } p } && File.Exists(p))
            return p;
        if (!string.IsNullOrWhiteSpace(doc.MotionPath) && File.Exists(doc.MotionPath))
            return doc.MotionPath;
        throw new InvalidDataException("Prepared neutral bundle did not produce a clean motion video.");
    }

    private static string NormalizeImageExt(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return ".jpg";
        if (ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)) return ".heic";
        return ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();
    }

    private static string NormalizeVideoExt(string? ext)
    {
        if (string.IsNullOrWhiteSpace(ext)) return ".mp4";
        return ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant();
    }
}
