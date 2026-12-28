/*
 * SelfUpdateService.cs
 *
 * CLI 手动更新服务：检查 → 询问 → 下载校验 → 便携版替换 / 安装版静默重装。
 *
 *   - WinGet 管理的副本不在处理范围（由 winget 负责），直接拒绝
 */

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Cli.Infrastructure
{
    internal static class SelfUpdateService
    {
        private static readonly HttpClient _download = CreateDownloadClient();

        private static HttpClient CreateDownloadClient()
        {
            var client = new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                AllowAutoRedirect = false
            })
            {
                Timeout = TimeSpan.FromMinutes(15)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("livephotobox-cli");
            return client;
        }

        private static async Task<HttpResponseMessage?> SendAllowedDownloadWithRedirectsAsync(
            string initialUrl, long rangeStart, CancellationToken ct)
        {
            if (!Uri.TryCreate(initialUrl, UriKind.Absolute, out Uri? currentUri) || !IsAllowedDownloadUri(currentUri))
                return null;

            for (int hop = 0; hop <= 5; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                if (rangeStart > 0)
                    request.Headers.Range = new RangeHeaderValue(rangeStart, null);

                HttpResponseMessage response = await _download.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                int status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
                {
                    Uri nextUri = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(currentUri, response.Headers.Location);
                    response.Dispose();
                    if (!IsAllowedDownloadUri(nextUri))
                        return null;
                    currentUri = nextUri;
                    continue;
                }

                return response;
            }

            return null;
        }

        private const string TempRootName = "LivePhotoBox_CliUpdate";

        // 主名 + 全部别名：替换前必须等这些进程全部退出
        private static readonly string[] AliasNames =
            { "livephotobox-boot", "livephotobox", "livebox", "lpb", "livephoto", "LivePhotoBox", "LivePhotoBox.Avalonia", "Live Photo Box" };

        private static bool IsAllowedDownloadUri(Uri? uri)
        {
            if (uri is null || !uri.IsAbsoluteUri)
                return false;
#if DEBUG
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LPB_GITHUB_RELEASES_API_URL")) &&
                (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
                return uri.Scheme is "http" or "https";
#endif
            if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                return false;

            string host = uri.Host;
            return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryExtractExpectedSha256(string? digest, out string expectedHash)
        {
            expectedHash = string.Empty;
            if (string.IsNullOrWhiteSpace(digest) ||
                !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                return false;

            string hex = digest.Substring(7).Trim();
            if (hex.Length != 64)
                return false;
            for (int i = 0; i < hex.Length; i++)
            {
                char c = hex[i];
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            expectedHash = hex;
            return true;
        }

        private static bool AllowMissingDigestForLocalDebug()
        {
#if DEBUG
            return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LPB_GITHUB_RELEASES_API_URL"));
#else
            return false;
#endif
        }

        internal static string ClassifyCheckError(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return "NetworkError";
            if (message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
                return "Timeout";
            if (message.Contains("invalid", StringComparison.OrdinalIgnoreCase))
                return "InvalidResponse";
            if (message.Contains("no compatible", StringComparison.OrdinalIgnoreCase))
                return "NoRelease";
            return "NetworkError";
        }

        /// <summary>
        /// 执行手动更新流程，返回进程退出码。
        /// </summary>
        /// <param name="yes">true 时跳过确认提示。</param>
        public static async Task<int> RunAsync(bool yes, string? requestedTag = null, CancellationToken ct = default)
        {
            var baseDir = AppContext.BaseDirectory;

            LogService.Info("[Update] Checking for updates...", LogSource.System);

            // ── 检查阶段：3 次自动重试；耗尽后（交互模式）再给一次 R 重试机会 ──
            UpdateCheckService.LatestRelease? release;
            for (; ; )
            {
                ct.ThrowIfCancellationRequested();
                UpdateCheckService.BeginCheck();
                release = await UpdateCheckService.FetchLatestReleaseAsync(
                    onRetry: UpdateCheckService.WriteCheckRetry,
                    requestedTag: requestedTag,
                    ct: ct);
                if (release is not null) break;

                UpdateCheckService.WriteCheckStatus(
                    $"unreachable ({UpdateCheckService.LastFetchError ?? "network error"})",
                    CliConsole.Error);
                UpdateCheckService.PrintManualDownload();
                InsightsUpload.QueueUpdateEvent("check_failed", errorCode: ClassifyCheckError(UpdateCheckService.LastFetchError));
                LogService.Error(
                    $"[Update] Update check failed: {UpdateCheckService.LastFetchError ?? "network error"}",
                    source: LogSource.System);
                if (yes) return 2;
                if (!PromptRetry()) return 2;
            }
            UpdateCheckService.WriteCheckStatus("OK", CliConsole.Success);

            var current = VersionInfo.GetDisplayVersion();
            if (!UpdateCheckService.TryCompare(current, release.Version, out var cmp))
            {
                CliConsole.WriteLine("Unable to compare versions.", CliConsole.Notice);
                Console.WriteLine($"Latest release: {release.TagName}");
                return 1;
            }

            if (cmp >= 0)
            {
                CliConsole.WriteLine("You are running the latest version.", CliConsole.Notice);
                if (cmp > 0)
                    Console.WriteLine("(This build is newer than the latest stable release.)");
                LogService.Info($"[Update] Already up to date (current v{current}).", LogSource.System);
                return 0;
            }

            // 包管理器 / Microsoft Store 管理的副本：不自下载/自替换，给出对应渠道升级提示
            var channel = InstallChannelDetector.GetChannel();
            if (channel is CliInstallChannel.WinGet or CliInstallChannel.Scoop or CliInstallChannel.MicrosoftStore)
            {
                CliConsole.Write("A newer version is available: ", CliConsole.Notice);
                CliConsole.WriteLine($"v{current} → v{release.Version}", CliConsole.Highlight);
                if (release.TagName.Contains("-beta.", StringComparison.Ordinal))
                {
                    UpdateCheckService.PrintManualDownload();
                    return 0;
                }
                if (channel == CliInstallChannel.WinGet)
                {
                    Console.Write("Update with: ");
                    CliConsole.WriteLine("winget upgrade LengxiQwQ.LivePhotoBox", CliConsole.CommandPurple);
                }
                else if (channel == CliInstallChannel.Scoop)
                {
                    Console.Write("Update with: ");
                    CliConsole.WriteLine("scoop update live-photo-box", CliConsole.CommandPurple);
                }
                else
                {
                    CliConsole.WriteLine("This copy is managed by Microsoft Store. Please update it via Microsoft Store.", CliConsole.Notice);
                }
                LogService.Info($"[Update] {channel}-managed install — skipping self-update (v{current} → v{release.Version}).", LogSource.System);
                return 0;
            }

            var asset = SelectAsset(release, baseDir);
            if (asset is null)
            {
                CliConsole.WriteErrorLine(
                    $"No update package found for this install type in release {release.TagName}.");
                UpdateCheckService.PrintManualDownload();
                return 1;
            }

            if (!Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out Uri? downloadUri) ||
                !IsAllowedDownloadUri(downloadUri))
            {
                CliConsole.WriteErrorLine("Blocked untrusted download URL from release metadata.");
                UpdateCheckService.PrintManualDownload();
                return 1;
            }

            string safeAssetName = Path.GetFileName(asset.Name);
            if (string.IsNullOrWhiteSpace(safeAssetName) || safeAssetName is "." or "..")
            {
                CliConsole.WriteErrorLine("Invalid package filename in release metadata.");
                UpdateCheckService.PrintManualDownload();
                return 1;
            }

            if (!TryExtractExpectedSha256(asset.Digest, out _) && !AllowMissingDigestForLocalDebug())
            {
                CliConsole.WriteErrorLine("Release asset is missing a valid SHA-256 digest; refusing unverified update.");
                UpdateCheckService.PrintManualDownload();
                return 1;
            }

            CliConsole.Write("A newer version is available: ", CliConsole.Notice);
            CliConsole.WriteLine($"v{current} → v{release.Version}", CliConsole.Highlight);
            CliConsole.WriteField("Install type", DescribeInstallType(baseDir), width: 13);
            CliConsole.WriteField("Package", $"{safeAssetName} ({asset.Size / 1024.0 / 1024.0:F1} MB)", width: 13);
            LogService.Info($"[Update] New version available: v{current} → v{release.Version} ({safeAssetName}).", LogSource.System);

            if (!yes)
            {
                // 始终显示问题；管道/CI 无输入（EOF）时安全跳过
                Console.Write("Update now? [Y/n] ");
                var answer = Console.ReadLine();
                if (answer is null)
                {
                    Console.WriteLine();
                    Console.WriteLine("(no interactive input detected — update skipped)");
                    Console.WriteLine();
                    Console.Write("To update automatically: ");
                    CliConsole.WriteLine("lpb update -y", CliConsole.CommandPurple);
                    UpdateCheckService.PrintManualDownload();
                    return 0;
                }
                answer = answer.Trim();
                if (answer.Length > 0 &&
                    !answer.Equals("y", StringComparison.OrdinalIgnoreCase) &&
                    !answer.Equals("yes", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Skipped.");
                    UpdateCheckService.PrintManualDownload();
                    return 0;
                }
            }

            var tempDir = Path.Combine(Path.GetTempPath(), TempRootName, release.Version, Guid.NewGuid().ToString("N"));
            bool keepTempDir = false;
            try
            {
                Directory.CreateDirectory(tempDir);
                var downloadedPath = Path.Combine(tempDir, safeAssetName);

                LogService.Info($"[Update] Downloading {safeAssetName} ({asset.Size / 1024.0 / 1024.0:F1} MB)...", LogSource.System);
                InsightsUpload.QueueUpdateEvent("download_started", targetVersion: release.Version);

                // ── 下载阶段：3 次自动重试 + Range 续传；耗尽后（交互模式）再给 R 机会 ──
                while (!await DownloadAsync(asset, downloadedPath, ct: ct))
                {
                    InsightsUpload.QueueUpdateEvent("download_failed", targetVersion: release.Version, errorCode: "DownloadFailed");
                    CliConsole.WriteErrorLine("Download failed or failed integrity check.");
                    UpdateCheckService.PrintManualDownload();
                    LogService.Error("[Update] Download failed.", source: LogSource.System);
                    if (yes) return 1;
                    if (!PromptRetry()) return 1;
                }

                LogService.Info($"[Update] Download complete: {downloadedPath}", LogSource.System);

                // 安装版：静默重装 setup.exe；便携版：替换脚本（交互模式附着当前终端、-y 静默）
                int installCode = File.Exists(Path.Combine(baseDir, "unins000.exe"))
                    ? LaunchSetup(downloadedPath)
                    : PreparePortableReplace(downloadedPath, baseDir, tempDir, interactive: !yes,
                        currentVersion: current, newVersion: release.Version);
                if (installCode == 0)
                {
                    keepTempDir = true;
                    InsightsUpload.QueueUpdateEvent("install_launched", targetVersion: release.Version);
                }
                return installCode;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ConsoleProgress.ClearBar();
                CliConsole.WriteLine("Update cancelled.", CliConsole.Notice);
                return 130;
            }
            catch (Exception ex)
            {
                var fault = LocalInsights.Describe(ex, "Update");
                InsightsUpload.QueueUpdateEvent("install_failed", targetVersion: release.Version, errorCode: fault.Code, nativeCode: fault.NativeCode);
                LogService.Error($"[Update] Update failed: {ex.Message}", ex, LogSource.System);
                CliConsole.WriteErrorWithHint(
                    $"Error: Update failed. {UpdateCheckService.DescribeError(ex)}",
                    "Try again later, or download the release manually from the GitHub releases page.");
                return 1;
            }
            finally
            {
                if (!keepTempDir)
                    TryDeleteTempDir(tempDir);
            }
        }

        // 安装类型展示：纯 CLI / GUI + CLI 便携包 / 安装版
        private static string DescribeInstallType(string baseDir)
        {
            if (File.Exists(Path.Combine(baseDir, "unins000.exe")))
                return "Installer (Inno Setup, GUI + CLI)";
            if (InstallChannelDetector.IsGuiCoLocated(baseDir))
                return "Portable bundle (GUI + CLI)";
            return "Portable CLI-only";
        }

        // 按安装类型选择资产：安装版 setup.exe；GUI 便携包 portable.zip；其余 cli.zip
        private static UpdateCheckService.GitHubAsset? SelectAsset(
            UpdateCheckService.LatestRelease release, string baseDir)
        {
            var suffix = File.Exists(Path.Combine(baseDir, "unins000.exe"))
                ? "-setup.exe"
                : InstallChannelDetector.IsGuiCoLocated(baseDir)
                    ? "-portable.zip"
                    : "-cli.zip";

            foreach (var a in release.Assets)
            {
                if (a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return a;
            }
            foreach (var a in release.Assets)
            {
                if (a.Name.Contains(suffix, StringComparison.OrdinalIgnoreCase))
                    return a;
            }
            return null;
        }

        // 下载单个资产：3 次尝试 + HTTP Range 续传 + 整文件 SHA256 校验。
        // 中途断流保留部分文件供下次续传；大小/digest 不符删掉部分文件强制整下。
        private static async Task<bool> DownloadAsync(
            UpdateCheckService.GitHubAsset asset, string destPath, int maxAttempts = 3, CancellationToken ct = default)
        {
            ConsoleProgress.Begin("Downloading");

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                // 上次尝试留下的部分文件（中途断流保留；损坏已删）
                var existing = (attempt > 1 && File.Exists(destPath)) ? new FileInfo(destPath).Length : 0L;

                // 残留大于预期大小 → 损坏，立即删除重下
                if (existing > 0 && asset.Size > 0 && existing > asset.Size)
                {
                    TryDeletePartial(destPath);
                    existing = 0;
                }

                // 部分文件已等于完整大小（最后一字节后崩溃）：本地验 digest 即可，不再发 HTTP
                if (existing > 0 && asset.Size > 0 && existing == asset.Size)
                {
                    if (VerifyWholeFile(asset, destPath))
                    {
                        ConsoleProgress.Finish("Downloaded");
                        return true;
                    }
                    TryDeletePartial(destPath);
                    existing = 0;
                }

                try
                {
                    using var response = await SendAllowedDownloadWithRedirectsAsync(asset.BrowserDownloadUrl, existing, ct);
                    if (response is null)
                    {
                        ConsoleProgress.ClearBar();
                        LogService.Error("[Update] Blocked redirect to untrusted download host or too many redirects.", source: LogSource.System);
                        return false;
                    }

                    if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        TryDeletePartial(destPath);
                        if (await EndAttempt(attempt, maxAttempts, ct)) return false;
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        if (await EndAttempt(attempt, maxAttempts, ct)) return false;
                        continue;
                    }

                    // Range 被服务器忽略 → 从头重下
                    if (existing > 0 && response.StatusCode == HttpStatusCode.OK)
                        existing = 0;

                    // 206 但 Content-Range 总长与 asset.Size 不符 → 判损坏
                    if (existing > 0 && response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var total = response.Content.Headers.ContentRange?.Length;
                        if (asset.Size > 0 && total is long t && t != asset.Size)
                        {
                            TryDeletePartial(destPath);
                            if (await EndAttempt(attempt, maxAttempts, ct)) return false;
                            continue;
                        }
                    }

                    var expected = asset.Size > 0
                        ? asset.Size
                        : (response.Content.Headers.ContentLength ?? 0);

                    if (await StreamToFileAsync(asset, response, destPath, existing, expected, ct))
                    {
                        ConsoleProgress.Finish("Downloaded");
                        return true;
                    }
                    // StreamToFileAsync 内部已先释放句柄再删损坏部分
                    if (await EndAttempt(attempt, maxAttempts, ct)) return false;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    ConsoleProgress.ClearBar();
                    throw;
                }
                catch (Exception ex) when (ex is HttpRequestException or HttpIOException
                                            or IOException or TaskCanceledException)
                {
                    // 中途断流：保留部分文件供下次续传
                    if (await EndAttempt(attempt, maxAttempts, ct)) return false;
                }
            }

            return false;
        }

        // 流式写文件：续传时先流式哈希已下载部分，再续写 + 续哈希，整文件 digest 正确。
        // 返回 false 时：先释放文件句柄再删除损坏部分文件（Windows 下未释放句柄无法删除）。
        private static async Task<bool> StreamToFileAsync(
            UpdateCheckService.GitHubAsset asset, HttpResponseMessage response,
            string destPath, long existingSize, long expected, CancellationToken ct)
        {
            var mode = existingSize > 0 ? FileMode.Append : FileMode.Create;
            using var content = await response.Content.ReadAsStreamAsync(ct);
            using var sha = SHA256.Create();

            if (existingSize > 0)
            {
                using var partial = new FileStream(destPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var seed = new byte[8192];
                int n;
                while ((n = await partial.ReadAsync(seed, 0, seed.Length, ct)) > 0)
                    sha.TransformBlock(seed, 0, n, null, 0);
            }

            long readThisAttempt = 0;
            var sw = Stopwatch.StartNew();
            await using (var file = new FileStream(destPath, mode, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    readThisAttempt += read;

                    ConsoleProgress.Render(
                        known: expected > 0,
                        done: existingSize + readThisAttempt,
                        total: expected,
                        mibPerSec: readThisAttempt / Math.Max(sw.Elapsed.TotalSeconds, 0.001) / 1024.0 / 1024.0);
                }
                await file.FlushAsync(ct);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            // 末尾强制渲染 100% 帧
            if (expected > 0)
            {
                ConsoleProgress.Render(
                    known: true,
                    done: existingSize + readThisAttempt,
                    total: expected,
                    mibPerSec: readThisAttempt / Math.Max(sw.Elapsed.TotalSeconds, 0.001) / 1024.0 / 1024.0,
                    force: true);
            }

            if (expected > 0 && existingSize + readThisAttempt != expected)
            {
                TryDeletePartial(destPath);
                return false;
            }

            // Fail-closed SHA-256 强校验（仅本地 Debug mock 允许缺省 digest）
            if (TryExtractExpectedSha256(asset.Digest, out var expectedHash))
            {
                var actualHash = Convert.ToHexString(sha.Hash ?? Array.Empty<byte>());
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeletePartial(destPath);
                    return false;
                }
            }
            else if (!AllowMissingDigestForLocalDebug())
            {
                TryDeletePartial(destPath);
                return false;
            }

            return true;
        }

        // 本地整文件 SHA256 校验（供「部分文件已 == 完整大小」场景复用）
        private static bool VerifyWholeFile(UpdateCheckService.GitHubAsset asset, string path)
        {
            if (!TryExtractExpectedSha256(asset.Digest, out var expectedHash))
                return AllowMissingDigestForLocalDebug();

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create();
            var buffer = new byte[81920];
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                sha.TransformBlock(buffer, 0, n, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            var actualHash = Convert.ToHexString(sha.Hash ?? Array.Empty<byte>());
            return string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        }

        private static void TryDeletePartial(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* best effort */ }
        }

        private static void TryDeleteTempDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch { /* best effort */ }
        }

        // 一次尝试失败后的收尾：还有机会则提示重试 + 退避；否则清条返回 true（表示已耗尽）
        private static async Task<bool> EndAttempt(int attempt, int maxAttempts, CancellationToken ct)
        {
            if (attempt < maxAttempts)
            {
                ConsoleProgress.ShowRetryMessage($"Download failed, retrying {attempt + 1}/{maxAttempts} ...");
                await Task.Delay(attempt * 1000, ct); // 1s 后 2s
                return false;
            }
            ConsoleProgress.ClearBar();
            return true;
        }

        // 重试耗尽后的交互选择：R 重试 / 回车退出；管道 EOF 按退出处理
        private static bool PromptRetry()
        {
            Console.Write("Press R to retry, Enter to exit. ");
            var answer = Console.ReadLine();
            if (answer is null)
            {
                Console.WriteLine();
                return false;
            }
            return answer.Trim().Equals("r", StringComparison.OrdinalIgnoreCase);
        }

        // 安装版：静默运行新版 setup.exe（与 GUI 更新同模式）
        private static int LaunchSetup(string setupPath)
        {
            var psi = new ProcessStartInfo(setupPath, "/SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART")
            { UseShellExecute = true };
            Process.Start(psi);
            CliConsole.WriteLine("Installer launched in silent mode.", CliConsole.Notice);
            CliConsole.WriteLine("It will close running applications and install the new version.", CliConsole.Notice);
            return 0;
        }

        // 便携版：解压 zip → 生成等待替换脚本 → 执行（交互模式附着当前终端，-y 静默无窗口）
        private static int PreparePortableReplace(string zipPath, string appDir, string tempDir, bool interactive,
            string currentVersion, string newVersion)
        {
            var extractDir = Path.Combine(tempDir, "extracted");
            if (Directory.Exists(extractDir))
                Directory.Delete(extractDir, true);
            ZipFile.ExtractToDirectory(zipPath, extractDir);
            // The replacement process uses the extracted files, not the downloaded archive.
            try { File.Delete(zipPath); }
            catch (IOException ex) { LogService.Warn("[Update] Could not remove downloaded ZIP: " + ex.Message); }
            catch (UnauthorizedAccessException ex) { LogService.Warn("[Update] Could not remove downloaded ZIP: " + ex.Message); }

            // AppContext.BaseDirectory 以 \ 结尾，去掉尾部分隔符保持路径规范
            appDir = Path.TrimEndingDirectorySeparator(appDir);

            // 生成 PowerShell 脚本，用 UTF-16LE + Base64 通过 -EncodedCommand 传给 powershell.exe。
            // 脚本内容全程 Unicode，不经过系统 ANSI 代码页 / BOM / 命令行转义，
            // 中文与跨语言路径都不会乱码，且不落盘（无 update.cmd 临时文件）。
            var logPath = LogService.CurrentLogPath ?? string.Empty;
            var script = BuildUpdateScript(appDir, extractDir, logPath, interactive, currentVersion, newVersion);
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

            // 替换脚本是独立进程，会等所有 livephotobox 进程退出后才动手。
            // 先把「已启动」这条日志 flush 落盘，避免它晚于脚本追加的替换结果写入。
            LogService.Info("[Update] Replacement script launched (portable).", LogSource.System);
            LogService.ForceFlush();

            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                UseShellExecute = false,
                CreateNoWindow = !interactive,
                WindowStyle = interactive ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
            });

            if (interactive)
            {
                CliConsole.WriteLine("Updating...", CliConsole.Notice);
                CliConsole.WriteLine("The update will apply in this window once all livephotobox processes exit.", CliConsole.Notice);
                // "Verify with" 不在此打印：更新还没完成，提示过早且会诱导用户立刻验证
                //（替换脚本要等所有 lpb 进程退出，提前运行 lpb --version 反而拖慢替换）。
                // 改由替换脚本在成功后打印（见 BuildUpdateScript 的 interactive 分支）。
            }
            else
            {
                CliConsole.WriteLine("Update started.", CliConsole.Notice);
                CliConsole.WriteFieldRgb("Verify with", "lpb --version", width: 13, valueColor: CliConsole.CommandPurple);
            }
            return 0;
        }

        // 替换脚本：等待全部别名进程退出 → Copy-Item 覆盖 → 追加结果到日志 → 清理临时目录。
        // 路径用 PowerShell 单引号字符串承载（内部单引号转义成 ''），全程无 ANSI 代码页转换。
        // interactive=true 时脚本末尾复用 lpb 所在终端打印结果：
        // 成功给验证命令后直接退出；失败 Read-Host 停留让用户看清错误。
        private static string BuildUpdateScript(string appDir, string extractDir, string logPath, bool interactive,
            string currentVersion, string newVersion)
        {
            static string PS(string s) => "'" + s.Replace("'", "''") + "'";

            var app = PS(appDir);
            var extract = PS(extractDir);
            var log = PS(logPath);
            var names = "@(" + string.Join(",", Array.ConvertAll(AliasNames, n => PS(n))) + ")";

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine($"$appDir = {app}");
            sb.AppendLine($"$extractDir = {extract}");
            sb.AppendLine($"$logPath = {log}");
            sb.AppendLine($"$names = {names}");
            sb.AppendLine("$ok = $false");
            sb.AppendLine("$message = ''");
            sb.AppendLine("try {");
            sb.AppendLine("  $deadline = (Get-Date).AddSeconds(120)");
            sb.AppendLine("  while ($true) {");
            sb.AppendLine("    $running = @(Get-Process -Name $names -ErrorAction SilentlyContinue | Where-Object {");
            sb.AppendLine("      $_.Path -and [IO.Path]::GetDirectoryName($_.Path) -eq $appDir");
            sb.AppendLine("    })");
            sb.AppendLine("    if ($running.Count -eq 0) { break }");
            sb.AppendLine("    if ((Get-Date) -ge $deadline) { throw 'Timed out after 120s waiting for Live Photo Box processes to exit.' }");
            sb.AppendLine("    Start-Sleep -Seconds 2");
            sb.AppendLine("  }");
            sb.AppendLine("  $backupDir = Join-Path ([IO.Path]::GetDirectoryName($extractDir)) 'backup'");
            sb.AppendLine("  New-Item -ItemType Directory -Path $backupDir -Force | Out-Null");
            sb.AppendLine("  $stagedItems = @(Get-ChildItem -LiteralPath $extractDir -Force)");
            sb.AppendLine("  $addedNames = New-Object System.Collections.Generic.List[string]");
            sb.AppendLine("  foreach ($item in $stagedItems) {");
            sb.AppendLine("    $existing = Join-Path $appDir $item.Name");
            sb.AppendLine("    if (Test-Path -LiteralPath $existing) {");
            sb.AppendLine("      Copy-Item -LiteralPath $existing -Destination $backupDir -Recurse -Force");
            sb.AppendLine("    } else {");
            sb.AppendLine("      [void]$addedNames.Add($item.Name)");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("  try {");
            sb.AppendLine("    foreach ($item in $stagedItems) {");
            sb.AppendLine("      $dest = Join-Path $appDir $item.Name");
            sb.AppendLine("      Copy-Item -LiteralPath $item.FullName -Destination $dest -Recurse -Force");
            sb.AppendLine("    }");
            sb.AppendLine("  } catch {");
            sb.AppendLine("    foreach ($added in $addedNames) {");
            sb.AppendLine("      $addedPath = Join-Path $appDir $added");
            sb.AppendLine("      if (Test-Path -LiteralPath $addedPath) { Remove-Item -LiteralPath $addedPath -Recurse -Force -ErrorAction SilentlyContinue }");
            sb.AppendLine("    }");
            sb.AppendLine("    Get-ChildItem -LiteralPath $backupDir -Force -ErrorAction SilentlyContinue | ForEach-Object {");
            sb.AppendLine("      $restoreDest = Join-Path $appDir $_.Name");
            sb.AppendLine("      Copy-Item -LiteralPath $_.FullName -Destination $restoreDest -Recurse -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("    }");
            sb.AppendLine("    throw");
            sb.AppendLine("  }");
            // Only retire the Beta launcher after the new desktop bundle has been copied.
            sb.AppendLine("  if (Test-Path -LiteralPath (Join-Path $extractDir 'Live Photo Box.exe') -PathType Leaf) {");
            sb.AppendLine("    foreach ($suffix in 'exe','dll','deps.json','runtimeconfig.json','pdb') {");
            sb.AppendLine("      $old = Join-Path $appDir ('LivePhotoBox.Avalonia.' + $suffix)");
            sb.AppendLine("      if (Test-Path -LiteralPath $old -PathType Leaf) { Remove-Item -LiteralPath $old -Force }");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("  if (-not [string]::IsNullOrWhiteSpace($logPath)) { Add-Content -LiteralPath $logPath -Value 'replacement OK' -ErrorAction SilentlyContinue }");
            sb.AppendLine("  $ok = $true");
            sb.AppendLine($"  $message = {PS($"Update complete! v{currentVersion} → v{newVersion}")}");
            sb.AppendLine("}");
            sb.AppendLine("catch {");
            sb.AppendLine("  $message = 'Update FAILED: ' + $_.Exception.Message");
            sb.AppendLine("  if (-not [string]::IsNullOrWhiteSpace($logPath)) { Add-Content -LiteralPath $logPath -Value ('replacement FAILED: ' + $_.Exception.Message) -ErrorAction SilentlyContinue }");
            sb.AppendLine("}");
            sb.AppendLine("finally {");
            sb.AppendLine("  Remove-Item -LiteralPath $extractDir -Recurse -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("  $backupDirClean = Join-Path ([IO.Path]::GetDirectoryName($extractDir)) 'backup'");
            sb.AppendLine("  Remove-Item -LiteralPath $backupDirClean -Recurse -Force -ErrorAction SilentlyContinue");
            sb.AppendLine("  try { [IO.Directory]::Delete([IO.Path]::GetDirectoryName($extractDir)) } catch [IO.IOException] {}");
            sb.AppendLine("}");
            if (interactive)
            {
                var verifySuffix = CliConsole.UseTrueColor
                    ? "\x1b[38;2;180;140;255mlpb --version\x1b[0m"
                    : "lpb --version";
                sb.AppendLine("if ($ok) {");
                sb.AppendLine("  Write-Host $message -ForegroundColor Green");
                sb.AppendLine($"  Write-Host 'Verify with  : {verifySuffix}'");
                sb.AppendLine("} else {");
                sb.AppendLine("  Write-Host $message -ForegroundColor Red");
                sb.AppendLine("  Read-Host 'Press Enter to close'");
                sb.AppendLine("}");
            }
            return sb.ToString();
        }
    }
}
