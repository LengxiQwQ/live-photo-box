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
                InsightsUpload.QueueDiagnostic("Shutdown", LocalInsights.Describe(ex, "Layout"), crash: true);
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

    internal static void RegisterPendingExitHook(Func<bool, Task> hook)
    {
        lock (ActivationGate) _pendingExitHook = hook;
    }

    internal static void ClearPendingExitHook()
    {
        lock (ActivationGate) _pendingExitHook = null;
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
                    InsightsUpload.QueueDiagnostic("Shutdown", LocalInsights.Describe(ex, "Cleanup"), crash: true);
                }
                Trace("ui.cleanup.end");
            });

            Trace("settings.flush");
            if (!AppSettingsService.TryFlush())
            {
                HadCleanupFailure = true;
                LogService.Warn("Shutdown could not persist settings.", source: LogSource.System);
            }

            if (desktop?.Windows.Count == 0)
            {
                var remaining = TimeSpan.FromMilliseconds(Math.Min(6500, 9500 - elapsed.Elapsed.TotalMilliseconds));
                await InsightsUpload.FinishAsync(remaining).ConfigureAwait(false);
            }
            string[]? reopenArgs;
            Func<bool, Task>? exitHook;
            lock (ActivationGate)
            {
                reopenArgs = _reopenArgs;
                exitHook = _pendingExitHook;
                _pendingExitHook = null;
            }

            if (exitHook != null && !HadCleanupFailure && reopenArgs == null)
            {
                Trace("exit.hook");
                try
                {
                    await exitHook(restartAfterDrain).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    HadCleanupFailure = true;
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

            if (!HadCleanupFailure)
            {
                Trace("mark.clean");
                LogService.MarkCleanShutdown();
            }
            else
            {
                LogService.ForceFlush();
            }

            await Dispatcher.UIThread.InvokeAsync(() => desktop?.Shutdown(HadCleanupFailure ? 1 : 0));
        }
        catch (Exception ex)
        {
            ReadyToClose = false;
            HadCleanupFailure = true;
            LogService.Error($"shutdown pipeline failed: {ex}", ex, LogSource.App);
            LogService.ForceFlush();
        }
    }

    private static void TryLaunchRestart(string[]? reopenArgs)
    {
        Trace("restart.launch");
        try
        {
            string? exe = Environment.ProcessPath;
            Program.SingleInstance?.Dispose();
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

    private static void WriteTimeoutDiagnostic()
    {
        try
        {
            LogService.RecordShutdownTimeout();
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LivePhotoBox",
                "Logs");
            Directory.CreateDirectory(dir);
            var active = BatchWorkCoordinator.Instance.Work.ActiveOperations;
            File.WriteAllText(
                Path.Combine(dir, "shutdown-timeout.txt"),
                $"Forced shutdown after 10 seconds. UTC={DateTimeOffset.UtcNow:O}; Tick={Stopwatch.GetTimestamp()}; Stage={Volatile.Read(ref _stage)}; Active=[{string.Join(",", active)}]; Debugger={Debugger.IsAttached}\nExitCode=1460. Recovery records retained.\n");
        }
        catch
        {
            // Termination must not depend on writable diagnostics.
        }
    }
}
