using System;
using System.Collections.Concurrent;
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

    private readonly string _sessionDir;
    private readonly ConcurrentDictionary<string, string> _hashToPath = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private CancellationTokenSource? _bgCts;
    private string? _inFlightHash;
    private Task<string?>? _inFlightTask;
    private bool _isRendering;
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

    public static bool NeedsProxy(EditDraftState draft, EditDocument? document)
    {
        return draft.HasModifiedTimelineClips(document);
    }

    public static string ComputeEdlHash(string sourceVideoPath, EditDraftState draft)
    {
        var sb = new StringBuilder(512);
        sb.Append("v4|src=").Append(sourceVideoPath.ToLowerInvariant());
        try
        {
            var fi = new FileInfo(sourceVideoPath);
            if (fi.Exists)
                sb.Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks);
        }
        catch { }

        sb.Append("|V[");
        foreach (var vc in draft.VideoClips)
        {
            sb.Append((int)vc.Kind).Append(',')
              .Append(vc.SourceStartUs).Append(',')
              .Append(vc.SourceEndUs).Append(',')
              .Append(vc.FreezeSourceFrameIndex).Append(',')
              .Append(vc.AssetPath?.ToLowerInvariant() ?? string.Empty).Append(',')
              .Append(vc.DisplayImagePath?.ToLowerInvariant() ?? string.Empty).Append(';');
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
              .Append(ac.VolumePercent).Append(',')
              .Append(ac.AssetPath?.ToLowerInvariant() ?? string.Empty).Append(';');
        }
        sb.Append("]|E[");
        foreach (var kv in draft.ExternallyEditedFrames.OrderBy(k => k.Key))
        {
            sb.Append(kv.Key).Append('=').Append(kv.Value.ToLowerInvariant()).Append(';');
        }
        sb.Append(']');

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hashBytes)[..24];
    }

    public bool TryGetCachedProxy(string sourceVideoPath, EditDraftState draft, out string? proxyPath)
    {
        string hash = ComputeEdlHash(sourceVideoPath, draft);
        if (_hashToPath.TryGetValue(hash, out string? path) && File.Exists(path))
        {
            proxyPath = path;
            return true;
        }
        proxyPath = null;
        return false;
    }

    /// <summary>
    /// 剪辑状态变化后触发后台防抖预渲染（若命中缓存则零耗时直接返回）。
    /// </summary>
    public void ScheduleBackgroundRender(string sourceVideoPath, EditDraftState draft, EditDocument? document)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
            return;

        if (!NeedsProxy(draft, document))
        {
            CancelInFlight();
            return;
        }

        string hash = ComputeEdlHash(sourceVideoPath, draft);
        if (_hashToPath.TryGetValue(hash, out string? existing) && File.Exists(existing))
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

            _bgCts?.Cancel();
            _bgCts?.Dispose();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(BatchWorkCoordinator.Instance.Work.Token);
            _bgCts = cts;
            _inFlightHash = hash;
            _inFlightTask = RenderCoreAsync(sourceVideoPath, draft, hash, debounce: true, cts.Token);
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
        if (_disposed || string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath))
            return null;

        if (!NeedsProxy(draft, document))
            return sourceVideoPath;

        string hash = ComputeEdlHash(sourceVideoPath, draft);
        if (_hashToPath.TryGetValue(hash, out string? cached) && File.Exists(cached))
            return cached;

        Task<string?> task;
        lock (_gate)
        {
            if (_disposed) return null;
            if (_inFlightHash == hash && _inFlightTask != null && !_inFlightTask.IsCompleted)
            {
                task = _inFlightTask;
            }
            else
            {
                _bgCts?.Cancel();
                _bgCts?.Dispose();
                var cts = CancellationTokenSource.CreateLinkedTokenSource(BatchWorkCoordinator.Instance.Work.Token);
                _bgCts = cts;
                _inFlightHash = hash;
                task = RenderCoreAsync(sourceVideoPath, draft, hash, debounce: false, cts.Token);
                _inFlightTask = task;
            }
        }

        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<string?> RenderCoreAsync(
        string sourceVideoPath,
        EditDraftState draft,
        string hash,
        bool debounce,
        CancellationToken ct)
    {
        using var lease = BatchWorkCoordinator.Instance.Work.TryBegin("TimelinePreview");
        try
        {
            if (lease == null) return null;
            if (debounce)
                await Task.Delay(DebounceMs, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
                return null;

            if (_hashToPath.TryGetValue(hash, out string? hit) && File.Exists(hit))
                return hit;

            SetRenderingState(true);
            Directory.CreateDirectory(_sessionDir);

            string finalPath = Path.Combine(_sessionDir, $"proxy_{hash}.mp4");
            string tempPath = Path.Combine(_sessionDir, $"proxy_{hash}_{Guid.NewGuid():N}.tmp.mp4");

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
                TrimEndUs = 0L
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
                TryDeleteFileQuietly(tempPath);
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
                    TryDeleteFileQuietly(tempPath);
                    return null;
                }
                TryDeleteFileQuietly(tempPath);
            }

            _hashToPath[hash] = finalPath;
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
            lock (_gate)
            {
                if (_inFlightHash == hash)
                {
                    _inFlightHash = null;
                    _inFlightTask = null;
                    SetRenderingStateLocked(false);
                }
            }
        }
    }

    public void CancelInFlight()
    {
        lock (_gate)
        {
            _bgCts?.Cancel();
            _bgCts?.Dispose();
            _bgCts = null;
            _inFlightHash = null;
            _inFlightTask = null;
            SetRenderingStateLocked(false);
        }
    }

    public void ResetSession()
    {
        CancelInFlight();
        _hashToPath.Clear();
        TryDeleteDirectoryQuietly(_sessionDir);
    }

    private void SetRenderingState(bool rendering)
    {
        lock (_gate)
            SetRenderingStateLocked(rendering);
    }

    private void SetRenderingStateLocked(bool rendering)
    {
        if (_isRendering == rendering) return;
        _isRendering = rendering;
        RenderingStateChanged?.Invoke(rendering);
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectoryQuietly(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ResetSession();
    }
}
