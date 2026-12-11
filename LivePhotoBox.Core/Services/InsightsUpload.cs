using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services;

internal static class InsightsUpload
{
    internal sealed record Preferences(bool Usage = false, bool Diagnostics = false,
        bool Region = false, bool Camera = false, string? Installation = null, string? Token = null);
    internal sealed record ErrorCount(LocalInsights.Fault Error, int Count, string? Source = null,
        string? Target = null, bool? ExportCompleted = null);
    private sealed record Record(Guid Id, DateTimeOffset Created, DateTimeOffset Ready, string Kind,
        string Version, string Operation, LocalInsights.Route[]? Routes, ErrorCount[]? Errors,
        int? Owner = null, long? OwnerStarted = null, string? TaskStatus = null);
    private sealed record Pending(string Path, Record Record);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly string SendLockPath = Path.Combine(LocalInsights.Root, "send.lock");
    private static readonly string QueuePath = Path.Combine(LocalInsights.Root, "outbox");
    private static readonly string PreferencesPath = Path.Combine(LocalInsights.Root, "preferences.json");
    private static readonly string ActivityPath = Path.Combine(LocalInsights.Root, "activity.json");
    private static readonly string SendStatePath = Path.Combine(LocalInsights.Root, "send-state.json");
    private static readonly Uri Endpoint = int.TryParse(Environment.GetEnvironmentVariable("LPB_INSIGHTS_LOOPBACK_PORT"),
        out int testPort) && testPort is > 0 and <= 65535
        ? new Uri($"http://127.0.0.1:{testPort}/v1/batches")
        : new Uri("https://lpb-insights.lengxiqwq.com/v1/batches");
    private static readonly CancellationTokenSource Reopened = new();
    private static readonly CancellationTokenSource Closing = new();
    private static readonly long ProcessStarted = GetProcessStart();
    private static int _started;
    private static int _closing;
    private static int _failures;
    private static string Version => ReleaseChannel.BetaTag?[1..] ??
        typeof(InsightsUpload).Assembly.GetName().Version?.ToString() ?? "unknown";
    private static DateTimeOffset _next;
    private const int MaxQueueBytes = 1024 * 1024;

    internal static void QueueException(string operation, string stage, Exception error, bool immediate = false)
    {
        if (error is not OperationCanceledException)
            QueueDiagnostic(operation, LocalInsights.Describe(error, stage), crash: immediate);
    }

    internal static void QueueDiagnostic(string operation, LocalInsights.Fault fault, bool crash = false)
    {
        if (!ReadPreferences().Diagnostics) return;
        LocalInsights.WithStore(() =>
        {
            if (!ReadPreferences().Diagnostics) return;
            var now = DateTimeOffset.UtcNow;
            var pending = crash ? null : ReadQueue().FirstOrDefault(item => item.Record.Kind == "error" &&
                item.Record.Operation == operation && item.Record.Ready > now &&
                item.Record.Ready - item.Record.Created == TimeSpan.FromSeconds(30));
            if (pending != null)
            {
                var errors = pending.Record.Errors ?? [];
                var combined = errors.Append(new(fault, 1)).GroupBy(item => item.Error)
                    .Select(group => new ErrorCount(group.Key, group.Sum(item => item.Count))).ToArray();
                Store(pending.Record with { Errors = combined });
            }
            else
            {
                Store(new(Guid.NewGuid(), now, crash ? now : now.AddSeconds(30), "error",
                    Version, operation, null, [new(fault, 1)]));
            }
            Prune(now);
        });
    }

    internal static Preferences ReadPreferences()
    {
        try
        {
            using var file = new FileStream(PreferencesPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<Preferences>(file, Json) ?? new();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(Usage: true);
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    internal static void ChangePreferences(Func<Preferences, Preferences> change)
    {
        LocalInsights.WithStore(() =>
        {
            var previous = ReadPreferences();
            var options = change(previous);
            SavePreferences(options);
        });
    }

    private static void SavePreferences(Preferences options)
    {
        if ((options.Usage || options.Diagnostics) && options.Installation is null)
            options = options with { Installation = Guid.NewGuid().ToString("N"),
                Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) };
        Directory.CreateDirectory(LocalInsights.Root);
        LocalInsights.WriteAtomic(PreferencesPath, options);
        foreach (var pending in ReadQueue())
        {
            if (!Allowed(options, pending.Record)) File.Delete(pending.Path);
            else if (!options.Camera && pending.Record.Routes?.Any(route => route.Camera != null) == true)
                Store(pending.Record with { Routes = pending.Record.Routes.Select(WithoutCamera).ToArray() });
        }
    }

    internal static void Queue(LocalInsights.TaskResult task, ErrorCount[] errors,
        TimeSpan? delay = null)
    {
        QueueActivity();
        var current = ReadPreferences();
        if (!current.Usage && !current.Diagnostics) return;
        LocalInsights.WithStore(() =>
        {
            var options = ReadPreferences();
            var now = DateTimeOffset.UtcNow;
            var ready = now + (delay ?? TimeSpan.FromSeconds(2));
            if (options.Usage && options.Installation != null && (task.Routes.Length != 0 || task.Status != null))
                Store(new(UsageId(task.Id), now, ready, "task", Version, task.Operation,
                    options.Camera ? task.Routes : task.Routes.Select(WithoutCamera).ToArray(), null,
                    TaskStatus: task.Status));
            if (options.Diagnostics && errors.Length != 0)
                Store(new(task.Id, now, ready, "error", Version, task.Operation, null, errors));
            else if (Directory.Exists(QueuePath))
                File.Delete(Path.Combine(QueuePath, task.Id.ToString("N") + ".json"));
            Prune(now);
        });
    }

    internal static void QueueActivity()
    {
        if (!ReadPreferences().Usage) return;
        LocalInsights.WithStore(() =>
        {
            var options = ReadPreferences();
            if (!options.Usage || options.Installation == null) return;
            var now = DateTimeOffset.UtcNow;
            string key = $"{options.Installation}/{now:yyyy-MM-dd}";
            if (File.Exists(ActivityPath) && JsonSerializer.Deserialize<string>(File.ReadAllBytes(ActivityPath)) == key)
                return;
            Store(new(Guid.NewGuid(), now, now.AddSeconds(60), "active", Version, "Active", null, null));
            LocalInsights.WriteAtomic(ActivityPath, key);
            Prune(now);
        });
    }

    internal static void StageDiagnostics(Guid task, string operation, Func<ErrorCount[]> getErrors)
    {
        if (!ReadPreferences().Diagnostics) return;
        LocalInsights.WithStore(() =>
        {
            if (!ReadPreferences().Diagnostics) return;
            var now = DateTimeOffset.UtcNow;
            Store(new(task, now, DateTimeOffset.MaxValue, "error", Version,
                operation, null, getErrors(), Environment.ProcessId, ProcessStarted));
            Prune(now);
        });
    }

    private static Guid UsageId(Guid task) =>
        new(SHA256.HashData(task.ToByteArray()).AsSpan(0, 16));

    private static long GetProcessStart()
    {
        using var process = Process.GetCurrentProcess();
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private static bool ProcessEnded(int processId, long? started)
    {
        if (processId == Environment.ProcessId) return started != ProcessStarted;
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.HasExited || started.HasValue && process.StartTime.ToUniversalTime().Ticks != started;
        }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private static void Store(Record record)
    {
        Directory.CreateDirectory(QueuePath);
        LocalInsights.WriteAtomic(Path.Combine(QueuePath, record.Id.ToString("N") + ".json"), record);
    }

    private static List<Pending> ReadQueue()
    {
        var result = new List<Pending>();
        if (!Directory.Exists(QueuePath)) return result;
        foreach (string path in Directory.EnumerateFiles(QueuePath, "*.json"))
        {
            try
            {
                var record = JsonSerializer.Deserialize<Record>(File.ReadAllBytes(path), Json);
                if (record != null) result.Add(new(path, record));
            }
            catch (FileNotFoundException) { }
            catch (JsonException)
            {
                File.Delete(path);
                LogService.Warn("An invalid insights queue record was discarded.");
            }
        }
        return result;
    }

    private static void Prune(DateTimeOffset now)
    {
        var entries = ReadQueue().OrderBy(entry => entry.Record.Kind == "error")
            .ThenBy(entry => entry.Record.Created).ToArray();
        long size = entries.Sum(entry => new FileInfo(entry.Path).Length);
        int removed = 0;
        foreach (var entry in entries)
        {
            if (entry.Record.Created >= now.AddDays(-7) && size <= MaxQueueBytes) continue;
            size -= new FileInfo(entry.Path).Length;
            File.Delete(entry.Path);
            removed++;
        }
        if (removed != 0) LogService.Warn($"Insights queue discarded {removed} expired or excess records.");
    }

    private static bool Allowed(Preferences preferences, Record record) =>
        record.Kind == "error" ? preferences.Diagnostics : preferences.Usage;

    private static LocalInsights.Route WithoutCamera(LocalInsights.Route route) => route with { Camera = null, CameraCount = 0 };

    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        // Only a normal app or export command initializes a fresh installation.
        // Explicit opt-outs have a stored preference.
        LocalInsights.WithStore(() =>
        {
            if (!File.Exists(PreferencesPath) && ReadPreferences().Usage)
                SavePreferences(new(Usage: true));
        });
        _ = Task.Run(RunAsync);
    }

    internal static async Task<bool> SyncAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        await SendAsync(final: false, deadline.Token, explicitRequest: true);
        var options = ReadPreferences();
        bool pending = false;
        LocalInsights.WithStore(() => pending |= ReadQueue().Any(item => Allowed(options, item.Record)));
        return !pending && !deadline.IsCancellationRequested;
    }

    private static async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (Volatile.Read(ref _closing) == 0 && await timer.WaitForNextTickAsync())
        {
            if (Volatile.Read(ref _closing) == 0 && DateTimeOffset.UtcNow >= _next)
                await SendAsync(final: false, Closing.Token);
        }
    }

    internal static void NotifyReopened() => Reopened.Cancel();
    internal static void StopScheduling()
    {
        Interlocked.Exchange(ref _closing, 1);
        Closing.Cancel();
    }

    internal static async Task FinishAsync(TimeSpan budget)
    {
        StopScheduling();
        if (budget <= TimeSpan.Zero) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Reopened.Token);
        timeout.CancelAfter(budget);
        await SendAsync(final: true, timeout.Token);
    }

    internal static async Task FlushCliAsync(TimeSpan budget)
    {
        StopScheduling();
        if (budget <= TimeSpan.Zero) return;
        using var timeout = new CancellationTokenSource(budget);
        await SendAsync(final: true, timeout.Token, waitForLease: false);
    }

    internal static bool HasSendableRecords()
    {
        var options = ReadPreferences();
        if (!options.Usage && !options.Diagnostics ||
            options.Installation == null || options.Token == null) return false;
        if (!HasQueuedRecords(options)) return false;
        try
        {
            using var lease = TryAcquireSendLease();
            return lease != null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool HasQueuedRecords(Preferences options)
    {
        bool found = false;
        try
        {
            LocalInsights.WithStore(() => found = ReadQueue().Any(item => Allowed(options, item.Record) &&
                (item.Record.Owner is not { } owner || ProcessEnded(owner, item.Record.OwnerStarted))));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return found;
    }

    internal static void TryStartCliFlush()
    {
        if (!OperatingSystem.IsWindows() || !HasSendableRecords()) return;
        string? executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(executable) || Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)) return;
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
            var process = Process.Start(start);
            if (process == null) return;
            process.StandardInput.Close();
            process.StandardOutput.Dispose();
            process.StandardError.Dispose();
            process.Dispose();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            // The original CLI command must keep its output and exit code.
        }
    }

    private static async Task SendAsync(bool final, CancellationToken token, bool explicitRequest = false,
        bool waitForLease = true)
    {
        var options = ReadPreferences();
        if (!options.Usage && !options.Diagnostics) return;
        if (!HasQueuedRecords(options)) return;
        try
        {
            using var lease = (final && waitForLease) || explicitRequest
                ? await WaitForSendLeaseAsync(token)
                : TryAcquireSendLease();
            if (lease == null) return;
            if (!final && Volatile.Read(ref _closing) != 0) return;
            options = ReadPreferences();
            if (File.Exists(SendStatePath))
            {
                try
                {
                    if (JsonSerializer.Deserialize<SendState>(File.ReadAllBytes(SendStatePath)) is { } state)
                    {
                        _next = state.Next;
                        _failures = state.Failures;
                    }
                }
                catch (JsonException) { File.Delete(SendStatePath); }
            }
            if (!final && !explicitRequest && DateTimeOffset.UtcNow < _next) return;
            try
            {
                await SendQueuedAsync(final, explicitRequest, token);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException)
            {
                int failures = Math.Min(3, _failures + 1);
                SetSendState(failures, TimeSpan.FromMinutes(failures == 1 ? 1 : failures == 2 ? 5 : 15));
                LogService.Warn($"Insights request deferred ({error.GetType().Name}).");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException)
        {
            LogService.Warn($"Insights queue unavailable ({error.GetType().Name}).");
        }
    }

    private static async Task SendQueuedAsync(bool final, bool explicitRequest, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        var options = ReadPreferences();
        var now = DateTimeOffset.UtcNow;
        Pending[] batch = [];
        LocalInsights.WithStore(() =>
        {
            Prune(now);
            var queued = ReadQueue();
            foreach (var item in queued.Where(item => item.Record.Owner is { } owner && ProcessEnded(owner, item.Record.OwnerStarted)))
                Store(item.Record with { Owner = null, OwnerStarted = null, Ready = now });
            var ready = ReadQueue().Where(item => item.Record.Owner == null && Allowed(options, item.Record) &&
                    (final || explicitRequest || item.Record.Ready <= now))
                .OrderByDescending(item => item.Record.Kind == "error").ThenBy(item => item.Record.Created).Take(16);
            var selected = new List<Pending>();
            long size = 0;
            foreach (var item in ready)
            {
                long bytes = new FileInfo(item.Path).Length;
                if (bytes > 110 * 1024) { File.Delete(item.Path); continue; }
                if (size + bytes > 110 * 1024) break;
                // An explicit sync or shutdown can send a diagnostic before its
                // grouping window ends. Freeze it so a later error gets a new ID.
                var entry = item;
                if (item.Record.Ready > now)
                {
                    entry = item with { Record = item.Record with { Ready = now } };
                    Store(entry.Record);
                }
                selected.Add(entry); size += bytes;
            }
            batch = selected.ToArray();
        });
        if (batch.Length == 0 || options.Installation is null || options.Token is null ||
            token.IsCancellationRequested || ReadPreferences() != options) return;

        var pending = batch.ToList();
        for (int attempt = 0; attempt < 2 && pending.Count != 0 && !token.IsCancellationRequested; attempt++)
        {
            var remaining = TimeSpan.FromSeconds(3) - timer.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            var requestBudget = attempt == 0 ? TimeSpan.FromMilliseconds(1400) : remaining;
            if (requestBudget > remaining) requestBudget = remaining;
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(new { installation = options.Installation,
                    usage = options.Usage, diagnostics = options.Diagnostics, camera = options.Usage && options.Camera,
                    region = options.Usage && options.Region, records = pending.Select(item => new
                    {
                        item.Record.Id, item.Record.Created, item.Record.Kind, item.Record.Version, item.Record.Operation,
                        Routes = options.Camera ? item.Record.Routes :
                            item.Record.Routes?.Select(WithoutCamera).ToArray(),
                        item.Record.Errors, taskStatus = item.Record.TaskStatus
                    }).ToArray() }, options: Json)
            };
            request.Headers.Authorization = new("Bearer", options.Token);
            using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            requestDeadline.CancelAfter(requestBudget);
            var consentWatch = WatchPreferencesAsync(options, requestDeadline);
            try
            {
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestDeadline.Token);
                if ((int)response.StatusCode == 429)
                {
                    var retry = response.Headers.RetryAfter?.Delta ??
                        (response.Headers.RetryAfter?.Date is { } retryAt ? retryAt - DateTimeOffset.UtcNow : TimeSpan.Zero);
                    var left = TimeSpan.FromSeconds(3) - timer.Elapsed;
                    if (attempt != 0 || retry < TimeSpan.Zero || retry >= left) return;
                    await Task.Delay(retry, token);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                var receipt = await response.Content.ReadFromJsonAsync<Receipt>(Json, requestDeadline.Token);
                if (receipt?.Acknowledged == null) continue;
                var acknowledged = pending.Where(item => receipt.Acknowledged.Contains(item.Record.Id)).ToArray();
                if (acknowledged.Length != 0)
                {
                    LocalInsights.WithStore(() => { foreach (var item in acknowledged) File.Delete(item.Path); });
                    var ids = acknowledged.Select(item => item.Record.Id).ToHashSet();
                    pending.RemoveAll(item => ids.Contains(item.Record.Id));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || ReadPreferences() != options) { return; }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or JsonException)
            { /* Retry once within the same three-second budget. */ }
            finally
            {
                requestDeadline.Cancel();
                await consentWatch;
            }
            if (ReadPreferences() != options || timer.Elapsed >= TimeSpan.FromSeconds(3)) return;
        }
        if (pending.Count == 0) SetSendState(0, TimeSpan.FromSeconds(15));
        else if (!token.IsCancellationRequested)
        {
            int failures = Math.Min(3, _failures + 1);
            SetSendState(failures, TimeSpan.FromMinutes(failures == 1 ? 1 : failures == 2 ? 5 : 15));
        }
    }

    private static void SetSendState(int failures, TimeSpan delay)
    {
        _failures = failures;
        _next = DateTimeOffset.UtcNow + delay;
        LocalInsights.WriteAtomic(SendStatePath, new SendState(_next, failures));
    }

    private static async Task<FileStream> WaitForSendLeaseAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (TryAcquireSendLease() is { } lease) return lease;
            await Task.Delay(50, token);
        }
    }

    private static FileStream? TryAcquireSendLease()
    {
        Directory.CreateDirectory(LocalInsights.Root);
        try { return new FileStream(SendLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { return null; }
    }

    private static async Task WatchPreferencesAsync(Preferences options, CancellationTokenSource deadline)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(deadline.Token))
            {
                if (ReadPreferences() == options) continue;
                deadline.Cancel();
                return;
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
    }

    private sealed record Receipt(Guid[] Acknowledged);
    private sealed record SendState(DateTimeOffset Next, int Failures);
}
