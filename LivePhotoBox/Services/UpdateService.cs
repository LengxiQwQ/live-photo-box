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
    public static bool IsUpdateEnabled => !IsPackagedMode;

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
        ApiClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        ApiClient.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox/1.0");
        ApiClient.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github.v3+json");

        DownloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        DownloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox/1.0");

        LoadAndMigrateToken();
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

        if (DateTime.TryParse(last, null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime dt))
            return (DateTime.Now - dt).TotalDays >= CheckIntervalDays;

        return true;
    }

    public static void RecordCheckTime() => AppSettingsService.SetValue(LastCheckKey, DateTime.Now.ToString("o"));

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
                if (customInvoker == null && requestUrl == null)
                    InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "HttpStatus", $"Http-{code}", "confirmed"));
                LogService.Warn($"UpdateService: GitHub API returned HTTP {code}", source: LogSource.System);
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
            LogService.Warn($"UpdateService: network error fetching latest release: {ex.Message}", source: LogSource.System);
            return new ReleaseFetchResult(null, IsNetworkError: true, HttpStatusCode: null);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            if (customInvoker == null && requestUrl == null)
                InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "Timeout", "RequestTimedOut", "confirmed"));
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
        CancellationToken ct)
    {
        GitHubAsset? asset = SelectAsset(release);
        if (asset == null || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
            throw new InvalidOperationException(ResourceService.GetString("Update_NoAssetAvailable"));

        string fileName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidOperationException(ResourceService.GetString("Update_NoAssetAvailable"));

        ApplicationShutdown.ClearPendingExitHook();
        string tempDir = Path.Combine(Path.GetTempPath(), "LivePhotoBox_Update", $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string destPath = Path.Combine(tempDir, fileName);

        try
        {
            LogService.Info($"UpdateService: Downloading {fileName} ({asset.Size / 1024.0 / 1024.0:F1} MB)...", LogSource.System);

            using HttpResponseMessage response = await DownloadClient.GetAsync(
                asset.BrowserDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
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
                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                    sha256.TransformBlock(buffer, 0, bytesRead, null, 0);
                    totalRead += bytesRead;

                    double percent = totalBytes > 0
                        ? Math.Clamp((double)totalRead / totalBytes * 100.0, 0.0, 100.0)
                        : 0.0;
                    progress.Report(new UpdateDownloadProgress(percent, totalRead, totalBytes));
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            sha256.TransformFinalBlock([], 0, 0);

            long actualSize = new FileInfo(destPath).Length;
            if (totalBytes > 0 && actualSize != totalBytes)
                throw new IOException($"Downloaded file size mismatch ({actualSize} / {totalBytes} bytes).");

            if (!string.IsNullOrWhiteSpace(asset.Digest) &&
                asset.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                string expectedHash = asset.Digest["sha256:".Length..].Trim();
                string actualHash = Convert.ToHexString(sha256.Hash ?? []);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Downloaded package checksum verification failed.");
            }

            LogService.Info($"UpdateService: Download complete ({actualSize / 1024.0 / 1024.0:F1} MB).", LogSource.System);
            return destPath;
        }
        catch (OperationCanceledException)
        {
            LogService.Info("UpdateService: Download cancelled.", LogSource.System);
            CleanupUpdateTempFiles(tempDir);
            throw;
        }
        catch (Exception ex)
        {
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
        string appExe = Path.Combine(AppContext.BaseDirectory, "Live Photo Box.exe");
        LogService.Info($"UpdateService: Launching Inno Setup installer ({setupPath}, restart={restartAfterUpdate})...", LogSource.System);

        if (!restartAfterUpdate || !File.Exists(appExe))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = "/SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART",
                UseShellExecute = true
            });
            return;
        }

        string command = $"\"{setupPath}\" /SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART && start \"\" \"{appExe}\"";
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{command}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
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

        var sb = new StringBuilder();
        sb.AppendLine("param([switch]$RestartAfterUpdate)");
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine($"$appDir = {PsQuote(appDir)}");
        sb.AppendLine($"$extractDir = {PsQuote(extractDir)}");
        sb.AppendLine($"$tempDir = {PsQuote(tempDir)}");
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
        sb.AppendLine("  Get-ChildItem -LiteralPath $extractDir -Force | ForEach-Object {");
        sb.AppendLine("    Copy-Item -LiteralPath $_.FullName -Destination $appDir -Recurse -Force");
        sb.AppendLine("  }");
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
