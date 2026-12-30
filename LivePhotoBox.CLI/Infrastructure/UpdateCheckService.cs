/*
 * UpdateCheckService.cs
 *
 * 更新检查共享服务：检查 GitHub 是否有新版本。
 *
 *   - update-check 与 info 复用同一套联网逻辑
 *   - 默认 GitHub API，可用环境变量 LPB_GITHUB_RELEASES_API_URL 覆盖
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LivePhotoBox.Services;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Cli.Infrastructure
{
    internal static class UpdateCheckService
    {
        private const string ReleasesApiUrl = "https://api.github.com/repos/lengxiqwq/live-photo-box/releases";
        private const string CredentialTargetName = "LivePhotoBox:GitHubApiToken";
        public const string ReleasesPageUrl =
            "https://github.com/lengxiqwq/live-photo-box/releases";

        private static readonly HttpClient _http = CreateHttpClient();
        private static readonly object _cacheLock = new();
        private const int MaxCacheEntries = 8;
        private const long MaxCacheFileBytes = 8L * 1024 * 1024;
        private const int MaxCachedPayloadChars = 4 * 1024 * 1024;
        private static readonly string DefaultUpdateCachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LivePhotoBox",
            "update-cache.json");

        private sealed class UpdateCacheStore
        {
            [JsonPropertyName("entries")]
            public Dictionary<string, UpdateCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class UpdateCacheEntry
        {
            [JsonPropertyName("etag")]
            public string? Etag { get; set; }

            [JsonPropertyName("fetchedAtUtc")]
            public DateTimeOffset FetchedAtUtc { get; set; }

            [JsonPropertyName("payloadJson")]
            public string PayloadJson { get; set; } = string.Empty;
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            })
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("livephotobox-cli");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        // 最近一次网络请求失败的原因（仅单进程 CLI 使用，无并发问题）
        private static string? _lastFetchError;

        /// <summary>GitHub Release 资产（zip / setup.exe）。</summary>
        public sealed record GitHubAsset(string Name, long Size, string BrowserDownloadUrl, string? Digest);

        /// <summary>GitHub 最新 Release 摘要（版本 + 资产列表）。</summary>
        public sealed class LatestRelease
        {
            public required string TagName { get; init; }
            public required string Version { get; init; }
            public required IReadOnlyList<GitHubAsset> Assets { get; init; }
        }

        /// <summary>最近一次网络请求失败的原因，供调用方展示。</summary>
        public static string? LastFetchError => _lastFetchError;

        /// <summary>
        /// 打印手动下载链接行（单行、无缩进、与状态行对齐）。
        /// 只在自动更新走不通时展示（检查失败 / 无对应包 / 下载失败）；
        /// 检查成功路径不展示，保持输出干净。
        /// </summary>
        public static void PrintManualDownload()
        {
            Console.WriteLine($"Manual download: {ReleasesPageUrl}");
        }

        private const string CheckPrefix = "Checking GitHub ... ";

        // 交互终端可 \r 原地重写；重定向/管道不行（会产生 \r 字符污染输出）
        private static bool CanRewriteLine => !Console.IsOutputRedirected;

        // 最近一次检查行的可见长度，用于状态覆盖时精确清掉残留的 "retry N/M"
        private static int _checkLineLen;

        /// <summary>开始检查：interactive 先打印前缀占位；redirected 静默（等最终状态打完整行）。</summary>
        public static void BeginCheck()
        {
            if (CanRewriteLine)
                Console.Write(CheckPrefix);
        }

        /// <summary>输出"Checking GitHub ... &lt;status&gt;"整行。interactive 时 \r 重写；redirected 时打完整行。</summary>
        public static void WriteCheckStatus(string status, ConsoleColor color)
            => WriteCheckStatusCore(status, () => CliConsole.Write(status, color));

        /// <summary>RGB 颜色重载（如 CliConsole.Notice）。</summary>
        public static void WriteCheckStatus(string status, (int R, int G, int B) rgb)
            => WriteCheckStatusCore(status, () => CliConsole.Write(status, rgb));

        private static void WriteCheckStatusCore(string status, Action writeStatus)
        {
            if (CanRewriteLine)
            {
                Console.Write("\r" + CheckPrefix);
                writeStatus();
                // 精确清掉可能残留的 "retry N/M"（按上一次行长度补空格）
                var pad = Math.Max(0, _checkLineLen - CheckPrefix.Length - status.Length);
                if (pad > 0) Console.Write(new string(' ', pad));
                Console.WriteLine();
            }
            else
            {
                Console.Write(CheckPrefix);
                writeStatus();
                Console.WriteLine();
            }
        }

        /// <summary>重试反馈：interactive 覆盖整行；redirected 静默（不在 CI 日志刷重试噪音）。</summary>
        public static void WriteCheckRetry(int retryNumber, int maxAttempts)
        {
            if (CanRewriteLine)
            {
                var text = $"retry {retryNumber}/{maxAttempts}   ";
                _checkLineLen = CheckPrefix.Length + text.Length;
                Console.Write($"\r{CheckPrefix}{text}");
            }
        }

        public sealed class Result
        {
            public required string CurrentVersion { get; init; }
            // Ok=false 表示网络失败，ErrorMessage 为原因
            public bool Ok { get; init; }
            public string? ErrorMessage { get; init; }
            public CliInstallChannel Channel { get; init; } = CliInstallChannel.PortableCli;
            // true 表示当前副本由 WinGet 安装管理，内置更新应禁用
            public bool ManagedByWinget { get; init; }
            // 版本号能否解析（非常规版本号时回退为 Latest release 分支）
            public bool VersionParsed { get; init; }
            public string? LatestTag { get; init; }
            public string? LatestVersion { get; init; }
            // <0 有新版本；0 最新；>0 预发布/超前
            public int Comparison { get; init; }
        }

        public static async Task<Result> CheckAsync(Action<int, int>? onRetry = null, CancellationToken ct = default)
        {
            var current = VersionInfo.GetDisplayVersion();

            // WinGet / Scoop / Store 管理不短路：检查照常联网、版本照常对比，
            // 仅标记渠道供上层在"有新版本"时给出对应包管理器指令（不自更新）
            var channel = InstallChannelDetector.GetChannel();
            var managedByWinget = channel == CliInstallChannel.WinGet;

            var release = await FetchLatestReleaseAsync(onRetry: onRetry, ct: ct);
            if (release is null)
            {
                return new Result { CurrentVersion = current, Channel = channel, ManagedByWinget = managedByWinget, ErrorMessage = _lastFetchError ?? "network error" };
            }

            var parsed = TryCompare(current, release.Version, out var comparison);

            return new Result
            {
                CurrentVersion = current,
                Ok = true,
                Channel = channel,
                ManagedByWinget = managedByWinget,
                VersionParsed = parsed,
                LatestTag = release.TagName,
                LatestVersion = release.Version,
                Comparison = comparison
            };
        }

        /// <summary>
        /// 获取 GitHub 最新 Release（含资产列表）。网络失败返回 null，原因见 <see cref="LastFetchError"/>。
        /// </summary>
        public static async Task<LatestRelease?> FetchLatestReleaseAsync(
            int maxAttempts = 3,
            Action<int, int>? onRetry = null,
            bool includeBeta = true,
            string? requestedTag = null,
            CancellationToken ct = default,
            HttpMessageInvoker? customInvoker = null,
            string? requestUrlOverride = null,
            string? cacheFilePath = null)
        {
            string? debugOverride = null;
#if DEBUG
            debugOverride = Environment.GetEnvironmentVariable("LPB_GITHUB_RELEASES_API_URL");
#endif
            string requestUrl = !string.IsNullOrWhiteSpace(requestUrlOverride)
                ? requestUrlOverride
                : (!string.IsNullOrWhiteSpace(debugOverride)
                    ? debugOverride
                    : ReleasesApiUrl + (includeBeta ? "?per_page=100" : "/latest"));
            string? effectiveCachePath = cacheFilePath ??
                (customInvoker == null && string.IsNullOrWhiteSpace(requestUrlOverride) && string.IsNullOrWhiteSpace(debugOverride)
                    ? DefaultUpdateCachePath
                    : null);
            HttpMessageInvoker invoker = customInvoker ?? _http;
            UpdateCacheEntry? cached = effectiveCachePath != null ? TryReadCacheEntry(effectiveCachePath, requestUrl) : null;
            string? token = TryReadGitHubToken();
            bool retriedAfterCorruptCache = false;
            string json;
            string? responseEtag = null;
            for (var attempt = 1; ; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
                    if (!string.IsNullOrWhiteSpace(token) &&
                        Uri.TryCreate(requestUrl, UriKind.Absolute, out var uri) &&
                        uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                        uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    }

                    if (cached is { PayloadJson.Length: > 0 } &&
                        !string.IsNullOrWhiteSpace(cached.Etag) &&
                        EntityTagHeaderValue.TryParse(cached.Etag, out var parsedEtag))
                    {
                        request.Headers.IfNoneMatch.Add(parsedEtag);
                    }

                    using var response = await invoker.SendAsync(request, ct);
                    int statusCode = (int)response.StatusCode;
                    if (response.StatusCode == HttpStatusCode.NotModified && cached is { PayloadJson.Length: > 0 })
                    {
                        if (TryParseLatestRelease(cached.PayloadJson, includeBeta, requestedTag, out var cachedRelease, out var cachedError))
                        {
                            string? updatedEtag = TryGetResponseEtag(response) ?? cached.Etag;
                            if (effectiveCachePath != null)
                                TryWriteCacheEntry(effectiveCachePath, requestUrl, updatedEtag, cached.PayloadJson);
                            if (cachedRelease == null)
                            {
                                _lastFetchError = cachedError ?? "no compatible published release";
                                return null;
                            }
                            return cachedRelease;
                        }

                        // Cached payload is corrupt; evict and immediately perform an unconditional fetch once.
                        cached = null;
                        if (effectiveCachePath != null)
                            TryRemoveCacheEntry(effectiveCachePath, requestUrl);
                        if (!retriedAfterCorruptCache)
                        {
                            retriedAfterCorruptCache = true;
                            attempt--;
                            continue;
                        }
                        _lastFetchError = "invalid response";
                        return null;
                    }
                    bool isRateLimited = statusCode == 429 ||
                        (statusCode == 403 &&
                         response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues) &&
                         string.Equals(remainingValues.FirstOrDefault(), "0", StringComparison.Ordinal));
                    if (isRateLimited)
                    {
                        _lastFetchError = $"rate limited (HTTP {statusCode})";
                        return null;
                    }
                    if (!response.IsSuccessStatusCode)
                    {
                        _lastFetchError = $"HTTP {statusCode}";
                        if (statusCode < 500 || attempt >= maxAttempts)
                            return null;
                    }
                    else
                    {
                        json = await response.Content.ReadAsStringAsync(ct);
                        responseEtag = TryGetResponseEtag(response);
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (HttpRequestException ex)
                {
                    _lastFetchError = DescribeNetworkError(ex);
                    if (attempt >= maxAttempts)
                        return null;
                }
                catch (TaskCanceledException)
                {
                    _lastFetchError = "timeout";
                    if (attempt >= maxAttempts)
                        return null;
                }

                onRetry?.Invoke(attempt + 1, maxAttempts);
                await Task.Delay(attempt * 1000, ct);
            }

            if (!TryParseLatestRelease(json, includeBeta, requestedTag, out var parsed, out var parseError))
            {
                _lastFetchError = parseError ?? "invalid response";
                return null;
            }

            if (effectiveCachePath != null)
                TryWriteCacheEntry(effectiveCachePath, requestUrl, responseEtag, json);

            if (parsed == null)
            {
                _lastFetchError = parseError ?? "no compatible published release";
                return null;
            }

            return parsed;
        }

        private static bool TryParseLatestRelease(
            string json,
            bool includeBeta,
            string? requestedTag,
            out LatestRelease? release,
            out string? error)
        {
            release = null;
            error = null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                JsonElement[] releases = doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement.EnumerateArray().ToArray() : [doc.RootElement];
                string Tag(JsonElement r) => r.TryGetProperty("tag_name", out var value) ? value.GetString() ?? "" : "";
                bool Flag(JsonElement r, string field) => r.TryGetProperty(field, out var value)
                    && value.ValueKind == JsonValueKind.True;
                var selection = ReleaseChannel.SelectLatest(releases.Where(r => r.ValueKind == JsonValueKind.Object)
                    .Select(r => new { Release = r, Tag = Tag(r) })
                    .Where(entry => requestedTag == null || entry.Tag == requestedTag),
                    entry => entry.Tag, entry => Flag(entry.Release, "prerelease"),
                    entry => Flag(entry.Release, "draft"), includeBeta);
                if (selection == null)
                {
                    error = "no compatible published release";
                    return true;
                }
                var root = selection.Release;
                var latestTag = selection.Tag;
                var latestVersion = latestTag.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                    ? latestTag[1..]
                    : latestTag;

                var assets = new List<GitHubAsset>();
                if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in assetsEl.EnumerateArray())
                    {
                        var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        if (name.Length == 0)
                            continue;

                        var size = a.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
                        var url = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() ?? "" : "";

                        string? digest = null;
                        if (a.TryGetProperty("digest", out var d))
                        {
                            var ds = d.GetString();
                            if (!string.IsNullOrWhiteSpace(ds))
                                digest = ds;
                        }

                        assets.Add(new GitHubAsset(name, size, url, digest));
                    }
                }

                release = new LatestRelease
                {
                    TagName = latestTag,
                    Version = latestVersion,
                    Assets = assets
                };
                return true;
            }
            catch (JsonException)
            {
                error = "invalid response";
                return false;
            }
        }

        private static string? TryGetResponseEtag(HttpResponseMessage response)
        {
            if (response.Headers.ETag is { } etag)
                return etag.ToString();
            if (response.Headers.TryGetValues("ETag", out var values))
            {
                foreach (string value in values)
                {
                    if (!string.IsNullOrWhiteSpace(value))
                        return value.Trim();
                }
            }
            return null;
        }

        private static UpdateCacheStore ReadCacheStoreLocked(string cachePath)
        {
            try
            {
                var info = new FileInfo(cachePath);
                if (!info.Exists || info.Length <= 0 || info.Length > MaxCacheFileBytes)
                    return new UpdateCacheStore();

                string raw = File.ReadAllText(cachePath, Encoding.UTF8);
                var store = JsonSerializer.Deserialize<UpdateCacheStore>(raw);
                if (store?.Entries == null)
                    return new UpdateCacheStore();

                var normalized = new Dictionary<string, UpdateCacheEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in store.Entries)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        normalized[kv.Key.Trim()] = kv.Value;
                }
                return new UpdateCacheStore { Entries = normalized };
            }
            catch
            {
                return new UpdateCacheStore();
            }
        }

        private static void WriteCacheStoreLocked(string cachePath, UpdateCacheStore store)
        {
            string? tmpPath = null;
            try
            {
                string? dir = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if (store.Entries.Count > MaxCacheEntries)
                {
                    var trimmed = store.Entries
                        .OrderByDescending(kv => kv.Value.FetchedAtUtc)
                        .Take(MaxCacheEntries)
                        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                    store.Entries = trimmed;
                }

                string serialized = JsonSerializer.Serialize(store);
                tmpPath = $"{cachePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmpPath, serialized, Encoding.UTF8);
                File.Move(tmpPath, cachePath, overwrite: true);
                tmpPath = null;
            }
            catch
            {
                // Best-effort cache persistence; never break update checks on disk errors.
            }
            finally
            {
                if (tmpPath != null)
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }

        private static UpdateCacheEntry? TryReadCacheEntry(string cachePath, string url)
        {
            lock (_cacheLock)
            {
                var store = ReadCacheStoreLocked(cachePath);
                return store.Entries.TryGetValue(url.Trim(), out var entry) ? entry : null;
            }
        }

        private static void TryWriteCacheEntry(string cachePath, string url, string? etag, string payloadJson)
        {
            if (string.IsNullOrEmpty(payloadJson) || payloadJson.Length > MaxCachedPayloadChars)
                return;

            lock (_cacheLock)
            {
                var store = ReadCacheStoreLocked(cachePath);
                store.Entries[url.Trim()] = new UpdateCacheEntry
                {
                    Etag = string.IsNullOrWhiteSpace(etag) ? null : etag.Trim(),
                    FetchedAtUtc = DateTimeOffset.UtcNow,
                    PayloadJson = payloadJson
                };
                WriteCacheStoreLocked(cachePath, store);
            }
        }

        private static void TryRemoveCacheEntry(string cachePath, string url)
        {
            lock (_cacheLock)
            {
                var store = ReadCacheStoreLocked(cachePath);
                if (store.Entries.Remove(url.Trim()))
                    WriteCacheStoreLocked(cachePath, store);
            }
        }

        private static string? TryReadGitHubToken()
        {
            try
            {
                if (WindowsCredentialStore.TryReadSecret(CredentialTargetName, out string? secret) &&
                    !string.IsNullOrWhiteSpace(secret))
                    return secret.Trim();
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 比较两个版本字符串（v 前缀可选）。无法解析时返回 false。
        /// </summary>
        /// <param name="current">当前版本。</param>
        /// <param name="latest">最新版本。</param>
        /// <param name="comparison">&lt;0 有新版本；0 相同；&gt;0 当前更新。</param>
        public static bool TryCompare(string current, string latest, out int comparison)
        {
            if (Version.TryParse(current, out var numeric) && numeric.Revision >= 0)
                current = numeric.ToString(3);
            return ReleaseChannel.TryCompare(current, latest, out comparison);
        }

        // 系统本地化的异常文本（如中文系统的“目标计算机积极拒绝”）不直接透出，
        // 统一映射为固定的英文原因
        private static string DescribeNetworkError(HttpRequestException ex)
        {
            if (ex.InnerException is SocketException sock)
            {
                return sock.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => "connection refused",
                    SocketError.HostNotFound => "host not found",
                    SocketError.TimedOut => "timed out",
                    SocketError.NetworkUnreachable => "network unreachable",
                    _ => "network error"
                };
            }
            return "network error";
        }

        /// <summary>把更新相关的异常翻译成用户能看懂的一句话（网络 / 响应格式 / 其他）。</summary>
        public static string DescribeError(Exception ex)
        {
            if (ex is HttpRequestException or HttpIOException or TaskCanceledException or SocketException)
                return "Cannot reach GitHub (timeout or network error). Check your network connection.";
            if (ex is IOException)
                return "I/O error while reading the update server response.";
            if (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
                return "GitHub returned an unexpected response.";
            return ex.Message;
        }

    }
}
