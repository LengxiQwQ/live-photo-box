using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Avalonia.ViewModels;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Diagnostics;

/// <summary>
/// Headless end-to-end verifier for Phase 3 SplitViewModel against read-only real-device samples.
/// Never writes to designs/各个机型测试/; exports strictly into an isolated temp directory,
/// verifies split image+video outputs and source-file SHA-256 immutability, then cleans up.
/// </summary>
internal static class Phase3SplitVerifier
{
    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());
    }

    private sealed class NoOpDialogService : IDialogService
    {
        public Task ShowInfoAsync(string title, string message, string? closeText = null) => Task.CompletedTask;
        public Task<bool> ShowConfirmAsync(string title, string message, string? primaryText = null, string? closeText = null) => Task.FromResult(false);
        public Task<FluentAvalonia.UI.Controls.FAContentDialogResult> ShowCustomAsync(FluentAvalonia.UI.Controls.FAContentDialog dialog)
            => Task.FromResult(FluentAvalonia.UI.Controls.FAContentDialogResult.None);
    }

    private sealed class NoOpNotificationService : INotificationService
    {
        public event Action<InAppBannerMessage>? InAppBannerRequested { add { } remove { } }
        public event Action<string?>? SystemNotificationActivated { add { } remove { } }
        public void Initialize() { }
        public void SetWindowHandle(nint handle) { }
        public void ShowInAppBanner(string title, string message, InAppBannerSeverity severity = InAppBannerSeverity.Informational, string? actionText = null, Action? actionCallback = null) { }
        public void ShowBatchCompleted(string feature, int succeeded, int failed, double elapsedSeconds, string? outputDir = null) { }
        public bool ShowTestSystemNotification() => true;
        public string? GetSoundEventWavPath(int soundIndex) => null;
        public bool TryPreviewSound(int soundIndex) => false;
    }

    public static async Task<int> RunAsync()
    {
        Program.BuildAvaloniaApp().SetupWithoutStarting();
        SynchronizationContext.SetSynchronizationContext(null);
        await Task.Yield();

        string? repoRoot = PocSampleResolver.FindRepoRoot();
        if (repoRoot == null)
        {
            Console.Error.WriteLine("[Phase3 Verify] FAIL: Could not locate repo root.");
            return 2;
        }

        string corpusDir = Path.Combine(repoRoot, "designs", "各个机型测试");
        if (!Directory.Exists(corpusDir))
        {
            Console.Error.WriteLine($"[Phase3 Verify] FAIL: Corpus dir not found: {corpusDir}");
            return 2;
        }

        // Select diverse real-device single-file Live Photo samples (OPPO/Xiaomi/Vivo/Huawei/Samsung JPEG & HEIC)
        string[] candidates =
        [
            "oppo.jpg",
            "vivo.jpg",
            "三星.heic",
            "华为Mate80.heic",
            "小米.jpg",
            "苹果双文件.HEIC" // Dual-file negative check: should go to diagnostics, not single-file split queue
        ];

        string[] existingSamples = candidates
            .Select(n => Path.Combine(corpusDir, n))
            .Where(File.Exists)
            .ToArray();

        if (existingSamples.Length < 3)
        {
            Console.Error.WriteLine("[Phase3 Verify] FAIL: Not enough real-device samples found.");
            return 2;
        }

        var hashesBefore = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in existingSamples)
            hashesBefore[p] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(p)));

        string tempOut = Path.Combine(Path.GetTempPath(), "lpb-phase3-split-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempOut);

        int origMatch = AppSettingsService.GetValue("SplitMatchProtocolIndex", 0);
        int origProto = AppSettingsService.GetValue("SplitProtocolIndex", 0);
        int origFmt = AppSettingsService.GetValue("SplitOutputFormatIndex", 0);
        int origAfter = AppSettingsService.GetValue("SplitAfterCompletionActionIndex", 0);
        string origPattern = AppSettingsService.GetValue("SplitCustomNamingPattern", "{name}");
        bool origOverwrite = AppSettingsService.GetValue("SplitOverwriteExisting", false);

        try
        {
            var vm = new SplitViewModel(
                new ImmediateDispatcher(),
                new NoOpDialogService(),
                new NoOpNotificationService(),
                AvaloniaFilePickerService.Instance);

            vm.MatchProtocolIndex = 0; // All single-file Live Photos
            vm.ProtocolIndex = 0;      // Independent image + video (default keep)
            vm.OutputFormatIndex = 0;
            vm.AfterCompletionActionIndex = 0; // Never touch source files
            vm.OverwriteExisting = true;
            vm.CustomNamingPattern = "{name}";
            vm.OutputDirectory = tempOut;

            // 1. Scan real-device samples
            await vm.ImportStorageItemsAsync(Array.Empty<string>(), existingSamples, replace: true);

            // Allow DisplayTasks immediate updater to flush
            await Task.Delay(50);

            Console.WriteLine($"[Phase3 Verify] Scanned: Tasks={vm.Tasks.Count}, DisplayTasks={vm.DisplayTasks.Count}, Diagnostics={vm.ScanDiagnostics.Count}");
            foreach (var t in vm.Tasks)
                Console.WriteLine($"  Task #{t.Index}: {t.SourceFileName} ({t.FileSize}, protocol={t.DetectedProtocol})");
            foreach (var d in vm.ScanDiagnostics)
                Console.WriteLine($"  Diagnostic #{d.Index}: {d.DisplayFileName} -> {d.DiagnosticCode} ({d.DisplayStatusText})");

            if (vm.Tasks.Count < 3)
            {
                Console.Error.WriteLine($"[Phase3 Verify] FAIL: Expected >=3 single-file Live Photo tasks, got {vm.Tasks.Count}.");
                return 3;
            }

            // 2. Test search/sort/filter projection
            vm.SortIndex = 1; // Size
            vm.SortDescending = true;
            await Task.Delay(30);
            vm.SearchFilterText = "oppo";
            await Task.Delay(30);
            int filteredCount = vm.DisplayTasks.Count;
            vm.SearchFilterText = string.Empty;
            vm.SortIndex = 0;
            vm.SortDescending = false;
            await Task.Delay(30);
            Console.WriteLine($"[Phase3 Verify] Search('oppo') matched {filteredCount} task(s), restored DisplayTasks={vm.DisplayTasks.Count}");

            // 3. Execute full concurrent split pipeline
            await vm.RunSplitTasksAsync(showCompletionDialog: false);

            int succeeded = vm.Tasks.Count(t => t.Status == ProcessStatus.Success);
            int failed = vm.Tasks.Count(t => t.Status == ProcessStatus.Failed);
            Console.WriteLine($"[Phase3 Verify] Split run finished: Success={succeeded}, Failed={failed}, Status='{vm.FooterStatusText}'");

            foreach (var t in vm.Tasks)
            {
                bool imgOk = !string.IsNullOrWhiteSpace(t.OutputImagePath) && File.Exists(t.OutputImagePath) && new FileInfo(t.OutputImagePath).Length > 0;
                bool vidOk = !string.IsNullOrWhiteSpace(t.OutputVideoPath) && File.Exists(t.OutputVideoPath) && new FileInfo(t.OutputVideoPath).Length > 0;
                Console.WriteLine($"  Result #{t.Index} {t.SourceFileName}: Status={t.Status}, ImgOk={imgOk} ({Path.GetFileName(t.OutputImagePath)}), VidOk={vidOk} ({Path.GetFileName(t.OutputVideoPath)})");
                if (t.Status != ProcessStatus.Success || !imgOk || !vidOk)
                {
                    Console.Error.WriteLine($"[Phase3 Verify] FAIL on {t.SourceFileName}: {t.OutcomeSummary}");
                    return 4;
                }
            }

            // 4. Verify zero modification of read-only source corpus
            foreach (var kv in hashesBefore)
            {
                string after = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(kv.Key)));
                if (!string.Equals(kv.Value, after, StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"[Phase3 Verify] FAIL: Source file hash changed: {kv.Key}");
                    return 5;
                }
            }

            Console.WriteLine($"[Phase3 Verify] PASS: {succeeded}/{vm.Tasks.Count} real-device samples split with verified image+video outputs and untouched source SHA-256.");
            return 0;
        }
        finally
        {
            AppSettingsService.SetValue("SplitMatchProtocolIndex", origMatch);
            AppSettingsService.SetValue("SplitProtocolIndex", origProto);
            AppSettingsService.SetValue("SplitOutputFormatIndex", origFmt);
            AppSettingsService.SetValue("SplitAfterCompletionActionIndex", origAfter);
            AppSettingsService.SetValue("SplitCustomNamingPattern", origPattern);
            AppSettingsService.SetValue("SplitOverwriteExisting", origOverwrite);

            try { if (Directory.Exists(tempOut)) Directory.Delete(tempOut, recursive: true); } catch { }
        }
    }
}
