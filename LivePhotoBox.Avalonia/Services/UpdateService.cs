using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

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

/// <summary>
/// GitHub Releases update check & API token management service (Avalonia side, zero WinAppSDK).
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
        ApiClient.DefaultRequestHeaders.UserAgent.ParseAdd("LivePhotoBox-Avalonia/1.0");
        ApiClient.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github.v3+json");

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
            LogService.Info("UpdateService: migrated legacy GitHub token to Windows Credential Manager.", LogSource.System);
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

    public static void CleanupUpdateTempFiles()
    {
        try
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "LivePhotoBox_Update");
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors.
        }
    }
}
