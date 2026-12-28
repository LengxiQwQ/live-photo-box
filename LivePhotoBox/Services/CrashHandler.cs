using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Services;

/// <summary>
/// Global crash handler for Avalonia desktop runtime:
/// captures Dispatcher UI exceptions, AppDomain unhandled exceptions, unobserved Task exceptions,
/// registers Windows Error Reporting (WER) local native dumps, and writes MiniDump + crash logs.
/// </summary>
internal static class CrashHandler
{
    private const int CrashExitCode = unchecked((int)0xE0000001);
    private static readonly object InitLock = new();
    private static bool _initialized;
    private static int _dumpWritten;

    [Flags]
    private enum MiniDumpType : uint
    {
        MiniDumpNormal = 0x00000000,
        MiniDumpWithDataSegs = 0x00000001,
        MiniDumpWithHandleData = 0x00000004,
        MiniDumpWithUnloadedModules = 0x00000020,
        MiniDumpWithIndirectlyReferencedMemory = 0x00000040,
        MiniDumpWithThreadInfo = 0x00001000,
        MiniDumpIgnoreInaccessibleMemory = 0x00020000,
        MiniDumpWithModuleHeaders = 0x00080000,
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MiniDumpExceptionInformation
    {
        public uint ThreadId;
        public nint ExceptionPointers;
        [MarshalAs(UnmanagedType.Bool)]
        public bool ClientPointers;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetCurrentThreadId();

    [DllImport("dbghelp.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(
        nint hProcess,
        uint processId,
        SafeHandle hFile,
        MiniDumpType dumpType,
        nint exceptionParam,
        nint userStreamParam,
        nint callbackParam);

    private delegate int WerRegisterAppLocalDumpDelegate(
        [MarshalAs(UnmanagedType.LPWStr)] string localAppDataRelativePath);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint LoadLibrary(string lpFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetProcAddress(nint hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint hModule);

    public static void Initialize()
    {
        if (_initialized) return;

        lock (InitLock)
        {
            if (_initialized) return;

            Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnTaskSchedulerUnobservedTaskException;

            RegisterWerLocalDump();
            _initialized = true;
        }

        LogService.Info("CrashHandler initialized.", LogSource.System);
    }

    private static void RegisterWerLocalDump()
    {
        if (!OperatingSystem.IsWindows() || AppInfo.IsPackaged)
            return;

        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string dumpDir = Path.Combine(LogService.LogDirectory, "Dumps");
            Directory.CreateDirectory(dumpDir);

            string relPath = dumpDir.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase)
                ? dumpDir.Substring(localAppData.Length).TrimStart(Path.DirectorySeparatorChar)
                : @"LivePhotoBox\Logs\Dumps";

            nint hModule = LoadLibrary("KernelBase.dll");
            if (hModule == nint.Zero)
                return;

            try
            {
                nint proc = GetProcAddress(hModule, "WerRegisterAppLocalDump");
                if (proc == nint.Zero)
                    return;

                var register = Marshal.GetDelegateForFunctionPointer<WerRegisterAppLocalDumpDelegate>(proc);
                _ = register(relPath);
            }
            finally
            {
                FreeLibrary(hModule);
            }
        }
        catch (Exception ex)
        {
            LogService.Debug($"WER local dump registration skipped: {ex.Message}", LogSource.System);
        }
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Exception ex = e.Exception;
        InsightsUpload.QueueCrashAndTryFlush("Dispatcher", ex);
        LogService.Critical($"Unhandled UI Dispatcher Exception: {ex.Message}", ex, LogSource.System);
        LogService.WriteCrashSection("Avalonia.Dispatcher.UnhandledException", ex,
        [
            ("Handled", e.Handled.ToString(CultureInfo.InvariantCulture)),
            ("Build", AppInfo.DisplayVersionWithRevision)
        ]);
        TryWriteCrashDumpOnce("UI-UnhandledException");
        AppSettingsService.Flush();
        LogService.ForceFlush();
        Environment.ExitCode = CrashExitCode;
    }

    private static void OnCurrentDomainUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        if (ex != null) InsightsUpload.QueueCrashAndTryFlush("Runtime", ex);
        LogService.Critical($"AppDomain Unhandled Exception: {ex?.Message ?? e.ExceptionObject?.ToString()}", ex, LogSource.System);
        LogService.WriteCrashSection("AppDomain.CurrentDomain.UnhandledException", ex,
        [
            ("IsTerminating", e.IsTerminating.ToString(CultureInfo.InvariantCulture)),
            ("Build", AppInfo.DisplayVersionWithRevision)
        ]);
        TryWriteCrashDumpOnce("AppDomain-UnhandledException");
        AppSettingsService.Flush();
        LogService.ForceFlush();
        Environment.ExitCode = CrashExitCode;
    }

    private static void OnTaskSchedulerUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Exception ex = e.Exception;
        bool observedBefore = e.Observed;
        // Never block the CLR Finalizer thread with cross-process Mutex or file I/O.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                InsightsUpload.QueueCrashDeferred("UnobservedTask", ex);
                LogService.Error($"Unobserved Task Exception: {ex.Message}", ex, LogSource.System);
                LogService.WriteCrashSection("TaskScheduler.UnobservedTaskException", ex,
                [
                    ("ObservedBefore", observedBefore.ToString(CultureInfo.InvariantCulture)),
                    ("Build", AppInfo.DisplayVersionWithRevision)
                ]);
                LogService.ForceFlush();
            }
            catch
            {
                // Best-effort diagnostics.
            }
        });
    }

    private static void TryWriteCrashDumpOnce(string source)
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (Interlocked.Exchange(ref _dumpWritten, 1) != 0)
            return;

        uint crashingThreadId = GetCurrentThreadId();
        nint exceptionPointers = Marshal.GetExceptionPointers();

        // Execute MiniDumpWriteDump from a helper thread to avoid self-suspension/loader-lock deadlocks.
        var dumpThread = new Thread(() => WriteCrashDumpCore(source, crashingThreadId, exceptionPointers))
        {
            IsBackground = true,
            Name = "LPB MiniDump Writer"
        };
        dumpThread.Start();
        dumpThread.Join(TimeSpan.FromSeconds(5));
    }

    private static void WriteCrashDumpCore(string source, uint crashingThreadId, nint exceptionPointers)
    {
        try
        {
            string dumpDir = Path.Combine(LogService.LogDirectory, "Dumps");
            Directory.CreateDirectory(dumpDir);

            string fileName = $"crash-{source}-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.dmp";
            foreach (char c in Path.GetInvalidFileNameChars())
                fileName = fileName.Replace(c, '-');
            string dumpPath = Path.Combine(dumpDir, fileName);

            using var fs = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            using var process = Process.GetCurrentProcess();

            const MiniDumpType flags =
                MiniDumpType.MiniDumpNormal |
                MiniDumpType.MiniDumpWithDataSegs |
                MiniDumpType.MiniDumpWithHandleData |
                MiniDumpType.MiniDumpWithThreadInfo |
                MiniDumpType.MiniDumpWithModuleHeaders |
                MiniDumpType.MiniDumpWithUnloadedModules |
                MiniDumpType.MiniDumpWithIndirectlyReferencedMemory |
                MiniDumpType.MiniDumpIgnoreInaccessibleMemory;

            nint exParamPtr = nint.Zero;
            if (exceptionPointers != nint.Zero)
            {
                var exInfo = new MiniDumpExceptionInformation
                {
                    ThreadId = crashingThreadId,
                    ExceptionPointers = exceptionPointers,
                    ClientPointers = false
                };
                exParamPtr = Marshal.AllocHGlobal(Marshal.SizeOf<MiniDumpExceptionInformation>());
                Marshal.StructureToPtr(exInfo, exParamPtr, fDeleteOld: false);
            }

            bool ok;
            try
            {
                ok = MiniDumpWriteDump(
                    process.Handle,
                    (uint)process.Id,
                    fs.SafeFileHandle,
                    flags,
                    exParamPtr,
                    nint.Zero,
                    nint.Zero);
            }
            finally
            {
                if (exParamPtr != nint.Zero)
                    Marshal.FreeHGlobal(exParamPtr);
            }

            if (ok)
            {
                long sizeKb = new FileInfo(dumpPath).Length / 1024;
                LogService.Info($"Crash dump written: {fileName} ({sizeKb} KB)", LogSource.System);
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                LogService.Error($"MiniDumpWriteDump failed with Win32 error {err}", null, LogSource.System);
                try { File.Delete(dumpPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            LogService.Error($"TryWriteCrashDumpOnce failed: {ex.Message}", ex, LogSource.System);
        }
    }
}
