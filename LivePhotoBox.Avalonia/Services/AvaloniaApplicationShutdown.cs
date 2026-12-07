using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using LivePhotoBox.Avalonia.ViewModels;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

/// <summary>
/// Unified graceful shutdown & restart coordinator for Avalonia MainWindow.
/// Ensures active batch work drains cleanly, UI/native resources are released, settings flush atomically,
/// and LogService records the CLEAN SHUTDOWN marker under a 10-second hard deadline.
/// </summary>
internal static class AvaloniaApplicationShutdown
{
    private static int _started;
    private static ShutdownDeadline? _deadline;
    private static string _stage = "running";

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
            }
        }

        try
        {
            Trace("hide.begin");
            mainWindow.Hide();
            Trace("hide.end");
        }
        catch (Exception ex)
        {
            LogService.Warn($"Shutdown window hide failed: {ex.Message}", source: LogSource.App);
        }

        _ = DrainAndFinishAsync(mainWindow, restartAfterDrain, cleanupUiResourcesAction);
    }

    private static async Task DrainAndFinishAsync(
        Window mainWindow,
        bool restartAfterDrain,
        Action cleanupUiResourcesAction)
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
                }
                Trace("ui.cleanup.end");
            });

            Trace("settings.flush");
            AppSettingsService.Flush();

            if (restartAfterDrain)
            {
                Trace("restart.launch");
                try
                {
                    string? exe = Environment.ProcessPath;
                    Program.SingleInstance?.Dispose();
                    if (!string.IsNullOrWhiteSpace(exe))
                        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    HadCleanupFailure = true;
                    LogService.Error("Shutdown restart launch failed.", ex, LogSource.App);
                }
            }

            ReadyToClose = true;
            if (!HadCleanupFailure)
            {
                Trace("mark.clean");
                LogService.MarkCleanShutdown();
            }
            else
            {
                LogService.ForceFlush();
            }

            _deadline?.ProcessExiting();

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                mainWindow.Close();
            });
        }
        catch (Exception ex)
        {
            ReadyToClose = false;
            HadCleanupFailure = true;
            LogService.Error($"Avalonia shutdown pipeline failed: {ex}", ex, LogSource.App);
            LogService.ForceFlush();
        }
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
