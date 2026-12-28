using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

public enum UpdateRelation
{
    UpdateAvailable,
    UpToDate,
    Ahead
}

public sealed record ReleaseFetchResult(
    GitHubReleaseResponse? Release,
    bool IsNetworkError,
    int? HttpStatusCode);

public readonly record struct UpdateDownloadProgress(
    double Percent,
    long BytesReceived,
    long TotalBytes);

/// <summary>
/// GitHub Releases update check, streaming download, and installer orchestration service.
/// Credentials are stored in Windows Credential Manager and attached strictly per-request to api.github.com.
/// </summary>
public static class UpdateService
{
    private const string GitHubApiUrl = "https://api.github.com/repos/LengxiQwQ/live-photo-box/releases";
    private const string GitHubApiHost = "api.github.com";
    private const string LastCheckKey = "UpdateLastCheckTime";
    private const string SkippedVersionKey = "UpdateSkippedVersion";
    private const string LegacyGitHubTokenSettingsKey = "GitHubApiToken";
    private const string CredentialTargetName = "LivePhotoBox:GitHubApiToken";
    private const int CheckIntervalDays = 2;

    public const string StoreProductId = "9N3D1QNRTVCH";
    public const string StorePageUrl = "https://apps.microsoft.com/detail/9N3D1QNRTVCH";
    public const string StorePageProtocolUri = $"ms-windows-store://pdp/?ProductId={StoreProductId}";
    public const string ReleasesUrl = "https://github.com/LengxiQwQ/live-photo-box/releases";

    private static readonly HttpClient ApiClient;
    private static readonly HttpClient DownloadClient;
    private static readonly object TokenLock = new();
    private static string? _gitHubToken;

    public static bool IsPackagedMode => AppInfo.IsPackaged;
    public static bool IsUpdateEnabled => !IsPackagedMode && InstallChannelDetector.GetChannel() != GuiInstallChannel.Scoop;

    public static bool HasApiToken
    {
        get
        {
            lock (TokenLock)
            {
                return !string.IsNullOrWhiteSpace(_gitHubToken);
            }
        }
    }

    public static string TokenDisplayText
    {
        get
        {
            lock (TokenLock)
            {
                if (string.IsNullOrWhiteSpace(_gitHubToken))
                    return string.Empty;
                return _gitHubToken.Length <= 6 ? "…" : _gitHubToken[..6] + "…";
            }
        }
    }

    static UpdateService()
    {
        ApiClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { Timeout = TimeSpan.FromSeconds(20) };
        ApiClient.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox/1.0");
        ApiClient.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github.v3+json");

        DownloadClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { Timeout = TimeSpan.FromMinutes(15) };
        DownloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox/1.0");

        LoadAndMigrateToken();
    }

    internal static bool IsAllowedDownloadUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "codeload.github.com", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<HttpResponseMessage> SendAllowedDownloadWithRedirectsAsync(string initialUrl, CancellationToken ct)
    {
        Uri currentUri = new(initialUrl, UriKind.Absolute);
        for (int hop = 0; hop <= 5; hop++)
        {
            if (!IsAllowedDownloadUrl(currentUri.AbsoluteUri))
                throw new InvalidOperationException("Update download redirected to a disallowed host.");

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            HttpResponseMessage response = await DownloadClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);

            int code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location != null)
            {
                Uri nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);
                response.Dispose();
                if (!IsAllowedDownloadUrl(nextUri.AbsoluteUri))
                    throw new InvalidOperationException("Update download redirected to a disallowed host.");
                currentUri = nextUri;
                continue;
            }

            return response;
        }

        throw new InvalidOperationException("Update download exceeded maximum redirect hops.");
    }

    private static void LoadAndMigrateToken()
    {
        string? stored = null;
        if (WindowsCredentialStore.TryReadSecret(CredentialTargetName, out string? credVal) &&
            !string.IsNullOrWhiteSpace(credVal))
        {
            stored = credVal.Trim();
        }

        // One-time secure migration from legacy plaintext appsettings.json key
        string legacyPlaintext = AppSettingsService.GetValue(LegacyGitHubTokenSettingsKey, string.Empty);
        if (!string.IsNullOrWhiteSpace(legacyPlaintext))
        {
            if (string.IsNullOrWhiteSpace(stored))
            {
                string trimmedLegacy = legacyPlaintext.Trim();
                if (!WindowsCredentialStore.TryWriteSecret(CredentialTargetName, trimmedLegacy))
                {
                    LogService.Warn("UpdateService: could not migrate the legacy GitHub token to Windows Credential Manager.", source: LogSource.System);
                    return;
                }

                stored = trimmedLegacy;
            }

            AppSettingsService.RemoveValue(LegacyGitHubTokenSettingsKey);
            AppSettingsService.Flush();
            LogService.Info("UpdateService: saved the legacy GitHub token to Windows Credential Manager.", LogSource.System);
        }

        lock (TokenLock)
        {
            _gitHubToken = string.IsNullOrWhiteSpace(stored) ? null : stored;
        }
    }

    public static bool TrySetApiToken(string? token)
    {
        string? trimmed = token?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            trimmed = null;

        lock (TokenLock)
        {
            bool saved = trimmed == null
                ? WindowsCredentialStore.TryDeleteSecret(CredentialTargetName)
                : WindowsCredentialStore.TryWriteSecret(CredentialTargetName, trimmed);
            if (!saved)
                return false;

            _gitHubToken = trimmed;
            AppSettingsService.RemoveValue(LegacyGitHubTokenSettingsKey);
            AppSettingsService.Flush();
            return true;
        }
    }

    internal static HttpRequestMessage CreateAuthorizedRequest(string requestUrl, string? tokenOverride = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, requestUrl);
        string? effectiveToken = tokenOverride;
        if (effectiveToken == null)
        {
            lock (TokenLock)
            {
                effectiveToken = _gitHubToken;
            }
        }

        if (!string.IsNullOrWhiteSpace(effectiveToken) &&
            Uri.TryCreate(requestUrl, UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(uri.Host, GitHubApiHost, StringComparison.OrdinalIgnoreCase))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", effectiveToken);
        }

        return req;
    }

    public static bool IsInnoSetupInstall()
    {
        try
        {
            return InstallChannelDetector.IsInnoSetup();
        }
        catch (Exception ex)
        {
            LogService.Warn($"UpdateService: Failed to detect install type: {ex.Message}", source: LogSource.System);
            return false;
        }
    }

    public static bool ShouldCheckForUpdate()
    {
        if (!IsUpdateEnabled) return false;
        string last = AppSettingsService.GetValue(LastCheckKey, string.Empty);
        if (string.IsNullOrEmpty(last)) return true;

        if (DateTimeOffset.TryParse(last, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTimeOffset dt))
            return (DateTimeOffset.UtcNow - dt.ToUniversalTime()).TotalDays >= CheckIntervalDays;

        return true;
    }

    public static void RecordCheckTime() => AppSettingsService.SetValue(LastCheckKey, DateTimeOffset.UtcNow.ToString("O"));

    public static bool IsVersionSkipped(string tagName) =>
        string.Equals(AppSettingsService.GetValue(SkippedVersionKey, string.Empty), tagName, StringComparison.OrdinalIgnoreCase);

    public static void SkipVersion(string tagName) => AppSettingsService.SetValue(SkippedVersionKey, tagName);

    public static void ClearSkippedVersion() => AppSettingsService.SetValue(SkippedVersionKey, string.Empty);

    public static async Task<GitHubReleaseResponse?> FetchLatestReleaseAsync(CancellationToken ct = default)
    {
        ReleaseFetchResult result = await FetchLatestReleaseResultAsync(ct).ConfigureAwait(false);
        return result.Release;
    }

    public static async Task<ReleaseFetchResult> FetchLatestReleaseResultAsync(
        CancellationToken ct = default,
        HttpMessageInvoker? customInvoker = null,
        string? requestUrl = null,
        bool manual = false)
    {
        HttpMessageInvoker invoker = customInvoker ?? ApiClient;
        bool includeBeta = manual || (!IsPackagedMode && ReleaseChannel.IsBeta);
        string targetUrl = requestUrl ?? (includeBeta ? GitHubApiUrl + "?per_page=100" : GitHubApiUrl + "/latest");

        try
        {
            using HttpRequestMessage req = CreateAuthorizedRequest(targetUrl);
            using HttpResponseMessage response = await invoker.SendAsync(req, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                int code = (int)response.StatusCode;
                bool isRateLimited = (code is 403 or 429) &&
                    response.Headers.TryGetValues("X-RateLimit-Remaining", out var remainingValues) &&
                    string.Equals(System.Linq.Enumerable.FirstOrDefault(remainingValues), "0", StringComparison.Ordinal);
                if (customInvoker == null && requestUrl == null)
                {
                    string errorCode = isRateLimited ? "RateLimited" : $"Http-{code}";
                    InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "HttpStatus", errorCode, "confirmed", NativeCode: $"Http-{code}"));
                    InsightsUpload.QueueUpdateEvent("check_failed", errorCode: errorCode, nativeCode: $"Http-{code}");
                }
                LogService.Warn(isRateLimited
                    ? $"UpdateService: GitHub API rate limit exceeded (HTTP {code}); configure a GitHub token in Settings to raise the limit."
                    : $"UpdateService: GitHub API returned HTTP {code}", source: LogSource.System);
                return new ReleaseFetchResult(null, IsNetworkError: false, HttpStatusCode: code);
            }

            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            GitHubReleaseResponse[] releases = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.Deserialize<GitHubReleaseResponse[]>() ?? []
                : document.RootElement.Deserialize<GitHubReleaseResponse>() is { } entry ? [entry] : [];
            var parsed = ReleaseChannel.SelectLatest(releases, release => release.TagName,
                release => release.Prerelease, release => release.Draft, includeBeta);
            return new ReleaseFetchResult(parsed, IsNetworkError: false, HttpStatusCode: (int)response.StatusCode);
        }
        catch (HttpRequestException ex)
        {
            if (customInvoker == null && requestUrl == null)
                InsightsUpload.QueueUpdateEvent("check_failed", errorCode: "NetworkError",
                    nativeCode: ex.StatusCode is { } sc ? $"Http-{(int)sc}" : null);
            LogService.Warn($"UpdateService: network error fetching latest release: {ex.Message}", source: LogSource.System);
            return new ReleaseFetchResult(null, IsNetworkError: true, HttpStatusCode: null);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            if (customInvoker == null && requestUrl == null)
            {
                InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "Timeout", "RequestTimedOut", "confirmed"));
                InsightsUpload.QueueUpdateEvent("check_failed", errorCode: "Timeout");
            }
            LogService.Warn($"UpdateService: timed out fetching latest release: {ex.Message}", source: LogSource.System);
            return new ReleaseFetchResult(null, IsNetworkError: true, HttpStatusCode: null);
        }
        catch (Exception ex)
        {
            if (customInvoker == null && requestUrl == null)
                InsightsUpload.QueueException("Update", "ReadRelease", ex);
            LogService.Warn($"UpdateService: FetchLatestReleaseResultAsync failed: {ex.Message}", source: LogSource.System);
            return new ReleaseFetchResult(null, IsNetworkError: false, HttpStatusCode: null);
        }
    }

    public static UpdateRelation CompareWithLatest(GitHubReleaseResponse? release)
    {
        if (release == null) return UpdateRelation.UpToDate;
        if (!ReleaseChannel.TryCompare(AppInfo.DisplayVersion, release.TagName, out int order))
            return UpdateRelation.UpToDate;
        return order < 0 ? UpdateRelation.UpdateAvailable : order > 0 ? UpdateRelation.Ahead : UpdateRelation.UpToDate;
    }

    public static long GetAssetSize(GitHubReleaseResponse release) => SelectAsset(release)?.Size ?? 0;

    public static GitHubAsset? SelectAsset(GitHubReleaseResponse release)
    {
        bool isSetup = IsInnoSetupInstall();
        string suffix = isSetup ? "-setup.exe" : "-portable.zip";

        foreach (GitHubAsset asset in release.Assets)
        {
            if (!string.IsNullOrEmpty(asset.Name) &&
                asset.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return asset;
            }
        }

        foreach (GitHubAsset asset in release.Assets)
        {
            if (!string.IsNullOrEmpty(asset.Name) &&
                asset.Name.Contains(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return asset;
            }
        }

        return null;
    }

    public static async Task<string?> DownloadAssetAsync(
        GitHubReleaseResponse release,
        IProgress<UpdateDownloadProgress> progress,
        CancellationToken ct,
        CancellationToken userCancellationToken = default)
    {
        GitHubAsset? asset = SelectAsset(release);
        if (asset == null || !IsAllowedDownloadUrl(asset.BrowserDownloadUrl))
            throw new InvalidOperationException(ResourceService.GetString("Update_NoAssetAvailable"));

        string fileName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or ".." ||
            fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException(ResourceService.GetString("Update_NoAssetAvailable"));

        if (string.IsNullOrWhiteSpace(asset.Digest) ||
            !asset.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            asset.Digest["sha256:".Length..].Trim().Length != 64)
        {
            throw new IOException("Release metadata is missing a valid SHA-256 package digest.");
        }

        ApplicationShutdown.ClearPendingExitHook();
        string tempDir = Path.Combine(Path.GetTempPath(), "LivePhotoBox_Update", $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string destPath = Path.Combine(tempDir, fileName);

        try
        {
            LogService.Info($"UpdateService: Downloading {fileName} ({asset.Size / 1024.0 / 1024.0:F1} MB)...", LogSource.System);

            using HttpResponseMessage response = await SendAllowedDownloadWithRedirectsAsync(
                asset.BrowserDownloadUrl,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? asset.Size;
            if (totalBytes <= 0)
                totalBytes = asset.Size;

            if (totalBytes > 0)
            {
                try
                {
                    string? rootPath = Path.GetPathRoot(tempDir);
                    if (!string.IsNullOrEmpty(rootPath))
                    {
                        var driveInfo = new DriveInfo(rootPath);
                        if (driveInfo.AvailableFreeSpace < totalBytes + 50L * 1024 * 1024)
                            throw new IOException(ResourceService.GetString("Update_DiskSpace_Insufficient"));
                    }
                }
                catch (IOException)
                {
                    throw;
                }
                catch
                {
                    // Ignore non-drive / UNC temp roots.
                }
            }

            using Stream contentStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var sha256 = SHA256.Create();
            await using (var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                byte[] buffer = new byte[81920];
                long totalRead = 0;
                long lastReportTicks = 0;
                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    sha256.TransformBlock(buffer, 0, bytesRead, null, 0);
                    totalRead += bytesRead;

                    long nowTicks = Stopwatch.GetTimestamp();
                    bool isComplete = totalBytes > 0 && totalRead >= totalBytes;
                    if (isComplete || lastReportTicks == 0 || Stopwatch.GetElapsedTime(lastReportTicks, nowTicks).TotalMilliseconds >= 50)
                    {
                        lastReportTicks = nowTicks;
                        double percent = totalBytes > 0
                            ? Math.Clamp((double)totalRead / totalBytes * 100.0, 0.0, 100.0)
                            : 0.0;
                        progress.Report(new UpdateDownloadProgress(percent, totalRead, totalBytes));
                    }
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            sha256.TransformFinalBlock([], 0, 0);

            long actualSize = new FileInfo(destPath).Length;
            if (totalBytes > 0 && actualSize != totalBytes)
                throw new IOException($"Downloaded file size mismatch ({actualSize} / {totalBytes} bytes).");

            string expectedHash = asset.Digest["sha256:".Length..].Trim();
            string actualHash = Convert.ToHexString(sha256.Hash ?? []);
            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Downloaded package checksum verification failed.");

            LogService.Info($"UpdateService: Download complete ({actualSize / 1024.0 / 1024.0:F1} MB).", LogSource.System);
            return destPath;
        }
        catch (OperationCanceledException) when (userCancellationToken.IsCancellationRequested || (!userCancellationToken.CanBeCanceled && ct.IsCancellationRequested))
        {
            InsightsUpload.QueueUpdateEvent("download_cancelled", targetVersion: release.TagName);
            LogService.Info("UpdateService: Download cancelled.", LogSource.System);
            CleanupUpdateTempFiles(tempDir);
            throw;
        }
        catch (OperationCanceledException ex)
        {
            var timeoutEx = new TimeoutException("Update download timed out.", ex);
            InsightsUpload.QueueException("Update", "Download", timeoutEx);
            InsightsUpload.QueueUpdateEvent("download_failed", targetVersion: release.TagName, errorCode: "Timeout", nativeCode: "DownloadTimeout");
            LogService.Error("UpdateService: Download timed out.", ex, LogSource.System);
            CleanupUpdateTempFiles(tempDir);
            throw;
        }
        catch (Exception ex)
        {
            var fault = LocalInsights.Describe(ex, "Download");
            InsightsUpload.QueueException("Update", "Download", ex);
            InsightsUpload.QueueUpdateEvent("download_failed", targetVersion: release.TagName, errorCode: fault.Code, nativeCode: fault.NativeCode);
            LogService.Error($"UpdateService: Download failed: {ex.Message}", ex, LogSource.System);
            CleanupUpdateTempFiles(tempDir);
            throw;
        }
    }

    internal static string PrepareInstaller(string downloadedPath, bool isSetup)
    {
        if (isSetup)
            return downloadedPath;

        return PreparePortableUpdater(downloadedPath);
    }

    public static void LaunchInstaller(string downloadedPath, bool isSetup, bool restartAfterUpdate = true)
    {
        string prepared = PrepareInstaller(downloadedPath, isSetup);
        ExecutePreparedInstaller(prepared, isSetup, restartAfterUpdate);
    }

    public static void ExecutePreparedInstaller(string preparedPath, bool isSetup, bool restartAfterUpdate = true)
    {
        if (isSetup)
        {
            LaunchSetupInstaller(preparedPath, restartAfterUpdate);
            return;
        }

        LaunchPortableScript(preparedPath, restartAfterUpdate);
    }

    private static void LaunchSetupInstaller(string setupPath, bool restartAfterUpdate)
    {
        LogService.Info($"UpdateService: Launching Inno Setup installer ({setupPath}, restart={restartAfterUpdate})...", LogSource.System);

        // Invoke Inno Setup directly via ShellExecute (never cmd.exe /c) so UAC elevation works reliably
        // and Inno Setup's [Run] entry with runasoriginaluser relaunches the app at normal user privilege.
        string args = restartAfterUpdate
            ? "/SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART /LPB_LAUNCH=1"
            : "/SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART";

        Process.Start(new ProcessStartInfo
        {
            FileName = setupPath,
            Arguments = args,
            UseShellExecute = true
        });
    }

    private static string PreparePortableUpdater(string zipPath)
    {
        string tempDir = Path.GetDirectoryName(zipPath)!;
        string extractDir = Path.Combine(tempDir, "extracted");

        if (Directory.Exists(extractDir))
            Directory.Delete(extractDir, recursive: true);

        ZipFile.ExtractToDirectory(zipPath, extractDir);

        static string PsQuote(string value) => "'" + value.Replace("'", "''") + "'";

        string appDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string scriptPath = Path.Combine(tempDir, "update.ps1");
        string[] processNames =
            ["Live Photo Box", "LivePhotoBox", "LivePhotoBox.Avalonia", "livephotobox-boot", "livephotobox", "livebox", "lpb", "livephoto"];
        string namesLiteral = "@(" + string.Join(",", Array.ConvertAll(processNames, PsQuote)) + ")";

        string logPath = LogService.CurrentLogPath ?? string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("param([switch]$RestartAfterUpdate)");
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$appDir = {PsQuote(appDir)}");
        sb.AppendLine($"$extractDir = {PsQuote(extractDir)}");
        sb.AppendLine($"$tempDir = {PsQuote(tempDir)}");
        sb.AppendLine($"$logPath = {PsQuote(logPath)}");
        sb.AppendLine($"$names = {namesLiteral}");
        sb.AppendLine("try {");
        sb.AppendLine("  for ($i = 0; $i -lt 120; $i++) {");
        sb.AppendLine("    $running = @(Get-Process -Name $names -ErrorAction SilentlyContinue | Where-Object {");
        sb.AppendLine("      $_.Path -and ([IO.Path]::GetDirectoryName($_.Path) -eq $appDir)");
        sb.AppendLine("    })");
        sb.AppendLine("    if ($running.Count -eq 0) { break }");
        sb.AppendLine("    Start-Sleep -Seconds 1");
        sb.AppendLine("  }");
        sb.AppendLine("  if ($running.Count -ne 0) { throw 'Live Photo Box is still running; no update files were applied.' }");
        sb.AppendLine("  $backupDir = Join-Path $tempDir 'backup'");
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
        sb.AppendLine("    if (-not [string]::IsNullOrWhiteSpace($logPath)) { Add-Content -LiteralPath $logPath -Value ('[Update] Portable replacement FAILED and rolled back: ' + $_.Exception.Message) -ErrorAction SilentlyContinue }");
        sb.AppendLine("    throw");
        sb.AppendLine("  }");
        sb.AppendLine("  if (-not [string]::IsNullOrWhiteSpace($logPath)) { Add-Content -LiteralPath $logPath -Value '[Update] Portable replacement OK' -ErrorAction SilentlyContinue }");
        sb.AppendLine("  if (Test-Path -LiteralPath (Join-Path $extractDir 'Live Photo Box.exe') -PathType Leaf) {");
        sb.AppendLine("    foreach ($suffix in 'exe','dll','deps.json','runtimeconfig.json','pdb') {");
        sb.AppendLine("      $old = Join-Path $appDir ('LivePhotoBox.Avalonia.' + $suffix)");
        sb.AppendLine("      if (Test-Path -LiteralPath $old -PathType Leaf) { Remove-Item -LiteralPath $old -Force }");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("  if ($RestartAfterUpdate) {");
        sb.AppendLine("    $newExe = Join-Path $appDir 'Live Photo Box.exe'");
        sb.AppendLine("    if (Test-Path -LiteralPath $newExe -PathType Leaf) {");
        sb.AppendLine("      Start-Process -FilePath $newExe -WorkingDirectory $appDir");
        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("} finally {");
        sb.AppendLine("  Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue");
        sb.AppendLine("}");

        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        LogService.Info($"UpdateService: Portable updater prepared → {scriptPath}", LogSource.System);
        return scriptPath;
    }

    private static void LaunchPortableScript(string scriptPath, bool restartAfterUpdate)
    {
        LogService.Info($"UpdateService: Launching portable updater script ({scriptPath})...", LogSource.System);
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"" +
                (restartAfterUpdate ? " -RestartAfterUpdate" : string.Empty),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    internal static void CleanupUpdateTempFiles(string tempDir)
    {
        // Only remove the staging directory returned by this download, never the shared parent.
        try { Directory.Delete(tempDir, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Debug($"Update staging cleanup deferred: {ex.Message}", LogSource.System);
        }
    }
}
