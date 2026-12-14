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
        string? Token = null);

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
        Dictionary<string, object>? SettingsSnapshot = null);

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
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

    private static readonly DateTimeOffset ProcessStartUtc = DateTimeOffset.UtcNow;
    private static readonly object PrefLock = new();
    private static Preferences? _cachedPrefs;
    private static DateTime _cachedPrefsWriteUtc = DateTime.MinValue;
    private static Uri _endpoint = ResolveDefaultEndpoint();
    private static bool _allowDevUpload = ResolveDefaultAllowDev();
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
    private static long _lastFailureUtcTicks = DateTimeOffset.MinValue.UtcTicks;
    private static Exception? _lastReportedCrash;

    private static string PreferencesPath => Path.Combine(LocalInsights.Root, "preferences.json");
    private static string QueuePath => Path.Combine(LocalInsights.Root, "queue.jsonl");
    private static string HeartbeatPath => Path.Combine(LocalInsights.Root, "heartbeat.txt");
    private static string FlushLockPath => Path.Combine(LocalInsights.Root, "flush.lock");

    internal static string Version
    {
        get
        {
            if (ReleaseChannel.BetaTag is { } beta) return beta[1..];
            var v = typeof(InsightsUpload).Assembly.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "unknown";
        }
    }

    internal static string Channel
    {
        get
        {
#if DEBUG
            return "Dev";
#else
            if (Debugger.IsAttached) return "Dev";
            if (ReleaseChannel.IsBeta) return "Beta";
            return Version is "unknown" or "0.0.0" ? "Dev" : "Stable";
#endif
        }
    }

    internal static bool IsDetailedEnabled => ReadPreferences().DetailedEnabled;

    private static Uri ResolveDefaultEndpoint()
    {
        string? explicitUrl = Environment.GetEnvironmentVariable("LPB_INSIGHTS_ENDPOINT");
        if (!string.IsNullOrWhiteSpace(explicitUrl) && Uri.TryCreate(explicitUrl, UriKind.Absolute, out var custom))
            return custom;
        if (int.TryParse(Environment.GetEnvironmentVariable("LPB_INSIGHTS_LOOPBACK_PORT"), out int port) && port is > 0 and <= 65535)
            return new Uri($"http://127.0.0.1:{port}/v2/events");
        return new Uri("https://livephotobox.lengxiqwq.com/api/insights/v2/events");
    }

    private static bool ResolveDefaultAllowDev() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LPB_INSIGHTS_ENDPOINT")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LPB_INSIGHTS_LOOPBACK_PORT")) ||
        Environment.GetEnvironmentVariable("LPB_INSIGHTS_ALLOW_DEV") == "1";

    private static bool ShouldUpload() => Channel != "Dev" || _allowDevUpload;

    internal static void ResetForTests(string root, Uri endpoint, bool allowDev = true, string surface = "Gui")
    {
        StopScheduling();
        LocalInsights.OverrideRootForTests(root);
        lock (PrefLock)
        {
            _cachedPrefs = null;
            _cachedPrefsWriteUtc = DateTime.MinValue;
            try { _detailAbort.Dispose(); } catch { }
            _detailAbort = new CancellationTokenSource();
        }
        _endpoint = endpoint;
        _allowDevUpload = allowDev;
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
        Volatile.Write(ref _lastFailureUtcTicks, DateTimeOffset.MinValue.UtcTicks);
        _lastReportedCrash = null;
    }

    internal static void ConfigureContext(string surface, string? distribution = null, Func<EnvironmentSnapshot?>? envProvider = null)
    {
        if (!string.IsNullOrWhiteSpace(surface)) _surface = surface;
        if (!string.IsNullOrWhiteSpace(distribution)) _distribution = distribution;
        if (envProvider != null) _envProvider = envProvider;
    }

    internal static Preferences ReadPreferences()
    {
        DateTime diskWrite = DateTime.MinValue;
        try
        {
            if (File.Exists(PreferencesPath)) diskWrite = File.GetLastWriteTimeUtc(PreferencesPath);
        }
        catch { /* ignore stat errors */ }

        lock (PrefLock)
        {
            if (_cachedPrefs != null && diskWrite == _cachedPrefsWriteUtc) return _cachedPrefs;
        }
        Preferences loaded = LoadPreferencesFromDisk();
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
            if (!File.Exists(PreferencesPath)) return new Preferences(DetailedEnabled: true);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(PreferencesPath));
            var root = doc.RootElement;
            string? inst = TryGetString(root, "installation") ?? TryGetString(root, "Installation");
            string? token = TryGetString(root, "token") ?? TryGetString(root, "Token");
            bool detailed = TryGetBool(root, "detailedEnabled") ?? TryGetBool(root, "DetailedEnabled") ?? true;
            return new Preferences(detailed, inst, token);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Preferences(DetailedEnabled: true);
        }
    }

    internal static void SetDetailedEnabled(bool enabled)
    {
        bool needsHeartbeat = false;
        LocalInsights.WithStore(() =>
        {
            var current = EnsureIdentity(ReadPreferences());
            var updated = current with { DetailedEnabled = enabled };
            SavePreferencesLocked(updated);
            if (!enabled)
            {
                CancellationTokenSource oldCts;
                lock (PrefLock)
                {
                    oldCts = _detailAbort;
                    _detailAbort = new CancellationTokenSource();
                }
                try { oldCts.Cancel(); } catch { }

                var all = ReadQueueLocked();
                bool droppedSession = all.Any(l => l.Type == "session_start");
                var kept = all.Where(l => l.Type == "heartbeat").ToList();
                if (kept.Count != all.Count) RewriteQueueLocked(kept);
                if (droppedSession && kept.Count == 0)
                {
                    try { if (File.Exists(HeartbeatPath)) File.Delete(HeartbeatPath); } catch { }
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
        LocalInsights.WithStore(() =>
        {
            var prefs = EnsureIdentity(ReadPreferences());
            if (!File.Exists(PreferencesPath) || !IsValidHex(ReadPreferences().Installation, 32))
                SavePreferencesLocked(prefs);
            CleanupLegacyArtifacts();
        });
    }

    internal static void Start(string? surface = null, string? distribution = null, Func<EnvironmentSnapshot?>? envProvider = null)
    {
        ConfigureContext(surface ?? _surface, distribution, envProvider);
        if (Interlocked.Exchange(ref _started, 1) != 0) return;

        LocalInsights.WithStore(() =>
        {
            var prefs = EnsureIdentity(ReadPreferences());
            if (!File.Exists(PreferencesPath) || ReadPreferences().Installation == null)
                SavePreferencesLocked(prefs);
            CleanupLegacyArtifacts();
        });

        _ = Task.Run(RunWorkerAsync);
    }

    internal static void QueueStartupHeartbeat()
    {
        if (!ShouldUpload()) return;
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

    internal static void QueueHeartbeatIfNeeded()
    {
        if (!ShouldUpload()) return;
        bool queued = false;
        LocalInsights.WithStore(() =>
        {
            var prefs = EnsureIdentity(ReadPreferences());
            if (prefs.Installation == null) return;
            if (!File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);

            var now = DateTimeOffset.UtcNow;
            string dayKey = $"{prefs.Installation}/{now:yyyy-MM-dd}/{_surface}";
            try
            {
                if (File.Exists(HeartbeatPath) && File.ReadAllText(HeartbeatPath).Trim() == dayKey)
                    return;
            }
            catch { /* rewrite below */ }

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
            try { File.WriteAllText(HeartbeatPath, dayKey); } catch { }
            queued = true;
        });
        if (queued) WakeWorker();
    }

    internal static void QueueSessionStart()
    {
        if (!ShouldUpload()) return;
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
            var cur = EnsureIdentity(ReadPreferences());
            if (!cur.DetailedEnabled) return;
            if (!File.Exists(PreferencesPath)) SavePreferencesLocked(cur);
            var now = DateTimeOffset.UtcNow;
            var ev = new
            {
                eventId = Guid.NewGuid(),
                type = "session_start",
                occurredAt = now,
                appVersion = Version,
                channel = Channel,
                surface = _surface,
                os = env.Os,
                osBuild = env.OsBuild,
                arch = env.Arch,
                distribution = env.Distribution ?? _distribution,
                gpuVendor = env.GpuVendor,
                gpuModel = env.GpuModel,
                hwEncodersMask = env.HwEncodersMask,
                locale = env.Locale,
                ramBucket = env.RamBucket,
                cpuBucket = env.CpuBucket,
                settingsSnapshot = env.SettingsSnapshot
            };
            AppendEventLocked(ev);
            string dayKey = $"{cur.Installation}/{now:yyyy-MM-dd}/{_surface}";
            try { File.WriteAllText(HeartbeatPath, dayKey); } catch { }
        });
        WakeWorker();
    }

    internal static void QueueTask(LocalInsights.TaskResult task, ErrorSummary[] errors)
    {
        if (!ShouldUpload()) return;
        QueueHeartbeatIfNeeded();
        if (!ReadPreferences().DetailedEnabled) return;

        LocalInsights.WithStore(() =>
        {
            var prefs = EnsureIdentity(ReadPreferences());
            if (!prefs.DetailedEnabled) return;
            if (!File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);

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
                int total = live + img + vid + fail + cancel + skip + unsup + notNeed;
                string selection = task.Routes.Select(r => r.Selection).FirstOrDefault(s => !string.IsNullOrEmpty(s)) ?? "Unknown";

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
                    totalItems = total,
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
        if (error is OperationCanceledException) return;
        if (immediate)
        {
            QueueCrashAndTryFlush(stage, error);
            return;
        }
        QueueDiagnostic(operation, LocalInsights.Describe(error, stage));
    }

    internal static void QueueDiagnostic(string operation, LocalInsights.Fault fault, bool crash = false)
    {
        if (!ShouldUpload() || !ReadPreferences().DetailedEnabled) return;
        if (crash)
        {
            QueueCrashFaultAndTryFlush(fault.Stage, fault);
            return;
        }

        string normOp = LocalInsights.NormalizeOperation(operation);
        LocalInsights.WithStore(() =>
        {
            var prefs = EnsureIdentity(ReadPreferences());
            if (!prefs.DetailedEnabled) return;
            if (!File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);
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
                nativeCode = fault.NativeCode,
                hresult = fault.HResult,
                fingerprint = fault.Fingerprint,
                stackSummary = fault.StackSummary,
                occurrences = 1
            };
            AppendEventLocked(errEv);
        });
        WakeWorker(allowEarlyRetryProbe: true);
    }

    internal static void QueueCrashAndTryFlush(string crashSource, Exception error)
    {
        if (!ShouldUpload() || !ReadPreferences().DetailedEnabled) return;
        if (ReferenceEquals(Interlocked.Exchange(ref _lastReportedCrash, error), error)) return;
        var fault = LocalInsights.Describe(error, crashSource);
        QueueCrashFaultAndTryFlush(crashSource, fault);
    }

    private static void QueueCrashFaultAndTryFlush(string crashSource, LocalInsights.Fault fault)
    {
        LocalInsights.WithStore(() =>
        {
            var prefs = EnsureIdentity(ReadPreferences());
            if (!prefs.DetailedEnabled) return;
            if (!File.Exists(PreferencesPath)) SavePreferencesLocked(prefs);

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
                uptimeSec = (int)Math.Max(0, (DateTimeOffset.UtcNow - ProcessStartUtc).TotalSeconds)
            };
            AppendEventLocked(crashEv);
        });

        // Best-effort 800ms flush so crashes can still be captured even if user never reopens
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
            SendOnceAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch { /* Already safely persisted in queue.jsonl for next startup */ }
    }

    internal static async Task<bool> SyncAsync(CancellationToken cancellationToken)
    {
        if (!ShouldUpload()) return true;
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
        if (!ShouldUpload() || budget <= TimeSpan.Zero || !HasQueuedEvents()) return;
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
        if (!ShouldUpload() || totalBudget <= TimeSpan.Zero) return;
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
        if (!ShouldUpload()) return false;
        try
        {
            return File.Exists(QueuePath) && new FileInfo(QueuePath).Length > 0;
        }
        catch { return false; }
    }

    internal static bool HasSendableRecords() => HasQueuedEvents();

    internal static void TryStartCliFlush()
    {
        if (!OperatingSystem.IsWindows() || !ShouldUpload() || !HasQueuedEvents()) return;
        // Single-instance guard: if a flush child process is already running, do not fork another one
        using (var probeLock = TryAcquireFlushLock())
        {
            if (probeLock == null) return;
        }

        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(executable) || Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return;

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
                long nextTicks = Volatile.Read(ref _nextAllowedSendTicks);
                if (nextTicks > nowTicks)
                {
                    var wait = TimeSpan.FromTicks(nextTicks - nowTicks);
                    await _wake.WaitAsync(wait, _closing.Token).ConfigureAwait(false);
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
                if (outcome is SendOutcome.AuthError or SendOutcome.PermanentError)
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

    private enum SendOutcome { NothingToSend, Succeeded, TransientError, PermanentError, AuthError }

    private sealed record QueuedLine(Guid EventId, string Type, DateTimeOffset OccurredAt, string RawJson);

    private static async Task<SendOutcome> SendBatchAsync(TimeSpan timeout, CancellationToken token, bool prioritizeCrashes = false)
    {
        Preferences prefs = new();
        CancellationToken detailAbortToken = CancellationToken.None;
        List<QueuedLine> batch = [];
        LocalInsights.WithStore(() =>
        {
            prefs = ReadPreferences();
            if (!IsValidHex(prefs.Installation, 32) || !IsValidHex(prefs.Token, 64)) return;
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
                if (batch.Count >= MaxBatchEvents) break;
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

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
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

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            int code = (int)response.StatusCode;

            if (code == 429)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta
                    ?? (response.Headers.RetryAfter?.Date is { } at ? at - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(30));
                if (retryAfter < TimeSpan.FromSeconds(5)) retryAfter = TimeSpan.FromSeconds(5);
                Volatile.Write(ref _nextAllowedSendTicks, (DateTimeOffset.UtcNow + retryAfter).UtcTicks);
                return SendOutcome.TransientError;
            }
            if (code is 401 or 403)
            {
                LogService.Warn($"Insights upload rejected with HTTP {code}; pausing uploads for this session.");
                return SendOutcome.AuthError;
            }
            if (code is 400 or 413)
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

    private static void CleanupLegacyArtifacts()
    {
        try
        {
            string oldOutbox = Path.Combine(LocalInsights.Root, "outbox");
            if (Directory.Exists(oldOutbox)) Directory.Delete(oldOutbox, recursive: true);
            foreach (string legacy in new[] { "send-state.json", "send.lock", "activity.json" })
            {
                string path = Path.Combine(LocalInsights.Root, legacy);
                if (File.Exists(path)) File.Delete(path);
            }
        }
        catch { /* non-critical cleanup */ }
    }

    internal static EnvironmentSnapshot CollectDefaultEnvironment()
    {
        var osVer = Environment.OSVersion.Version;
        string osName = OperatingSystem.IsWindows()
            ? (osVer.Build >= 22000 ? $"Windows 11 ({osVer.Build})" : $"Windows 10 ({osVer.Build})")
            : RuntimeInformation.OSDescription;

        string? gpuVendor = null;
        string? gpuModel = null;
        uint? hwMask = null;
        try
        {
            var gpus = HardwareService.GetAvailableHardware().Where(h => h.Type == HardwareService.HardwareType.Gpu).ToList();
            var primary = gpus.FirstOrDefault();
            if (primary != null)
            {
                gpuVendor = primary.VendorId switch
                {
                    0x10DE => "NVIDIA",
                    0x1002 => "AMD",
                    0x8086 => "Intel",
                    _ => InferGpuVendorFromName(primary.Name)
                };
                string cleanName = System.Text.RegularExpressions.Regex.Replace(primary.Name, @"[^A-Za-z0-9 ._+\-/:()]", " ").Trim();
                cleanName = System.Text.RegularExpressions.Regex.Replace(cleanName, @"\s+", " ");
                gpuModel = cleanName.Length == 0 ? null : cleanName.Length <= 96 ? cleanName : cleanName[..96];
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

        Dictionary<string, object>? settings = null;
        try
        {
            string? hwPref = HardwareService.GetVideoHardwarePreference();
            string hwMode = hwPref == null ? "Auto"
                : hwPref == HardwareService.CpuVideoHardware ? "Cpu" : "Gpu";
            int themeIdx = AppSettingsService.GetValue("ElementTheme", 0);
            string theme = themeIdx switch { 1 => "Light", 2 => "Dark", _ => "System" };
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
            SettingsSnapshot: settings);
    }

    private static string InferGpuVendorFromName(string name)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("RTX", StringComparison.OrdinalIgnoreCase) || name.Contains("GTX", StringComparison.OrdinalIgnoreCase))
            return "NVIDIA";
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
            return "AMD";
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase))
            return "Intel";
        return "Other";
    }

    private sealed record V2Receipt(Guid[]? Accepted, Guid[]? Rejected);
}
