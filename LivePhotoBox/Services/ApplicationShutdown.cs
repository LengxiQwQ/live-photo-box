using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using LivePhotoBox.ViewModels;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Services;

/// <summary>
/// Unified graceful shutdown & restart coordinator for Avalonia MainWindow.
/// Ensures active batch work drains cleanly, UI/native resources are released, settings flush atomically,
/// and LogService records the CLEAN SHUTDOWN marker under a 10-second hard deadline.
/// </summary>
internal static class ApplicationShutdown
{
    internal const string RestartParentVariable = "LPB_RESTART_PARENT";
    private static int _started;
    private static ShutdownDeadline? _deadline;
    private static string _stage = "running";
    private static string[]? _reopenArgs;
    private static Func<bool, Task>? _pendingExitHook;
    private static string? _pendingExitHookUpdateVersion;
    private static readonly object ActivationGate = new();

    public static bool IsShuttingDown => Volatile.Read(ref _started) != 0;
    public static bool ReadyToClose { get; private set; }
    public static bool HadCleanupFailure { get; private set; }

    public static void BeginShutdown(
        Window mainWindow,
        bool skipLayoutSave,
        bool restartAfterDrain,
        Action saveLayoutAction,
        Action cleanupUiResourcesAction)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            Trace("request.duplicate");
            return;
        }

        Trace($"request(restart={restartAfterDrain},skipLayout={skipLayoutSave})");
        _deadline = new ShutdownDeadline(TimeSpan.FromSeconds(10), WriteTimeoutDiagnostic);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => _deadline?.ProcessExiting();

        // Save layout while window placement is still intact before hiding
        if (!skipLayoutSave)
        {
            try
            {
                saveLayoutAction();
            }
            catch (Exception ex)
            {
                HadCleanupFailure = true;
                LogService.Error("Shutdown layout save failed.", ex, LogSource.App);
                InsightsUpload.QueueDiagnostic("Shutdown", LocalInsights.Describe(ex, "Layout"), crash: false);
            }
        }

        var elapsed = Stopwatch.StartNew();
        InsightsUpload.StopScheduling();
        var desktop = global::Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        ReadyToClose = true;
        if (desktop == null)
            mainWindow.Close();
        else
            foreach (var window in new System.Collections.Generic.List<Window>(desktop.Windows))
                if (System.Linq.Enumerable.Contains(desktop.Windows, window)) window.Close();
        _ = DrainAndFinishAsync(desktop, restartAfterDrain, cleanupUiResourcesAction, elapsed);
    }

    internal static void RegisterPendingExitHook(Func<bool, Task> hook, string? updateVersion = null)
    {
        lock (ActivationGate)
        {
            _pendingExitHook = hook;
            _pendingExitHookUpdateVersion = updateVersion;
        }
    }

    internal static void ClearPendingExitHook()
    {
        lock (ActivationGate)
        {
            _pendingExitHook = null;
            _pendingExitHookUpdateVersion = null;
        }
    }

    internal static bool DeferActivation(string[] args)
    {
        if (!IsShuttingDown) return false;
        lock (ActivationGate) _reopenArgs = args;
        InsightsUpload.NotifyReopened();
        return true;
    }

    private static async Task DrainAndFinishAsync(IClassicDesktopStyleApplicationLifetime? desktop,
        bool restartAfterDrain, Action cleanupUiResourcesAction, Stopwatch elapsed)
    {
        try
        {
            Trace("drain.begin");
            await BatchWorkCoordinator.Instance.StopAndDrainAsync().ConfigureAwait(false);
            Trace("drain.end");

            bool allWindowsClosed = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                Trace("ui.cleanup.begin");
                try
                {
                    cleanupUiResourcesAction();
                }
                catch (Exception ex)
                {
                    HadCleanupFailure = true;
                    LogService.Error("Shutdown UI cleanup failed.", ex, LogSource.App);
                    InsightsUpload.QueueDiagnostic("Shutdown", LocalInsights.Describe(ex, "Cleanup"), crash: false);
                }
                allWindowsClosed = desktop?.Windows.Count == 0;
                Trace("ui.cleanup.end");
            });

            Trace("settings.flush");
            if (!AppSettingsService.TryFlush())
            {
                HadCleanupFailure = true;
                LogService.Warn("Shutdown could not persist settings.", source: LogSource.System);
            }

            bool hasPendingHook;
            lock (ActivationGate)
                hasPendingHook = _pendingExitHook != null;

            if (allWindowsClosed)
            {
                double maxInsightsMs = hasPendingHook ? 1500.0 : 6500.0;
                var remaining = TimeSpan.FromMilliseconds(Math.Max(0, Math.Min(maxInsightsMs, 9500 - elapsed.Elapsed.TotalMilliseconds)));
                await InsightsUpload.FinishAsync(remaining).ConfigureAwait(false);
            }

            // Close the single-instance pipe BEFORE taking the final _reopenArgs snapshot so no late
            // activation arriving while exitHook runs can be accepted and then silently lost.
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => Program.SingleInstance?.Dispose());
            }
            catch
            {
                Program.SingleInstance?.Dispose();
            }

            string[]? reopenArgs;
            Func<bool, Task>? exitHook;
            string? pendingUpdateVersion;
            lock (ActivationGate)
            {
                reopenArgs = _reopenArgs;
                exitHook = _pendingExitHook;
                pendingUpdateVersion = _pendingExitHookUpdateVersion;
                _pendingExitHook = null;
                _pendingExitHookUpdateVersion = null;
            }

            bool hadExitHookFailure = false;
            if (exitHook != null && !HadCleanupFailure && reopenArgs == null)
            {
                Trace("exit.hook");
                try
                {
                    await exitHook(restartAfterDrain).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    hadExitHookFailure = true;
                    var fault = LocalInsights.Describe(ex, "Install");
                    InsightsUpload.QueueUpdateEvent("install_failed", targetVersion: pendingUpdateVersion, errorCode: fault.Code, nativeCode: fault.NativeCode);
                    LogService.Error("Pending exit hook failed.", ex, LogSource.App);
                }
            }
            else
            {
                if (exitHook != null)
                    LogService.Warn("Update on close was deferred because shutdown failed or a new open request arrived.",
                        source: LogSource.System);
                if (restartAfterDrain || reopenArgs != null)
                    TryLaunchRestart(reopenArgs);
            }

            // An exit-hook installer launch failure is not an application crash;
            // still mark clean shutdown unless core cleanup/settings persistence failed.
            if (!HadCleanupFailure)
            {
                Trace("mark.clean");
                LogService.MarkCleanShutdown();
                if (Volatile.Read(ref _wroteTimeoutDiagnostic))
                {
                    try
                    {
                        string timeoutFile = Path.Combine(LogService.LogDirectory, "shutdown-timeout.txt");
                        if (File.Exists(timeoutFile)) File.Delete(timeoutFile);
                    }
                    catch { }
                }
            }
            else
            {
                LogService.ForceFlush();
            }

            int exitCode = (HadCleanupFailure || hadExitHookFailure) ? 1 : 0;
            await Dispatcher.UIThread.InvokeAsync(() => desktop?.Shutdown(exitCode));
        }
        catch (Exception ex)
        {
            HadCleanupFailure = true;
            LogService.Error($"shutdown pipeline failed: {ex}", ex, LogSource.App);
            LogService.ForceFlush();
            try
            {
                Dispatcher.UIThread.Post(() => desktop?.Shutdown(1));
            }
            catch
            {
                // ShutdownDeadline remains active as the ultimate backstop.
            }
        }
    }

    private static void TryLaunchRestart(string[]? reopenArgs)
    {
        Trace("restart.launch");
        try
        {
            string? exe = Environment.ProcessPath;
            try
            {
                Dispatcher.UIThread.InvokeAsync(() => Program.SingleInstance?.Dispose()).GetAwaiter().GetResult();
            }
            catch
            {
                Program.SingleInstance?.Dispose();
            }
            if (!string.IsNullOrWhiteSpace(exe))
            {
                using var current = Process.GetCurrentProcess();
                var launch = new ProcessStartInfo(exe) { UseShellExecute = false };
                launch.Environment[RestartParentVariable] =
                    $"{current.Id}:{current.StartTime.ToUniversalTime().Ticks}";
                if (reopenArgs != null)
                    foreach (var argument in reopenArgs) launch.ArgumentList.Add(argument);
                Process.Start(launch);
            }
        }
        catch (Exception ex)
        {
            HadCleanupFailure = true;
            LogService.Error("Shutdown restart launch failed.", ex, LogSource.App);
        }
    }

    internal static void WaitForRestartParent()
    {
        string? value = Environment.GetEnvironmentVariable(RestartParentVariable);
        if (value == null) return;
        Environment.SetEnvironmentVariable(RestartParentVariable, null);
        string[] identity = value.Split(':', 2);
        if (identity.Length != 2 || !int.TryParse(identity[0], out int pid) || pid == Environment.ProcessId ||
            !long.TryParse(identity[1], out long started)) return;
        try
        {
            using var parent = Process.GetProcessById(pid);
            if (parent.StartTime.ToUniversalTime().Ticks == started) parent.WaitForExit(10_000);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static void Trace(string stage)
    {
        Volatile.Write(ref _stage, stage);
        var active = BatchWorkCoordinator.Instance.Work.ActiveOperations;
        LogService.Info(
            $"Shutdown: {stage}; Tick={Stopwatch.GetTimestamp()}; Thread={Environment.CurrentManagedThreadId}; Active=[{string.Join(",", active)}]; Debugger={Debugger.IsAttached}",
            LogSource.App);
    }

    private static bool _wroteTimeoutDiagnostic;

    private static void WriteTimeoutDiagnostic()
    {
        try
        {
            LogService.RecordShutdownTimeout();
            string dir = LogService.LogDirectory;
            Directory.CreateDirectory(dir);
            var active = BatchWorkCoordinator.Instance.Work.ActiveOperations;
            File.WriteAllText(
                Path.Combine(dir, "shutdown-timeout.txt"),
                $"Forced shutdown after 10 seconds. UTC={DateTimeOffset.UtcNow:O}; Version={AppInfo.DisplayVersion}; Tick={Stopwatch.GetTimestamp()}; Stage={Volatile.Read(ref _stage)}; Active=[{string.Join(",", active)}]; Debugger={Debugger.IsAttached}\nExitCode=1460. Recovery records retained.\n");
            Volatile.Write(ref _wroteTimeoutDiagnostic, true);
        }
        catch
        {
            // Termination must not depend on writable diagnostics.
        }
    }
}
