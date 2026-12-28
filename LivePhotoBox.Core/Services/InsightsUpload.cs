using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;

namespace LivePhotoBox.Services;

internal static class InsightsUpload
{
    internal sealed record Preferences(
        bool DetailedEnabled = true,
        string? Installation = null,
        string? Token = null,
        bool LegacyOptOut = false);

    internal sealed record ErrorSummary(
        LocalInsights.Fault Error,
        int Count,
        string? Source = null,
        string? Target = null,
        string? Format = null,
        string? SelectedEncoder = null,
        string? FallbackReason = null,
        string? Camera = null,
        Dictionary<string, object>? MediaProfile = null);

    internal sealed record EnvironmentSnapshot(
        string? Os,
        string? OsBuild,
        string? Arch,
        string? Distribution,
        string? GpuVendor,
        string? GpuModel,
        uint? HwEncodersMask,
        string? Locale,
        string? RamBucket = null,
        string? CpuBucket = null,
        Dictionary<string, object>? SettingsSnapshot = null,
        string? GpuDriver = null,
        string? AppLanguage = null);

    private sealed record SessionMeta(
        string? Version,
        string? Channel,
        DateTimeOffset StartedUtc,
        bool FatalCrashReported = false);

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly Uri ProductionEndpoint = new("https://livephotobox.lengxiqwq.com/api/insights/v2/events");
    private static readonly Lazy<HttpClient> LoopbackHttp = new(() => new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false
    }) { Timeout = TimeSpan.FromSeconds(15) });
    private static readonly TimeSpan[] BackoffSteps =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30)
    ];

    private const int MaxQueueBytes = 2 * 1024 * 1024;
    private const int MaxBatchEvents = 50;
    private const int MaxBatchBytes = 128 * 1024;
    private const int RetentionDays = 14;

    private static DateTimeOffset _sessionStartUtc = DateTimeOffset.UtcNow;
    private static Guid _sessionId = Guid.NewGuid();
    private static SessionMeta? _previousSessionMeta;
    private static bool _sessionMetaLoaded;
    private static int? _startupMs;
    private static bool _uncleanPrevExit;
    private static readonly object PrefLock = new();
    private static Preferences? _cachedPrefs;
    private static DateTime _cachedPrefsWriteUtc = DateTime.MinValue;
    private static Uri? _testEndpoint;
    private static bool _testUploadEnabled;
    private static string _surface = "Gui";
    private static string? _distribution;
    private static Func<EnvironmentSnapshot?>? _envProvider;

    private static SemaphoreSlim _wake = new(0, 1);
    private static CancellationTokenSource _closing = new();
    private static CancellationTokenSource _reopened = new();
    private static CancellationTokenSource _detailAbort = new();
    private static int _started;
    private static int _closingFlag;
    private static int _authFailed;
    private static int _consecutiveFailures;
    private static long _nextAllowedSendTicks = DateTimeOffset.MinValue.UtcTicks;
    private static long _serverRetryTicks = DateTimeOffset.MinValue.UtcTicks;
    private static long _lastFailureUtcTicks = DateTimeOffset.MinValue.UtcTicks;
    private static Exception? _lastReportedCrash;

    private static string PreferencesPath => Path.Combine(LocalInsights.Root, "preferences.json");
    // Older queues can contain developer data labeled Stable. Leave them untouched and never migrate them.
    private static string QueuePath => Path.Combine(LocalInsights.Root, "release-queue.jsonl");
    private static string HeartbeatPath => Path.Combine(LocalInsights.Root, "release-heartbeat.txt");
    private static string FlushLockPath => Path.Combine(LocalInsights.Root, "release-flush.lock");
    private static string ReportedCrashArtifactsPath => Path.Combine(LocalInsights.Root, "reported-crash-artifacts.txt");
    private static string LastSessionMetaPath => Path.Combine(LocalInsights.Root, "last-session-meta.json");

    internal static bool IsCliSurface => string.Equals(_surface, "Cli", StringComparison.OrdinalIgnoreCase);

    internal static string Version
    {
        get
        {
            if (ReleaseChannel.BetaTag is { } beta) return beta[1..];
            var v = typeof(InsightsUpload).Assembly.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "unknown";
        }
    }

    internal static string Channel => _testEndpoint == null ? InsightsUploadPolicy.ProductionChannel ?? "Dev" : "Dev";

    internal static bool IsDetailedEnabled => ReadPreferences().DetailedEnabled;
    internal static bool CanUpload => _testEndpoint == null
        ? InsightsUploadPolicy.ProductionChannel != null
        : _testUploadEnabled;

    internal static void ResetForTests(string root, Uri endpoint, bool eligible = true, string surface = "Gui")
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttp || !endpoint.IsLoopback ||
            endpoint.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new ArgumentException("Insight tests must use a numeric HTTP loopback address.", nameof(endpoint));

        StopScheduling();
        LocalInsights.OverrideRootForTests(root);
        lock (PrefLock)
        {
            _cachedPrefs = null;
            _cachedPrefsWriteUtc = DateTime.MinValue;
            try { _detailAbort.Dispose(); } catch { }
            _detailAbort = new CancellationTokenSource();
        }
        _testEndpoint = endpoint;
        _testUploadEnabled = eligible;
        _surface = surface;
        _distribution = "Test";
        _envProvider = null;
        _wake = new SemaphoreSlim(0, 1);
        _closing = new CancellationTokenSource();
        _reopened = new CancellationTokenSource();
        _started = 0;
        _closingFlag = 0;
        _authFailed = 0;
        _consecutiveFailures = 0;
        Volatile.Write(ref _nextAllowedSendTicks, DateTimeOffset.MinValue.UtcTicks);
        Volatile.Write(ref _serverRetryTicks, DateTimeOffset.MinValue.UtcTicks);
        Volatile.Write(ref _lastFailureUtcTicks, DateTimeOffset.MinValue.UtcTicks);
        _lastReportedCrash = null;
        _sessionStartUtc = DateTimeOffset.UtcNow;
        _sessionId = Guid.NewGuid();
        _previousSessionMeta = null;
        _sessionMetaLoaded = false;
        _startupMs = null;
        _uncleanPrevExit = false;
    }

    internal static void ConfigureContext(string surface, string? distribution = null, Func<EnvironmentSnapshot?>? envProvider = null)
    {
        if (!string.IsNullOrWhiteSpace(surface)) _surface = surface;
        if (!string.IsNullOrWhiteSpace(distribution)) _distribution = distribution;
        if (envProvider != null) _envProvider = envProvider;
    }

    private static readonly Preferences UnreadablePreferences = new(DetailedEnabled: false, LegacyOptOut: true);

    internal static Preferences ReadPreferences()
    {
        DateTime diskWrite = DateTime.MinValue;
        try
        {
            diskWrite = File.GetLastWriteTimeUtc(PreferencesPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return UnreadablePreferences; }

        lock (PrefLock)
        {
            if (_cachedPrefs != null && diskWrite == _cachedPrefsWriteUtc) return _cachedPrefs;
        }
        Preferences loaded = LoadPreferencesFromDisk();
        if (ReferenceEquals(loaded, UnreadablePreferences)) return loaded;
        lock (PrefLock)
        {
            _cachedPrefs = loaded;
            _cachedPrefsWriteUtc = diskWrite;
            return _cachedPrefs;
        }
    }

    private static Preferences LoadPreferencesFromDisk()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(PreferencesPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return UnreadablePreferences;
            string? inst = TryGetString(root, "installation") ?? TryGetString(root, "Installation");
            string? token = TryGetString(root, "token") ?? TryGetString(root, "Token");
            bool? detailed = TryGetBool(root, "detailedEnabled") ?? TryGetBool(root, "DetailedEnabled");
            // A v1 user who explicitly disabled usage should not start sending v2 heartbeats.
            bool legacyOptOut = TryGetBool(root, "legacyOptOut") ??
                (detailed == null && (TryGetBool(root, "usage") ?? TryGetBool(root, "Usage")) == false);
            return new Preferences(detailed ?? !legacyOptOut, inst, token, legacyOptOut);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Preferences(DetailedEnabled: true);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return UnreadablePreferences;
        }
    }

    internal static void SetDetailedEnabled(bool enabled)
    {
        bool needsHeartbeat = false;
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            var updated = current with { DetailedEnabled = enabled, LegacyOptOut = !enabled && current.LegacyOptOut };
            if (CanUpload && !updated.LegacyOptOut) updated = EnsureIdentity(updated);
            SavePreferencesLocked(updated);
            if (!enabled && CanUpload)
            {
                CancellationTokenSource oldCts;
                lock (PrefLock)
                {
                    oldCts = _detailAbort;
                    _detailAbort = new CancellationTokenSource();
                }
                try { oldCts.Cancel(); } catch { }
                try { oldCts.Dispose(); } catch { }

                var all = ReadQueueLocked();
                bool droppedSession = all.Any(l => l.Type == "session_start");
                var kept = all.Where(l => !updated.LegacyOptOut && l.Type == "heartbeat").ToList();
                if (kept.Count != all.Count) RewriteQueueLocked(kept);
                if (droppedSession && kept.Count == 0)
                {
                    RemoveSurfaceMarkersLocked(_surface);
                    needsHeartbeat = true;
                }
            }
        });
        if (needsHeartbeat) QueueHeartbeatIfNeeded();
    }

    private static bool IsValidHex(string? value, int exactLen)
    {
        if (value == null || value.Length != exactLen) return false;
        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c)) return false;
        }
        return true;
    }

    private static Preferences EnsureIdentity(Preferences prefs)
    {
        if (IsValidHex(prefs.Installation, 32) && IsValidHex(prefs.Token, 64))
            return prefs;
        return prefs with
        {
            Installation = Guid.NewGuid().ToString("N"),
            Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32))
        };
    }

    private static string? TryGetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool? TryGetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : null;

    private static void SavePreferencesLocked(Preferences prefs)
    {
        Directory.CreateDirectory(LocalInsights.Root);
        LocalInsights.WriteAtomic(PreferencesPath, prefs, Json);
        DateTime writeUtc = DateTime.UtcNow;
        try { writeUtc = File.GetLastWriteTimeUtc(PreferencesPath); } catch { }
        lock (PrefLock)
        {
            _cachedPrefs = prefs;
            _cachedPrefsWriteUtc = writeUtc;
        }
    }

    internal static void EnsureInitialized(string? surface = null, string? distribution = null)
    {
        ConfigureContext(surface ?? _surface, distribution);
        if (CanUpload) EnsureUploadIdentity();
    }

    internal static void Start(string? surface = null, string? distribution = null, Func<EnvironmentSnapshot?>? envProvider = null)
    {
        ConfigureContext(surface ?? _surface, distribution, envProvider);
        if (!CanUpload || Interlocked.Exchange(ref _started, 1) != 0) return;

        EnsureUploadIdentity();
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            EnsureSessionMetaLoadedAndSavedLocked(current);
        });
        _ = Task.Run(RunWorkerAsync);
    }

    private static void EnsureSessionMetaLoadedAndSavedLocked(Preferences current)
    {
        if (!CanUpload || current.LegacyOptOut || !current.DetailedEnabled) return;
        if (_sessionMetaLoaded) return;

        try
        {
            if (File.Exists(LastSessionMetaPath))
            {
                _previousSessionMeta = JsonSerializer.Deserialize<SessionMeta>(File.ReadAllBytes(LastSessionMetaPath), Json);
            }
        }
        catch
        {
            _previousSessionMeta = null;
        }

        try
        {
            Directory.CreateDirectory(LocalInsights.Root);
            LocalInsights.WriteAtomic(LastSessionMetaPath, new SessionMeta(Version, Channel, _sessionStartUtc), Json);
        }
        catch { /* best effort */ }

        _sessionMetaLoaded = true;
    }

    private static void EnsureUploadIdentity()
    {
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            if (current.LegacyOptOut) return;
            var identified = EnsureIdentity(current);
            if (!ReferenceEquals(identified, current)) SavePreferencesLocked(identified);
        });
    }

    internal static void QueueStartupHeartbeat(int? startupMs = null, bool uncleanPrevExit = false)
    {
        if (!CanUpload) return;
        if (startupMs.HasValue) _startupMs = Math.Max(0, startupMs.Value);
        _uncleanPrevExit = uncleanPrevExit;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(3), _closing.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            var prefs = ReadPreferences();
            if (prefs.DetailedEnabled)
            {
                QueueSessionStart();
            }
            else
            {
                QueueHeartbeatIfNeeded();
            }
            WakeWorker();
        });
    }

    private static HashSet<string> ReadTodayMarkersLocked(string installation, string todayDate)
    {
        var markers = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(HeartbeatPath)) return markers;
        string prefix = $"{installation}/{todayDate}/";
        try
        {
            foreach (string raw in File.ReadLines(HeartbeatPath, Utf8NoBom))
            {
                string line = raw.TrimStart('\uFEFF').Trim();
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                    markers.Add(line);
            }
        }
        catch { /* rewrite below */ }
        return markers;
    }

    private static void WriteTodayMarkersLocked(string installation, string todayDate, params string[] keysToAdd)
    {
        try
        {
            Directory.CreateDirectory(LocalInsights.Root);
            var markers = ReadTodayMarkersLocked(installation, todayDate);
            foreach (string key in keysToAdd)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    markers.Add(key);
            }
            var ordered = markers.OrderBy(m => m, StringComparer.Ordinal).ToArray();
            string tmp = HeartbeatPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(tmp, ordered, Utf8NoBom);
                File.Move(tmp, HeartbeatPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch { }
    }

    private static void RemoveSurfaceMarkersLocked(string surface)
    {
        if (!File.Exists(HeartbeatPath)) return;
        try
        {
            string exactSuffix = "/" + surface;
            string scopedPrefix = "/" + surface + ":";
            var kept = File.ReadLines(HeartbeatPath, Utf8NoBom)
                .Select(line => line.TrimStart('\uFEFF').Trim())
                .Where(line => line.Length > 0
                    && !line.EndsWith(exactSuffix, StringComparison.Ordinal)
                    && !line.Contains(scopedPrefix, StringComparison.Ordinal))
                .ToArray();
            if (kept.Length == 0)
            {
                File.Delete(HeartbeatPath);
                return;
            }
            string tmp = HeartbeatPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(tmp, kept, Utf8NoBom);
                File.Move(tmp, HeartbeatPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch { }
    }

    internal static void QueueHeartbeatIfNeeded()
    {
        if (!CanUpload) return;
        bool queued = false;
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            if (current.LegacyOptOut) return;
            var prefs = EnsureIdentity(current);
            if (prefs.Installation == null) return;
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);

            var now = DateTimeOffset.UtcNow;
            string today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string dayKey = $"{prefs.Installation}/{today}/{_surface}";
            if (ReadTodayMarkersLocked(prefs.Installation, today).Contains(dayKey))
                return;

            var ev = new
            {
                eventId = Guid.NewGuid(),
                type = "heartbeat",
                occurredAt = now,
                appVersion = Version,
                channel = Channel,
                surface = _surface
            };
            AppendEventLocked(ev);
            WriteTodayMarkersLocked(prefs.Installation, today, dayKey);
            queued = true;
        });
        if (queued) WakeWorker();
    }

    internal static void QueueCliSessionStartIfNeeded()
    {
        if (!CanUpload) return;
        var initial = ReadPreferences();
        if (initial.LegacyOptOut) return;
        if (!initial.DetailedEnabled)
        {
            QueueHeartbeatIfNeeded();
            return;
        }

        bool alreadySentToday = false;
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            if (current.LegacyOptOut || !current.DetailedEnabled) { alreadySentToday = true; return; }
            var prefs = EnsureIdentity(current);
            if (prefs.Installation == null) { alreadySentToday = true; return; }
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath))
                SavePreferencesLocked(prefs);

            string today = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string sessionKey = $"{prefs.Installation}/{today}/Cli:session";
            if (ReadTodayMarkersLocked(prefs.Installation, today).Contains(sessionKey))
                alreadySentToday = true;
        });
        if (alreadySentToday) return;

        EnvironmentSnapshot env;
        try { env = _envProvider?.Invoke() ?? CollectDefaultEnvironment(); }
        catch { env = CollectDefaultEnvironment(); }

        bool queued = false;
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            if (current.LegacyOptOut || !current.DetailedEnabled) return;
            var prefs = EnsureIdentity(current);
            if (prefs.Installation == null) return;
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath))
                SavePreferencesLocked(prefs);

            var now = DateTimeOffset.UtcNow;
            string today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string dayKey = $"{prefs.Installation}/{today}/{_surface}";
            string sessionKey = $"{prefs.Installation}/{today}/Cli:session";
            if (ReadTodayMarkersLocked(prefs.Installation, today).Contains(sessionKey))
                return;

            EnsureSessionMetaLoadedAndSavedLocked(prefs);
            var ev = new
            {
                eventId = Guid.NewGuid(),
                type = "session_start",
                occurredAt = now,
                appVersion = Version,
                channel = Channel,
                surface = _surface,
                sessionId = _sessionId,
                prevVersion = _previousSessionMeta?.Version,
                startupMs = _startupMs,
                uncleanPrevExit = _uncleanPrevExit,
                os = env.Os,
                osBuild = env.OsBuild,
                arch = env.Arch,
                distribution = env.Distribution ?? _distribution,
                gpuVendor = env.GpuVendor,
                gpuModel = env.GpuModel,
                gpuDriver = env.GpuDriver,
                hwEncodersMask = env.HwEncodersMask,
                locale = env.Locale,
                appLanguage = env.AppLanguage,
                ramBucket = env.RamBucket,
                cpuBucket = env.CpuBucket,
                settingsSnapshot = env.SettingsSnapshot
            };
            AppendEventLocked(ev);
            WriteTodayMarkersLocked(prefs.Installation, today, dayKey, sessionKey);
            queued = true;
        });
        if (queued) WakeWorker();
    }

    internal static void QueueSessionStart(int? startupMs = null, bool? uncleanPrevExit = null)
    {
        if (!CanUpload) return;
        if (startupMs.HasValue) _startupMs = Math.Max(0, startupMs.Value);
        if (uncleanPrevExit.HasValue) _uncleanPrevExit = uncleanPrevExit.Value;
        var prefs = ReadPreferences();
        if (!prefs.DetailedEnabled)
        {
            QueueHeartbeatIfNeeded();
            return;
        }

        EnvironmentSnapshot env;
        try { env = _envProvider?.Invoke() ?? CollectDefaultEnvironment(); }
        catch { env = CollectDefaultEnvironment(); }

        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            var cur = EnsureIdentity(current);
            if (!cur.DetailedEnabled || cur.Installation == null) return;
            if (!ReferenceEquals(current, cur) || !File.Exists(PreferencesPath)) SavePreferencesLocked(cur);
            EnsureSessionMetaLoadedAndSavedLocked(cur);
            var now = DateTimeOffset.UtcNow;
            string today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var ev = new
            {
                eventId = Guid.NewGuid(),
                type = "session_start",
                occurredAt = now,
                appVersion = Version,
                channel = Channel,
                surface = _surface,
                sessionId = _sessionId,
                prevVersion = _previousSessionMeta?.Version,
                startupMs = _startupMs,
                uncleanPrevExit = _uncleanPrevExit,
                os = env.Os,
                osBuild = env.OsBuild,
                arch = env.Arch,
                distribution = env.Distribution ?? _distribution,
                gpuVendor = env.GpuVendor,
                gpuModel = env.GpuModel,
                gpuDriver = env.GpuDriver,
                hwEncodersMask = env.HwEncodersMask,
                locale = env.Locale,
                appLanguage = env.AppLanguage,
                ramBucket = env.RamBucket,
                cpuBucket = env.CpuBucket,
                settingsSnapshot = env.SettingsSnapshot
            };
            AppendEventLocked(ev);
            string dayKey = $"{cur.Installation}/{today}/{_surface}";
            WriteTodayMarkersLocked(cur.Installation, today, dayKey);
        });
        WakeWorker();
    }

    internal static void QueueUpdateEvent(
        string action,
        string? targetVersion = null,
        string? errorCode = null,
        string? nativeCode = null)
    {
        if (!CanUpload || string.IsNullOrWhiteSpace(action)) return;
        if (!ReadPreferences().DetailedEnabled) return;

        bool queued = false;
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            if (current.LegacyOptOut || !current.DetailedEnabled) return;
            var prefs = EnsureIdentity(current);
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath))
                SavePreferencesLocked(prefs);

            string? normTarget = string.IsNullOrWhiteSpace(targetVersion)
                ? null
                : targetVersion.Trim().TrimStart('v', 'V');
            var ev = new
            {
                eventId = Guid.NewGuid(),
                type = "update_event",
                occurredAt = DateTimeOffset.UtcNow,
                appVersion = Version,
                channel = Channel,
                surface = _surface,
                action = action.Trim(),
                targetVersion = normTarget,
                errorCode = string.IsNullOrWhiteSpace(errorCode) ? null : errorCode.Trim(),
                nativeCode = string.IsNullOrWhiteSpace(nativeCode) ? null : nativeCode.Trim()
            };
            AppendEventLocked(ev);
            queued = true;
        });
        if (queued) WakeWorker(allowEarlyRetryProbe: true);
    }

    internal static void QueueTask(LocalInsights.TaskResult task, ErrorSummary[] errors)
    {
        if (!CanUpload) return;
        QueueHeartbeatIfNeeded();
        if (!ReadPreferences().DetailedEnabled) return;

        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            var prefs = EnsureIdentity(current);
            if (!prefs.DetailedEnabled) return;
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);

            var now = DateTimeOffset.UtcNow;
            if (task.Routes.Length > 0 || task.Status != null)
            {
                int live = task.Routes.Sum(r => r.Exported);
                int img = task.Routes.Sum(r => r.Images);
                int vid = task.Routes.Sum(r => r.Videos);
                int fail = task.Routes.Sum(r => r.Failed);
                int cancel = task.Routes.Sum(r => r.Cancelled);
                int skip = task.Routes.Sum(r => r.Skipped);
                int unsup = task.Routes.Sum(r => r.Unsupported);
                int notNeed = task.Routes.Sum(r => r.NotNeeded);
                int succeededItems = task.SucceededItems > 0
                    ? task.SucceededItems
                    : task.Routes.Sum(r => r.SucceededItems);
                string selection = task.Routes.Select(r => r.Selection).FirstOrDefault(s => !string.IsNullOrEmpty(s))
                    ?? (string.IsNullOrWhiteSpace(task.Selection) ? "Unknown" : task.Selection);

                var taskEv = new
                {
                    eventId = task.Id,
                    taskId = task.Id,
                    type = "task_completed",
                    occurredAt = now,
                    appVersion = Version,
                    channel = Channel,
                    surface = _surface,
                    operation = task.Operation,
                    selection,
                    taskStatus = task.Status ?? "Completed",
                    durationMs = task.DurationMs,
                    totalItems = task.TotalItems,
                    succeededItems,
                    liveCount = live,
                    imageCount = img,
                    videoCount = vid,
                    failedCount = fail,
                    cancelledCount = cancel,
                    skippedCount = skip,
                    unsupportedCount = unsup,
                    notNeededCount = notNeed,
                    remuxCount = task.RemuxCount,
                    reencodeCount = task.ReencodeCount,
                    hdrDegradedCount = task.HdrDegradedCount,
                    hwFallbackCount = task.HwFallbackCount,
                    scanIssues = task.ScanIssues,
                    editFeaturesMask = task.EditFeaturesMask,
                    mediaSample = task.MediaSample,
                    routes = task.Routes.Select(r => new
                    {
                        operation = r.Operation,
                        sourceProtocol = r.Source,
                        targetProtocol = r.Target,
                        requestedFormat = r.Format,
                        actualFormat = r.ActualFormat,
                        cameraModel = r.Camera,
                        selectedEncoder = r.SelectedEncoder,
                        liveCount = r.Exported,
                        imageCount = r.Images,
                        videoCount = r.Videos,
                        failedCount = r.Failed,
                        cancelledCount = r.Cancelled,
                        skippedCount = r.Skipped,
                        unsupportedCount = r.Unsupported,
                        notNeededCount = r.NotNeeded,
                        succeededItems = r.SucceededItems,
                        avgDurationMs = r.AvgDurationMs
                    }).ToArray()
                };
                AppendEventLocked(taskEv);
            }

            foreach (var err in errors)
            {
                var errEv = new
                {
                    eventId = Guid.NewGuid(),
                    taskId = task.Id,
                    type = "error_occurred",
                    occurredAt = now,
                    appVersion = Version,
                    channel = Channel,
                    surface = _surface,
                    operation = task.Operation,
                    stage = err.Error.Stage,
                    subStage = err.Error.SubStage,
                    category = err.Error.Category ?? "Internal",
                    exceptionType = err.Error.ExceptionType,
                    errorCode = err.Error.Code,
                    nativeCode = err.Error.NativeCode,
                    hresult = err.Error.HResult,
                    fingerprint = err.Error.Fingerprint,
                    stackSummary = err.Error.StackSummary,
                    sourceProtocol = err.Source,
                    targetProtocol = err.Target,
                    requestedFormat = err.Format,
                    selectedEncoder = err.SelectedEncoder,
                    fallbackReason = err.FallbackReason,
                    cameraModel = err.Camera,
                    mediaProfile = err.MediaProfile,
                    occurrences = err.Count
                };
                AppendEventLocked(errEv);
            }
        });
        WakeWorker(allowEarlyRetryProbe: true);
    }

    internal static void QueueException(string operation, string stage, Exception error, bool immediate = false)
    {
        if (!CanUpload || error is OperationCanceledException) return;
        if (immediate)
        {
            QueueCrashAndTryFlush(stage, error);
            return;
        }
        QueueDiagnostic(operation, LocalInsights.Describe(error, stage, operationOverride: operation));
    }

    internal static void QueueDiagnostic(string operation, LocalInsights.Fault fault, bool crash = false)
    {
        if (!CanUpload || !ReadPreferences().DetailedEnabled) return;
        if (crash)
        {
            QueueCrashFaultAndTryFlush(fault.Stage, fault);
            return;
        }

        string normOp = LocalInsights.NormalizeOperation(operation);
        string? nativeCode = fault.NativeCode
            ?? (!string.IsNullOrWhiteSpace(fault.Evidence)
                && !string.Equals(fault.Evidence, fault.Code, StringComparison.Ordinal)
                && !string.Equals(fault.Evidence, fault.ExceptionType, StringComparison.Ordinal)
                ? fault.Evidence
                : null);
        string? rawFp = fault.Fingerprint;
        if (rawFp != null && LocalInsights.ActiveOperation == null)
        {
            string nullOpFp = LocalInsights.ComputeFingerprint(
                null, fault.Stage, fault.ExceptionType, fault.Code, fault.NativeCode, fault.StackSummary);
            if (string.Equals(rawFp, nullOpFp, StringComparison.Ordinal))
                rawFp = null;
        }
        string fingerprint = rawFp
            ?? LocalInsights.ComputeFingerprint(normOp, fault.Stage, fault.ExceptionType, fault.Code, nativeCode, fault.StackSummary);
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            var prefs = EnsureIdentity(current);
            if (!prefs.DetailedEnabled) return;
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);
            var errEv = new
            {
                eventId = Guid.NewGuid(),
                type = "error_occurred",
                occurredAt = DateTimeOffset.UtcNow,
                appVersion = Version,
                channel = Channel,
                surface = _surface,
                operation = normOp,
                stage = fault.Stage,
                subStage = fault.SubStage,
                category = fault.Category ?? "Internal",
                exceptionType = fault.ExceptionType,
                errorCode = fault.Code,
                nativeCode,
                hresult = fault.HResult,
                fingerprint,
                stackSummary = fault.StackSummary,
                occurrences = 1
            };
            AppendEventLocked(errEv);
        });
        WakeWorker(allowEarlyRetryProbe: true);
    }

    internal static void QueueCrashAndTryFlush(string crashSource, Exception error)
    {
        if (!CanUpload || !ReadPreferences().DetailedEnabled) return;
        if (ReferenceEquals(Interlocked.Exchange(ref _lastReportedCrash, error), error)) return;
        var fault = LocalInsights.Describe(error, crashSource, operationOverride: "Crash");
        QueueCrashFaultAndTryFlush(crashSource, fault);
    }

    internal static void QueueCrashDeferred(string crashSource, Exception error)
    {
        if (!CanUpload || !ReadPreferences().DetailedEnabled) return;
        if (ReferenceEquals(Interlocked.Exchange(ref _lastReportedCrash, error), error)) return;
        var fault = LocalInsights.Describe(error, crashSource, operationOverride: "Crash");
        bool queued = false;
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            var prefs = EnsureIdentity(current);
            if (prefs.LegacyOptOut || !prefs.DetailedEnabled) return;
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);

            var crashEv = new
            {
                eventId = Guid.NewGuid(),
                type = "crash_reported",
                occurredAt = DateTimeOffset.UtcNow,
                appVersion = Version,
                channel = Channel,
                surface = _surface,
                crashSource,
                exceptionType = fault.ExceptionType ?? fault.Code,
                hresult = fault.HResult,
                fingerprint = fault.Fingerprint,
                stackSummary = fault.StackSummary,
                activeOperation = LocalInsights.ActiveOperation,
                uptimeSec = (int)Math.Max(0, (DateTimeOffset.UtcNow - _sessionStartUtc).TotalSeconds)
            };
            AppendEventLocked(crashEv);
            queued = true;
        });
        if (queued) WakeWorker(allowEarlyRetryProbe: true);
    }

    internal static void ReportPendingNativeCrashArtifacts(string logDirectory, bool lastSessionCrashed = false)
    {
        if (!CanUpload) return;
        bool hasLogDir = !string.IsNullOrWhiteSpace(logDirectory) && Directory.Exists(logDirectory);
        if (!hasLogDir && !lastSessionCrashed) return;
        if (!ReadPreferences().DetailedEnabled) return;

        bool queued = false;
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            if (current.LegacyOptOut || !current.DetailedEnabled) return;
            var prefs = EnsureIdentity(current);
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath))
                SavePreferencesLocked(prefs);

            EnsureSessionMetaLoadedAndSavedLocked(prefs);
            string prevVersion = !string.IsNullOrWhiteSpace(_previousSessionMeta?.Version)
                ? _previousSessionMeta!.Version!
                : Version;
            string prevChannel = !string.IsNullOrWhiteSpace(_previousSessionMeta?.Channel)
                ? _previousSessionMeta!.Channel!
                : Channel;

            var reported = new HashSet<string>(StringComparer.Ordinal);
            if (File.Exists(ReportedCrashArtifactsPath))
            {
                try
                {
                    foreach (string raw in File.ReadLines(ReportedCrashArtifactsPath, Utf8NoBom))
                    {
                        string line = raw.TrimStart('\uFEFF').Trim();
                        if (line.Length > 0) reported.Add(line);
                    }
                }
                catch { /* best effort */ }
            }

            bool dirty = false;
            bool reportedNewArtifact = false;
            bool managedCrashCovered = _previousSessionMeta?.FatalCrashReported == true;

            if (hasLogDir)
            {
                string timeoutPath = Path.Combine(logDirectory, "shutdown-timeout.txt");
                try
                {
                    if (File.Exists(timeoutPath))
                    {
                        var fi = new FileInfo(timeoutPath);
                        string key = $"shutdown-timeout.txt|{fi.LastWriteTimeUtc.Ticks}";
                        if (!reported.Contains(key))
                        {
                            string? stage = null;
                            string? parsedVersion = null;
                            try
                            {
                                string content = File.ReadAllText(timeoutPath, Utf8NoBom);
                                var stageMatch = System.Text.RegularExpressions.Regex.Match(content, @"\bStage=([A-Za-z0-9._-]+)");
                                if (stageMatch.Success) stage = stageMatch.Groups[1].Value;
                                var verMatch = System.Text.RegularExpressions.Regex.Match(content, @"\bVersion=([A-Za-z0-9._+-]+)");
                                if (verMatch.Success) parsedVersion = verMatch.Groups[1].Value.TrimStart('v', 'V');
                            }
                            catch { }

                            string fp = LocalInsights.ComputeFingerprint(
                                "Shutdown", "ShutdownTimeout", "ShutdownTimeout", stage ?? "Timeout", "0x000005b4", stage);
                            var ev = new
                            {
                                eventId = Guid.NewGuid(),
                                type = "crash_reported",
                                occurredAt = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                                appVersion = parsedVersion ?? prevVersion,
                                channel = prevChannel,
                                surface = _surface,
                                crashSource = "ShutdownTimeout",
                                exceptionType = "ShutdownTimeout",
                                hresult = "0x000005b4",
                                fingerprint = fp,
                                stackSummary = stage != null ? $"Shutdown.Stage:{stage}" : null,
                                activeOperation = "Shutdown",
                                uptimeSec = 0
                            };
                            AppendEventLocked(ev);
                            reported.Add(key);
                            queued = true;
                            dirty = true;
                            reportedNewArtifact = true;
                        }
                    }
                }
                catch { /* ignore artifact read failure */ }

                string dumpDir = Path.Combine(logDirectory, "Dumps");
                try
                {
                    if (Directory.Exists(dumpDir))
                    {
                        foreach (string dumpPath in Directory.EnumerateFiles(dumpDir, "*.dmp"))
                        {
                            string fileName = Path.GetFileName(dumpPath);
                            if (fileName.StartsWith("crash-UI-", StringComparison.OrdinalIgnoreCase) ||
                                fileName.StartsWith("crash-AppDomain-", StringComparison.OrdinalIgnoreCase) ||
                                fileName.StartsWith("crash-TaskScheduler-", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!fileName.StartsWith("crash-TaskScheduler-", StringComparison.OrdinalIgnoreCase))
                                {
                                    var mfi = new FileInfo(dumpPath);
                                    string mkey = $"{fileName}|{mfi.LastWriteTimeUtc.Ticks}";
                                    if (!reported.Contains(mkey))
                                    {
                                        reported.Add(mkey);
                                        dirty = true;
                                        managedCrashCovered = true;
                                    }
                                }
                                continue;
                            }

                            var fi = new FileInfo(dumpPath);
                            string key = $"{fileName}|{fi.LastWriteTimeUtc.Ticks}";
                            if (!reported.Contains(key))
                            {
                                bool dumpFromPrevSession = _previousSessionMeta != null &&
                                    !string.IsNullOrWhiteSpace(_previousSessionMeta.Version) &&
                                    (_testEndpoint != null
                                        ? fi.LastWriteTimeUtc <= DateTime.UtcNow.AddSeconds(1)
                                        : fi.LastWriteTimeUtc <= _sessionStartUtc.UtcDateTime);
                                string dumpVersion = dumpFromPrevSession ? prevVersion : Version;
                                string dumpChannel = dumpFromPrevSession ? prevChannel : Channel;

                                var dumpInfo = MiniDumpHeaderReader.TryRead(dumpPath);
                                string? hresult = dumpInfo?.ExceptionCodeHex;
                                string? stackSummary = dumpInfo is { ModuleName.Length: > 0, ModuleRvaHex.Length: > 0 }
                                    ? $"{dumpInfo.ModuleName}+{dumpInfo.ModuleRvaHex}"
                                    : dumpInfo?.ModuleName;
                                string fp = dumpInfo != null
                                    ? LocalInsights.ComputeFingerprint(
                                        "Crash", "NativeDump", "NativeCrash", dumpInfo.ExceptionCodeHex, dumpInfo.ModuleName, stackSummary)
                                    : LocalInsights.ComputeFingerprint(
                                        "Crash", "NativeDump", "NativeCrash", "NativeDump", null, null);

                                var ev = new
                                {
                                    eventId = Guid.NewGuid(),
                                    type = "crash_reported",
                                    occurredAt = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                                    appVersion = dumpVersion,
                                    channel = dumpChannel,
                                    surface = _surface,
                                    crashSource = "NativeDump",
                                    exceptionType = "NativeCrash",
                                    hresult,
                                    fingerprint = fp,
                                    stackSummary,
                                    activeOperation = (string?)null,
                                    uptimeSec = 0
                                };
                                AppendEventLocked(ev);
                                reported.Add(key);
                                queued = true;
                                dirty = true;
                                reportedNewArtifact = true;
                            }
                        }
                    }
                }
                catch { /* ignore dump enumeration failure */ }
            }

            if (lastSessionCrashed && !reportedNewArtifact && !managedCrashCovered)
            {
                string uncleanKey = _previousSessionMeta != null
                    ? $"unclean-exit|{_previousSessionMeta.StartedUtc.UtcTicks}"
                    : $"unclean-exit|session-{_sessionId:N}";
                if (!reported.Contains(uncleanKey))
                {
                    string fp = LocalInsights.ComputeFingerprint(
                        "Crash", "UncleanExit", "UncleanShutdown", "UncleanExit", null, null);
                    var ev = new
                    {
                        eventId = Guid.NewGuid(),
                        type = "crash_reported",
                        occurredAt = DateTimeOffset.UtcNow,
                        appVersion = prevVersion,
                        channel = prevChannel,
                        surface = _surface,
                        crashSource = "UncleanExit",
                        exceptionType = "UncleanShutdown",
                        hresult = (string?)null,
                        fingerprint = fp,
                        stackSummary = (string?)null,
                        activeOperation = (string?)null,
                        uptimeSec = 0
                    };
                    AppendEventLocked(ev);
                    reported.Add(uncleanKey);
                    queued = true;
                    dirty = true;
                }
            }

            if (dirty)
            {
                try
                {
                    Directory.CreateDirectory(LocalInsights.Root);
                    var toWrite = reported.Count > 200
                        ? reported.Skip(reported.Count - 200).ToArray()
                        : reported.ToArray();
                    string tmp = ReportedCrashArtifactsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllLines(tmp, toWrite, Utf8NoBom);
                        File.Move(tmp, ReportedCrashArtifactsPath, overwrite: true);
                    }
                    finally
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    }
                }
                catch { }
            }
        });
        if (queued) WakeWorker();
    }

    private static void QueueCrashFaultAndTryFlush(string crashSource, LocalInsights.Fault fault)
    {
        LocalInsights.WithStore(() =>
        {
            var current = ReadPreferences();
            var prefs = EnsureIdentity(current);
            if (!prefs.DetailedEnabled) return;
            if (!ReferenceEquals(current, prefs) || !File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);
            EnsureSessionMetaLoadedAndSavedLocked(prefs);

            var crashEv = new
            {
                eventId = Guid.NewGuid(),
                type = "crash_reported",
                occurredAt = DateTimeOffset.UtcNow,
                appVersion = Version,
                channel = Channel,
                surface = _surface,
                crashSource,
                exceptionType = fault.ExceptionType ?? fault.Code,
                hresult = fault.HResult,
                fingerprint = fault.Fingerprint,
                stackSummary = fault.StackSummary,
                activeOperation = LocalInsights.ActiveOperation,
                uptimeSec = (int)Math.Max(0, (DateTimeOffset.UtcNow - _sessionStartUtc).TotalSeconds)
            };
            AppendEventLocked(crashEv);
            try
            {
                LocalInsights.WriteAtomic(LastSessionMetaPath,
                    new SessionMeta(Version, Channel, _sessionStartUtc, FatalCrashReported: true), Json);
            }
            catch { /* best effort */ }
        });

        // Best-effort 800ms flush so crashes can still be captured even if user never reopens
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            SendOnceAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch { /* Already safely persisted in the release queue for the next startup */ }
    }

    internal static async Task<bool> SyncAsync(CancellationToken cancellationToken)
    {
        if (!CanUpload) return true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        await DrainWithRetryAsync(maxAttemptsPerBatch: 2, perAttemptTimeout: TimeSpan.FromSeconds(4), deadline.Token).ConfigureAwait(false);
        return !HasQueuedEvents();
    }

    internal static void NotifyReopened()
    {
        try { _reopened.Cancel(); } catch { }
    }

    internal static void StopScheduling()
    {
        Interlocked.Exchange(ref _closingFlag, 1);
        try { _closing.Cancel(); } catch { }
        WakeWorker();
    }

    /// <summary>
    /// Called by GUI after window is already closed immediately.
    /// Sends silently in background: try once (3s) -> if failed retry once (3s) -> exit cleanly.
    /// </summary>
    internal static async Task FinishAsync(TimeSpan budget)
    {
        StopScheduling();
        if (!CanUpload || budget <= TimeSpan.Zero || !HasQueuedEvents()) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_reopened.Token);
        cts.CancelAfter(budget);
        await DrainWithRetryAsync(maxAttemptsPerBatch: 2, perAttemptTimeout: TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Called by the detached CLI flush child process (--internal-insights-flush).
    /// Holds single-instance flush.lock so concurrent CLI calls never spawn multiple flush processes.
    /// Sends once (3s), retries once on failure (3s), sweeps any new lines appended while sending, then exits.
    /// </summary>
    internal static async Task FlushCliAsync(TimeSpan totalBudget)
    {
        StopScheduling();
        if (!CanUpload || totalBudget <= TimeSpan.Zero) return;
        using var flushLock = TryAcquireFlushLock();
        if (flushLock == null) return;

        using var cts = new CancellationTokenSource(totalBudget);
        // Sweep loop: after draining current queue, check once more for records written by concurrent CLI runs
        for (int sweep = 0; sweep < 3 && !cts.IsCancellationRequested; sweep++)
        {
            if (HasQueuedEvents())
            {
                bool ok = await DrainWithRetryAsync(maxAttemptsPerBatch: 2, perAttemptTimeout: TimeSpan.FromSeconds(3), cts.Token).ConfigureAwait(false);
                if (!ok) break;
            }
            if (!HasQueuedEvents())
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(150), cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (!HasQueuedEvents()) break;
            }
        }
    }

    internal static bool HasQueuedEvents()
    {
        if (!CanUpload) return false;
        try
        {
            return File.Exists(QueuePath) && new FileInfo(QueuePath).Length > 0;
        }
        catch { return false; }
    }

    internal static bool HasSendableRecords() => HasQueuedEvents();

    internal static void TryStartCliFlush()
    {
        if (!OperatingSystem.IsWindows() || !CanUpload || !HasQueuedEvents()) return;
        // Single-instance guard: if a flush child process is already running, do not fork another one
        using (var probeLock = TryAcquireFlushLock())
        {
            if (probeLock == null) return;
        }

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(executable))
            return;

        // A marked, framework-dependent CLI can also be invoked as dotnet livephotobox-boot.dll.
        string? managedEntry = null;
        if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            // argv[0] is the managed entry path under the dotnet host. Unlike Assembly.Location,
            // this API is also supported when Core is compiled as part of the single-file payload.
            managedEntry = Environment.GetCommandLineArgs()[0];
            if (!managedEntry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !File.Exists(managedEntry))
                return;
            managedEntry = Path.GetFullPath(managedEntry);
        }

        try
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (managedEntry != null) start.ArgumentList.Add(managedEntry);
            start.ArgumentList.Add("--internal-insights-flush");
            using var process = Process.Start(start);
            if (process == null) return;
            process.StandardInput.Close();
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            // Never disrupt the CLI command's exit code or output.
        }
    }

    private static FileStream? TryAcquireFlushLock()
    {
        try
        {
            Directory.CreateDirectory(LocalInsights.Root);
            return new FileStream(FlushLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return null;
        }
        catch { return null; }
    }

    private static void WakeWorker(bool allowEarlyRetryProbe = false)
    {
        if (allowEarlyRetryProbe)
        {
            long lastFail = Volatile.Read(ref _lastFailureUtcTicks);
            if (DateTimeOffset.UtcNow.UtcTicks - lastFail >= TimeSpan.FromSeconds(15).Ticks)
            {
                Volatile.Write(ref _nextAllowedSendTicks, DateTimeOffset.MinValue.UtcTicks);
            }
        }
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private static async Task RunWorkerAsync()
    {
        while (Volatile.Read(ref _closingFlag) == 0 && Volatile.Read(ref _authFailed) == 0)
        {
            try
            {
                long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
                long nextTicks = Math.Max(Volatile.Read(ref _nextAllowedSendTicks), Volatile.Read(ref _serverRetryTicks));
                if (nextTicks > nowTicks)
                {
                    var wait = TimeSpan.FromTicks(nextTicks - nowTicks);
                    await _wake.WaitAsync(wait.TotalMilliseconds > int.MaxValue ? TimeSpan.FromMilliseconds(int.MaxValue) : wait, _closing.Token).ConfigureAwait(false);
                }
                else
                {
                    await _wake.WaitAsync(_closing.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { break; }

            if (Volatile.Read(ref _closingFlag) != 0) break;
            if (!HasQueuedEvents()) continue;

            // Short 2s debounce to coalesce rapid consecutive events into one HTTP batch
            try { await Task.Delay(TimeSpan.FromSeconds(2), _closing.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            while (Volatile.Read(ref _closingFlag) == 0 && Volatile.Read(ref _authFailed) == 0 && HasQueuedEvents())
            {
                if (DateTimeOffset.UtcNow.UtcTicks < Volatile.Read(ref _nextAllowedSendTicks)) break;
                var outcome = await SendBatchAsync(TimeSpan.FromSeconds(8), _closing.Token).ConfigureAwait(false);
                if (outcome == SendOutcome.Succeeded)
                {
                    _consecutiveFailures = 0;
                    Volatile.Write(ref _nextAllowedSendTicks, DateTimeOffset.MinValue.UtcTicks);
                    if (HasQueuedEvents())
                    {
                        try { await Task.Delay(TimeSpan.FromMilliseconds(200), _closing.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                    }
                }
                else if (outcome == SendOutcome.AuthError)
                {
                    Interlocked.Exchange(ref _authFailed, 1);
                    break;
                }
                else if (outcome == SendOutcome.TransientError)
                {
                    var now = DateTimeOffset.UtcNow;
                    Volatile.Write(ref _lastFailureUtcTicks, now.UtcTicks);
                    int idx = Math.Min(BackoffSteps.Length - 1, _consecutiveFailures++);
                    double jitter = 0.8 + Random.Shared.NextDouble() * 0.4; // ±20%
                    Volatile.Write(ref _nextAllowedSendTicks, (now + TimeSpan.FromMilliseconds(BackoffSteps[idx].TotalMilliseconds * jitter)).UtcTicks);
                    break;
                }
                else
                {
                    break;
                }
            }
        }
    }

    private static async Task<bool> DrainWithRetryAsync(int maxAttemptsPerBatch, TimeSpan perAttemptTimeout, CancellationToken token)
    {
        while (!token.IsCancellationRequested && HasQueuedEvents())
        {
            bool batchDone = false;
            for (int attempt = 0; attempt < maxAttemptsPerBatch && !token.IsCancellationRequested; attempt++)
            {
                var outcome = await SendBatchAsync(perAttemptTimeout, token).ConfigureAwait(false);
                if (outcome == SendOutcome.Succeeded)
                {
                    batchDone = true;
                    break;
                }
                if (outcome is SendOutcome.AuthError or SendOutcome.PermanentError or SendOutcome.RateLimited)
                {
                    return false;
                }
                // TransientError -> retry once if allowed
            }
            if (!batchDone) return false;
        }
        return true;
    }

    private static Task<SendOutcome> SendOnceAsync(CancellationToken token) =>
        SendBatchAsync(TimeSpan.FromMilliseconds(800), token, prioritizeCrashes: true);

    private enum SendOutcome { NothingToSend, Succeeded, TransientError, PermanentError, AuthError, RateLimited }

    private sealed record QueuedLine(Guid EventId, string Type, DateTimeOffset OccurredAt, string RawJson);

    private static async Task<SendOutcome> SendBatchAsync(TimeSpan timeout, CancellationToken token, bool prioritizeCrashes = false, int maxEvents = MaxBatchEvents)
    {
        if (!CanUpload) return SendOutcome.NothingToSend;
        if (DateTimeOffset.UtcNow.UtcTicks < Volatile.Read(ref _serverRetryTicks)) return SendOutcome.RateLimited;

        int eventLimit = Math.Clamp(maxEvents, 1, MaxBatchEvents);
        Preferences prefs = new();
        CancellationToken detailAbortToken = CancellationToken.None;
        List<QueuedLine> batch = [];
        LocalInsights.WithStore(() =>
        {
            prefs = ReadPreferences();
            if (prefs.LegacyOptOut || !IsValidHex(prefs.Installation, 32) || !IsValidHex(prefs.Token, 64)) return;
            lock (PrefLock) detailAbortToken = _detailAbort.Token;

            var all = ReadQueueLocked();
            bool changed = false;
            if (!prefs.DetailedEnabled)
            {
                int before = all.Count;
                all = all.Where(l => l.Type == "heartbeat").ToList();
                if (all.Count != before) changed = true;
            }
            int beforeSize = all.Count;
            all = all.Where(l => Utf8NoBom.GetByteCount(l.RawJson) <= MaxBatchBytes).ToList();
            if (all.Count != beforeSize) changed = true;
            if (changed) RewriteQueueLocked(all);

            var ordered = prioritizeCrashes
                ? all.OrderByDescending(l => l.Type == "crash_reported").ThenBy(l => l.OccurredAt).ToList()
                : all;

            long bytes = 0;
            foreach (var line in ordered)
            {
                if (batch.Count >= eventLimit) break;
                int lineBytes = Utf8NoBom.GetByteCount(line.RawJson);
                if (bytes + lineBytes > MaxBatchBytes && batch.Count > 0) break;
                batch.Add(line);
                bytes += lineBytes;
            }
        });

        if (batch.Count == 0 || !IsValidHex(prefs.Installation, 32) || !IsValidHex(prefs.Token, 64))
            return SendOutcome.NothingToSend;

        bool hasDetailed = batch.Any(b => b.Type != "heartbeat");
        if (hasDetailed && (!ReadPreferences().DetailedEnabled || detailAbortToken.IsCancellationRequested))
            return SendOutcome.NothingToSend;

        var sb = new StringBuilder(batch.Sum(b => b.RawJson.Length) + 128);
        sb.Append("{\"installation\":\"").Append(prefs.Installation).Append("\",\"events\":[");
        for (int i = 0; i < batch.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(batch[i].RawJson);
        }
        sb.Append("]}");

        Uri? testEndpoint = _testEndpoint;
        using var request = new HttpRequestMessage(HttpMethod.Post, testEndpoint ?? ProductionEndpoint)
        {
            Content = new StringContent(sb.ToString(), Utf8NoBom, "application/json")
        };
        request.Headers.Authorization = new("Bearer", prefs.Token);

        try
        {
            using var linked = hasDetailed
                ? CancellationTokenSource.CreateLinkedTokenSource(token, detailAbortToken)
                : CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(timeout);

            var transport = testEndpoint == null ? Http : LoopbackHttp.Value;
            using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            int code = (int)response.StatusCode;

            if (code == 429)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is { } at ? at - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(30));
                if (retryAfter < TimeSpan.FromSeconds(5)) retryAfter = TimeSpan.FromSeconds(5);
                Volatile.Write(ref _serverRetryTicks, (DateTimeOffset.UtcNow + retryAfter).UtcTicks);
                return SendOutcome.RateLimited;
            }
            if (code is 401 or 403)
            {
                LogService.Warn($"Insights upload rejected with HTTP {code}; pausing uploads for this session.");
                return SendOutcome.AuthError;
            }
            if (code == 413)
            {
                if (batch.Count > 1 && !token.IsCancellationRequested)
                {
                    int shrunk = Math.Max(1, batch.Count / 2);
                    LogService.Warn($"Insights batch HTTP 413 for {batch.Count} events; retrying with batch size {shrunk}.");
                    return await SendBatchAsync(timeout, token, prioritizeCrashes, shrunk).ConfigureAwait(false);
                }
                var dropIds = batch.Select(b => b.EventId).ToHashSet();
                LocalInsights.WithStore(() => RemoveIdsLocked(dropIds));
                LogService.Warn("Oversized single insights event discarded due to HTTP 413.");
                return SendOutcome.Succeeded;
            }
            if (code == 400)
            {
                var dropIds = batch.Select(b => b.EventId).ToHashSet();
                LocalInsights.WithStore(() => RemoveIdsLocked(dropIds));
                LogService.Warn($"Insights batch discarded due to HTTP {code}.");
                return SendOutcome.Succeeded;
            }
            if (code >= 500)
            {
                return SendOutcome.TransientError;
            }

            response.EnsureSuccessStatusCode();
            var receipt = await response.Content.ReadFromJsonAsync<V2Receipt>(Json, linked.Token).ConfigureAwait(false);
            if (receipt == null) return SendOutcome.TransientError;

            var doneIds = new HashSet<Guid>();
            if (receipt.Accepted != null) foreach (var id in receipt.Accepted) doneIds.Add(id);
            if (receipt.Rejected != null) foreach (var id in receipt.Rejected) doneIds.Add(id);
            if (doneIds.Count > 0)
            {
                LocalInsights.WithStore(() => RemoveIdsLocked(doneIds));
            }
            return SendOutcome.Succeeded;
        }
        catch (ObjectDisposedException) when (hasDetailed)
        {
            return SendOutcome.NothingToSend;
        }
        catch (OperationCanceledException) when (hasDetailed && detailAbortToken.IsCancellationRequested)
        {
            return SendOutcome.NothingToSend;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return SendOutcome.TransientError;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or JsonException)
        {
            return SendOutcome.TransientError;
        }
    }

    private static void AppendEventLocked<T>(T ev)
    {
        if (!CanUpload) return;
        Directory.CreateDirectory(LocalInsights.Root);
        string line = JsonSerializer.Serialize(ev, Json);
        File.AppendAllText(QueuePath, line + "\n", Utf8NoBom);

        try
        {
            var info = new FileInfo(QueuePath);
            if (info.Length > MaxQueueBytes)
            {
                var lines = ReadQueueLocked();
                PruneAndRewriteLocked(lines);
            }
        }
        catch { /* best effort */ }
    }

    private static List<QueuedLine> ReadQueueLocked()
    {
        var result = new List<QueuedLine>();
        if (!File.Exists(QueuePath)) return result;
        var cutoff = DateTimeOffset.UtcNow.AddDays(-RetentionDays);
        bool dirty = false;

        foreach (string rawLine in File.ReadLines(QueuePath, Utf8NoBom))
        {
            string raw = rawLine.TrimStart('\uFEFF').Trim();
            if (string.IsNullOrWhiteSpace(raw)) { dirty = true; continue; }
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (!root.TryGetProperty("eventId", out var idEl) || !Guid.TryParse(idEl.GetString(), out var id))
                {
                    dirty = true;
                    continue;
                }
                string type = root.TryGetProperty("type", out var typeEl) ? typeEl.GetString() ?? "" : "";
                DateTimeOffset occurred = root.TryGetProperty("occurredAt", out var occEl) && occEl.TryGetDateTimeOffset(out var dt)
                    ? dt : DateTimeOffset.UtcNow;
                if (occurred < cutoff)
                {
                    dirty = true;
                    continue;
                }
                result.Add(new QueuedLine(id, type, occurred, raw));
            }
            catch (JsonException)
            {
                dirty = true;
            }
        }

        if (dirty) RewriteQueueLocked(result);
        return result;
    }

    private static void RemoveIdsLocked(HashSet<Guid> doneIds)
    {
        var remaining = ReadQueueLocked().Where(l => !doneIds.Contains(l.EventId)).ToList();
        RewriteQueueLocked(remaining);
    }

    private static void FilterQueueLocked(Func<string, bool> keepType)
    {
        var remaining = ReadQueueLocked().Where(l => keepType(l.Type)).ToList();
        RewriteQueueLocked(remaining);
    }

    private static void PruneAndRewriteLocked(List<QueuedLine> lines)
    {
        // Prefer keeping errors/crashes/heartbeats when trimming excess bytes
        long total = lines.Sum(l => (long)Encoding.UTF8.GetByteCount(l.RawJson) + 1);
        var ordered = lines.OrderBy(l => l.Type is "error_occurred" or "crash_reported" or "heartbeat" ? 1 : 0)
            .ThenBy(l => l.OccurredAt)
            .ToList();
        var drop = new HashSet<Guid>();
        foreach (var l in ordered)
        {
            if (total <= MaxQueueBytes) break;
            total -= Encoding.UTF8.GetByteCount(l.RawJson) + 1;
            drop.Add(l.EventId);
        }
        RewriteQueueLocked(lines.Where(l => !drop.Contains(l.EventId)).ToList());
    }

    private static void RewriteQueueLocked(List<QueuedLine> lines)
    {
        if (lines.Count == 0)
        {
            try { if (File.Exists(QueuePath)) File.Delete(QueuePath); } catch { }
            return;
        }
        Directory.CreateDirectory(LocalInsights.Root);
        string tmp = QueuePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllLines(tmp, lines.Select(l => l.RawJson), Utf8NoBom);
            File.Move(tmp, QueuePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    internal static string ResolveSettingsTheme(Func<string, int, int> readIntSetting)
    {
        int themeIdx = readIntSetting("ElementTheme", 0);
        return themeIdx switch { 1 => "Light", 2 => "Dark", _ => "System" };
    }

    internal static string ResolveAppLanguage(Func<string, int, int> readOptionIndex)
    {
        int langIdx = readOptionIndex("LanguageIndex", 2);
        return langIdx switch { 1 => "en-US", 2 => "zh-Hans", _ => "Auto" };
    }

    internal static EnvironmentSnapshot CollectDefaultEnvironment()
    {
        var osVer = Environment.OSVersion.Version;
        string osName = OperatingSystem.IsWindows()
            ? (osVer.Build >= 22000 ? $"Windows 11 ({osVer.Build})" : $"Windows 10 ({osVer.Build})")
            : RuntimeInformation.OSDescription;

        string? gpuVendor = null;
        string? gpuModel = null;
        string? gpuDriver = null;
        uint? hwMask = null;
        try
        {
            var gpus = HardwareService.GetDetectedGpus();
            var primary = gpus.FirstOrDefault();
            if (primary != null)
            {
                gpuVendor = primary.VendorId switch
                {
                    0x10DE => "NVIDIA",
                    0x1002 => "AMD",
                    0x8086 => "Intel",
                    0x5143 or 0x4D4F => "Qualcomm",
                    _ => InferGpuVendorFromName(primary.Name)
                };
                string cleanName = System.Text.RegularExpressions.Regex.Replace(primary.Name, @"[^A-Za-z0-9 ._+\-/:()]", " ").Trim();
                cleanName = System.Text.RegularExpressions.Regex.Replace(cleanName, @"\s+", " ");
                gpuModel = cleanName.Length == 0 ? null : cleanName.Length <= 96 ? cleanName : cleanName[..96];
                if (!string.IsNullOrWhiteSpace(primary.DriverVersion))
                {
                    string cleanDriver = System.Text.RegularExpressions.Regex.Replace(primary.DriverVersion, @"[^0-9A-Za-z._\-]", string.Empty);
                    gpuDriver = cleanDriver.Length == 0 ? null : cleanDriver.Length <= 32 ? cleanDriver : cleanDriver[..32];
                }
            }
            else
            {
                gpuVendor = "Software";
            }
        }
        catch { /* ignore hardware probe error */ }

        try
        {
            hwMask = NativeRuntime.ProbeVideoHardwareEncoders().AvailableFlags;
        }
        catch { /* ignore native probe error */ }

        string? ramBucket = null;
        try
        {
            long totalBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            double gb = totalBytes / (1024.0 * 1024.0 * 1024.0);
            if (gb > 0)
            {
                ramBucket = gb <= 9 ? "<=8GB" : gb <= 18 ? "16GB" : gb <= 36 ? "32GB" : "64GB+";
            }
        }
        catch { /* ignore */ }

        int cores = Environment.ProcessorCount;
        string cpuBucket = cores <= 4 ? "<=4c" : cores <= 8 ? "6-8c" : cores <= 16 ? "10-16c" : ">16c";

        bool isCli = IsCliSurface;
        string? appLanguage = isCli ? "en-US" : null;
        Dictionary<string, object>? settings = null;
        if (!isCli)
        {
            try
            {
                appLanguage = ResolveAppLanguage(AppSettingsService.GetOptionIndex);
                string? hwPref = HardwareService.GetVideoHardwarePreference();
                string hwMode = hwPref == null ? "Auto"
                    : hwPref == HardwareService.CpuVideoHardware ? "Cpu" : "Gpu";
                string theme = ResolveSettingsTheme(AppSettingsService.GetValue);
                int batchTier = AppSettingsService.GetValue(BatchConcurrencyPolicy.SettingsKey, 0);
                settings = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["hwMode"] = hwMode,
                    ["theme"] = theme,
                    ["batchTier"] = batchTier switch { 1 => "Low", 2 => "High", _ => "Auto" },
                    ["recursiveScan"] = AppSettingsService.GetValue("IsRecursiveScanEnabled", false),
                    ["preserveSubfolders"] = AppSettingsService.GetValue("IsOutputPreserveSubfolderStructure", true),
                    ["keepStabEdges"] = AppSettingsService.GetValue("KeepVideoStabilizationEdges", false)
                };
            }
            catch { /* ignore */ }
        }

        return new EnvironmentSnapshot(
            Os: osName,
            OsBuild: osVer.Build.ToString(CultureInfo.InvariantCulture),
            Arch: RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            Distribution: _distribution,
            GpuVendor: gpuVendor,
            GpuModel: gpuModel,
            HwEncodersMask: hwMask,
            Locale: CultureInfo.CurrentUICulture.Name,
            RamBucket: ramBucket,
            CpuBucket: cpuBucket,
            SettingsSnapshot: settings,
            GpuDriver: gpuDriver,
            AppLanguage: appLanguage);
    }

    private static string InferGpuVendorFromName(string name)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("RTX", StringComparison.OrdinalIgnoreCase) || name.Contains("GTX", StringComparison.OrdinalIgnoreCase))
            return "NVIDIA";
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            return "AMD";
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            return "Intel";
        if (name.Contains("Qualcomm", StringComparison.OrdinalIgnoreCase) || name.Contains("Adreno", StringComparison.OrdinalIgnoreCase))
            return "Qualcomm";
        return "Other";
    }

    private sealed record V2Receipt(Guid[]? Accepted, Guid[]? Rejected);
}
