using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Models;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Media;

/// <summary>
/// Resolves Live Photo metadata (paired or single-file embedded motion video) via Native SourceInspector
/// and extracts single-file embedded videos into a session-scoped temp cache for zero-reextract replay.
/// </summary>
public static class LiveMediaSourceResolver
{
    private const int MaxProbeCacheEntries = 1024;
    private const int MaxExtractedVideoEntries = 24;

    private static readonly string SessionTempRoot = Path.Combine(PreviewTempFiles.CurrentSession, "live-preview");

    private static readonly ConcurrentDictionary<string, string> ExtractedVideoCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentQueue<string> ExtractedVideoOrder = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<string?>>> InFlightExtractions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, LiveProbeInfo> ProbeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Lazy<Task<LiveProbeInfo>>> InFlightProbes = new(StringComparer.OrdinalIgnoreCase);

    public sealed record LiveProbeInfo(bool IsLivePhoto, long AppendedVideoLength, string? PairedVideoPath);

    public static async Task<LiveProbeInfo> ProbeAsync(string mediaPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath) || MediaFileClassifier.IsVideoFile(mediaPath))
            return new LiveProbeInfo(false, 0, null);

        // A photo's sidecars can arrive or be replaced independently of the photo.
        string cacheKey = string.Join("|", BuildFileStampKey(mediaPath),
            BuildFileStampKey(Path.ChangeExtension(mediaPath, ".mov")),
            BuildFileStampKey(Path.ChangeExtension(mediaPath, ".mp4")));
        if (ProbeCache.TryGetValue(cacheKey, out LiveProbeInfo? cached))
            return cached;

        ct.ThrowIfCancellationRequested();

        Task<LiveProbeInfo> probeTask = InFlightProbes.GetOrAdd(cacheKey,
            _ => new Lazy<Task<LiveProbeInfo>>(() => ProbeCoreAsync(mediaPath, cacheKey))).Value;
        return await probeTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private static async Task<LiveProbeInfo> ProbeCoreAsync(string mediaPath, string cacheKey)
    {
        try
        {
            // 1. Check same-directory paired video candidate (.mov / .mp4) confirmed by SourceInspector
            string? pairedVideo = await FindConfirmedPairedVideoAsync(mediaPath, CancellationToken.None).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(pairedVideo))
            {
                var info = new LiveProbeInfo(true, 0, pairedVideo);
                StoreProbeCache(cacheKey, info);
                return info;
            }

            // 2. Inspect single-file embedded motion video via Native SourceInspector
            try
            {
                var facts = await new SourceInspector().InspectAsync(mediaPath, null, CancellationToken.None).ConfigureAwait(false);
                if (facts.MotionVideo is { IsPresent: true, SourceIndex: 0 } video && video.ByteLength > 0)
                {
                    var info = new LiveProbeInfo(true, video.ByteLength, null);
                    StoreProbeCache(cacheKey, info);
                    return info;
                }
            }
            catch
            {
                // Inspection failure does not fabricate a live video.
            }

            var notLive = new LiveProbeInfo(false, 0, null);
            StoreProbeCache(cacheKey, notLive);
            return notLive;
        }
        finally
        {
            InFlightProbes.TryRemove(cacheKey, out _);
        }
    }

    private static void StoreProbeCache(string cacheKey, LiveProbeInfo info)
    {
        if (ProbeCache.Count >= MaxProbeCacheEntries)
            ProbeCache.Clear();
        ProbeCache[cacheKey] = info;
    }

    public static async Task<string?> ResolvePlayableVideoPathAsync(LightboxItem item, CancellationToken ct = default)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.ImagePath))
            return null;

        if (item.IsPureVideo)
            return File.Exists(item.ImagePath) ? item.ImagePath : null;

        if (!string.IsNullOrWhiteSpace(item.VideoPath) && File.Exists(item.VideoPath))
            return item.VideoPath;

        // Ensure we check ProbeCache for paired dual-file videos (where AppendedVideoLength == 0)
        // as well as embedded single-file Live Photos.
        if (item.AppendedVideoLength <= 0)
        {
            LiveProbeInfo probed = await ProbeAsync(item.ImagePath, ct).ConfigureAwait(false);
            if (!probed.IsLivePhoto)
                return null;
            if (!string.IsNullOrWhiteSpace(probed.PairedVideoPath) && File.Exists(probed.PairedVideoPath))
                return probed.PairedVideoPath;
            item.AppendedVideoLength = probed.AppendedVideoLength;
            item.IsLivePhoto = true;
        }

        string stampKey = BuildFileStampKey(item.ImagePath);
        if (ExtractedVideoCache.TryGetValue(stampKey, out string? cachedPath) && File.Exists(cachedPath))
            return cachedPath;

        Task<string?> task = InFlightExtractions.GetOrAdd(stampKey,
            _ => new Lazy<Task<string?>>(() => ExtractEmbeddedCoreAsync(item.ImagePath, stampKey))).Value;
        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public static async Task<IReadOnlyList<LightboxItem>> BuildItemsFromPathsAsync(
        IEnumerable<string> paths,
        bool detectEmbeddedLive = false,
        CancellationToken ct = default)
    {
        string[] distinct = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && MediaFileClassifier.IsSupportedMediaFile(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (distinct.Length == 0)
            return [];

        // Group same-directory paired image + video into single Live Photo entries when both exist in the set
        var videoLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in distinct)
        {
            if (MediaFileClassifier.IsVideoFile(p))
            {
                string stem = GetDirectoryStemKey(p);
                videoLookup.TryAdd(stem, p);
            }
        }

        var consumedVideos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<LightboxItem>(distinct.Length);

        foreach (string p in distinct)
        {
            if (MediaFileClassifier.IsVideoFile(p))
                continue;

            string? pairedVideo = null;
            if (videoLookup.TryGetValue(GetDirectoryStemKey(p), out string? candidateVideo))
            {
                pairedVideo = candidateVideo;
                consumedVideos.Add(candidateVideo);
            }

            items.Add(new LightboxItem
            {
                ImagePath = p,
                VideoPath = pairedVideo
            });
        }

        // Remaining standalone videos
        foreach (string p in distinct)
        {
            if (MediaFileClassifier.IsVideoFile(p) && !consumedVideos.Contains(p))
            {
                items.Add(new LightboxItem { ImagePath = p });
            }
        }

        if (detectEmbeddedLive)
        {
            using var sem = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
            var probeTasks = items
                .Where(i => !i.IsPureVideo && string.IsNullOrWhiteSpace(i.VideoPath))
                .Select(async item =>
                {
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        LiveProbeInfo info = await ProbeAsync(item.ImagePath, ct).ConfigureAwait(false);
                        if (info.IsLivePhoto)
                        {
                            item.AppendedVideoLength = info.AppendedVideoLength;
                            item.IsLivePhoto = true;
                        }
                    }
                    finally
                    {
                        sem.Release();
                    }
                });
            await Task.WhenAll(probeTasks).ConfigureAwait(false);
        }

        return items;
    }

    public static void CleanupSessionTempFiles()
    {
        ExtractedVideoCache.Clear();
        while (ExtractedVideoOrder.TryDequeue(out _)) { }
        ProbeCache.Clear();
        try
        {
            if (Directory.Exists(SessionTempRoot))
                Directory.Delete(SessionTempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup on shutdown.
        }
    }

    private static async Task<string?> ExtractEmbeddedCoreAsync(string imagePath, string stampKey)
    {
        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("LivePreviewExtract");
        string? itemDir = null;
        try
        {
            if (lease == null) return null;
            itemDir = Path.Combine(SessionTempRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(itemDir);

            string? extracted = await CoverChangeService.ExtractEmbeddedVideoForPreviewAsync(
                imagePath,
                LivePhotoProtocolType.Unknown,
                itemDir,
                work.Token).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(extracted) && File.Exists(extracted))
            {
                ExtractedVideoCache[stampKey] = extracted;
                ExtractedVideoOrder.Enqueue(stampKey);
                while (ExtractedVideoCache.Count > MaxExtractedVideoEntries && ExtractedVideoOrder.TryDequeue(out string? oldKey))
                {
                    if (!string.Equals(oldKey, stampKey, StringComparison.OrdinalIgnoreCase) &&
                        ExtractedVideoCache.TryRemove(oldKey, out string? oldPath))
                    {
                        TryDeleteDir(Path.GetDirectoryName(oldPath) ?? string.Empty);
                    }
                }
                return extracted;
            }

            TryDeleteDir(itemDir);
            return null;
        }
        catch
        {
            if (itemDir != null) TryDeleteDir(itemDir);
            return null;
        }
        finally
        {
            InFlightExtractions.TryRemove(stampKey, out _);
        }
    }

    private static async Task<string?> FindConfirmedPairedVideoAsync(string imagePath, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(imagePath);
        if (string.IsNullOrEmpty(dir)) return null;
        string baseName = Path.GetFileNameWithoutExtension(imagePath);

        foreach (string ext in new[] { ".mov", ".mp4" })
        {
            string candidate = Path.Combine(dir, baseName + ext);
            if (!File.Exists(candidate))
                continue;

            try
            {
                var facts = await new SourceInspector().InspectAsync(imagePath, candidate, ct).ConfigureAwait(false);
                if (facts.MotionVideo is { IsPresent: true, SourceIndex: 1 })
                    return candidate;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Continue trying other extensions.
            }
        }

        return null;
    }

    private static string BuildFileStampKey(string path)
    {
        string normalized = ThumbnailCacheKey.NormalizePath(path);
        try
        {
            var fi = new FileInfo(normalized);
            if (!fi.Exists) return normalized;
            return $"{normalized}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}";
        }
        catch
        {
            return normalized;
        }
    }

    private static string GetDirectoryStemKey(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(path);
        return Path.Combine(dir, stem);
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}
