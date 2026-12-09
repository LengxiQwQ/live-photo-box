using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Avalonia.ViewModels;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Diagnostics;

/// <summary>
/// Headless end-to-end verifier for Phase 4 MergeViewModel and RepairViewModel against real-device samples.
/// Never writes to designs/各个机型测试/; exports strictly into isolated temp directories,
/// verifies protocol outputs, experimental dual-file toggle sync, and zero-overwrite source safety.
/// </summary>
internal static class Phase4MergeRepairVerifier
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
            Console.Error.WriteLine("[Phase4 Verify] FAIL: Could not locate repo root.");
            return 2;
        }

        string corpusDir = Path.Combine(repoRoot, "designs", "各个机型测试");
        string appleHeic = Path.Combine(corpusDir, "苹果双文件.HEIC");
        string appleMov = Path.Combine(corpusDir, "苹果双文件.MOV");
        string samsungHeic = Path.Combine(corpusDir, "三星.heic");

        if (!File.Exists(appleHeic) || !File.Exists(appleMov))
        {
            Console.Error.WriteLine("[Phase4 Verify] FAIL: Missing Apple dual-file real-device samples.");
            return 2;
        }

        string[] readOnlySamples = new[] { appleHeic, appleMov, samsungHeic }.Where(File.Exists).ToArray();
        var hashesBefore = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in readOnlySamples)
            hashesBefore[p] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(p)));

        string tempRoot = Path.Combine(Path.GetTempPath(), "lpb-phase4-verify-" + Guid.NewGuid().ToString("N"));
        string mergeOut = Path.Combine(tempRoot, "merge-out");
        string repairSrc = Path.Combine(tempRoot, "repair-src");
        string repairOut = Path.Combine(tempRoot, "repair-out");
        Directory.CreateDirectory(mergeOut);
        Directory.CreateDirectory(repairSrc);
        Directory.CreateDirectory(repairOut);

        // Save user settings to restore cleanly in finally
        int origPair = AppSettingsService.GetValue("PairingMethodIndex", 0);
        int origMode = AppSettingsService.GetValue("SelectedModeIndex", 2);
        int origFmt = AppSettingsService.GetValue("OutputFormatIndex", 0);
        int origAfter = AppSettingsService.GetValue("MergeAfterCompletionActionIndex", 0);
        bool origOverwrite = AppSettingsService.GetValue("MergeOverwriteExisting", false);
        bool origExpDual = AppSettingsService.GetValue(AppSettingsService.KeyEnableExperimentalMergeDualFile, false);
        bool origRepairToDir = AppSettingsService.GetValue("IsOutputToDirectory", false);

        try
        {
            var dispatcher = new ImmediateDispatcher();
            var dialogs = new NoOpDialogService();
            var notifs = new NoOpNotificationService();

            // ── Part A: MergePage End-to-End Verification ──
            var mergeVm = new MergeViewModel(dispatcher, dialogs, notifs, AvaloniaFilePickerService.Instance);

            // Verify experimental dual-file toggle live sync
            SettingsViewModel.Instance.IsExperimentalMergeDualFileEnabled = false;
            int countOff = mergeVm.ProtocolOptions.Count;
            SettingsViewModel.Instance.IsExperimentalMergeDualFileEnabled = true;
            int countOn = mergeVm.ProtocolOptions.Count;
            SettingsViewModel.Instance.IsExperimentalMergeDualFileEnabled = false;
            Console.WriteLine($"[Phase4 Verify] Merge experimental dual-file toggle sync: off={countOff}, on={countOn}");
            if (countOn != countOff + 2)
            {
                Console.Error.WriteLine($"[Phase4 Verify] FAIL: Expected +2 dual-file protocols when experimental switch enabled (off={countOff}, on={countOn}).");
                return 3;
            }

            mergeVm.PairingMethodIndex = 0; // Filename pairing
            mergeVm.SelectedModeIndex = 2;  // Google Motion Photo V2
            mergeVm.OutputFormatIndex = 0;  // JPG + MP4
            mergeVm.AfterCompletionActionIndex = 0; // Never touch source files
            mergeVm.OverwriteExisting = true;
            mergeVm.OutputDirectory = mergeOut;

            await mergeVm.ImportStorageItemsAsync(Array.Empty<string>(), [appleHeic, appleMov], replace: true);
            await Task.Delay(50);

            Console.WriteLine($"[Phase4 Verify] Merge scanned: Pairs={mergeVm.Tasks.Count}, DisplayTasks={mergeVm.DisplayTasks.Count}, Diagnostics={mergeVm.ScanDiagnostics.Count}");
            if (mergeVm.Tasks.Count != 1)
            {
                Console.Error.WriteLine($"[Phase4 Verify] FAIL: Expected 1 paired Live Photo task, got {mergeVm.Tasks.Count}.");
                return 4;
            }

            await mergeVm.RunMergeTasksAsync(showCompletionDialog: false);
            var mergedTask = mergeVm.Tasks[0];
            bool mergedOk = mergedTask.Status == ProcessStatus.Success &&
                            !string.IsNullOrWhiteSpace(mergedTask.OutputPath) &&
                            File.Exists(mergedTask.OutputPath) &&
                            new FileInfo(mergedTask.OutputPath).Length > 0;
            Console.WriteLine($"[Phase4 Verify] Merge result: Status={mergedTask.Status}, Output='{Path.GetFileName(mergedTask.OutputPath)}', Ok={mergedOk}");
            if (!mergedOk)
            {
                Console.Error.WriteLine($"[Phase4 Verify] FAIL: Merge failed: {mergedTask.OutcomeSummary}");
                return 5;
            }

            // Confirm output is recognized as a valid Live Photo by Native SourceInspector
            var inspected = await new SourceInspector().InspectAsync(mergedTask.OutputPath, null, CancellationToken.None);
            Console.WriteLine($"[Phase4 Verify] Inspected merged output: Protocol={inspected.Protocol}, MotionVideoLen={inspected.MotionVideo?.ByteLength ?? 0}");
            if (inspected.MotionVideo is not { ByteLength: > 0 })
            {
                Console.Error.WriteLine("[Phase4 Verify] FAIL: Merged output missing MotionVideo.");
                return 6;
            }

            // ── Part B: RepairPage End-to-End Verification ──
            var repairSrcHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string src in readOnlySamples)
            {
                string dst = Path.Combine(repairSrc, Path.GetFileName(src));
                File.Copy(src, dst, overwrite: true);
                repairSrcHashes[dst] = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dst)));
            }

            var repairVm = new RepairViewModel(dispatcher, dialogs, notifs, AvaloniaFilePickerService.Instance)
            {
                IsOutputToDirectory = true,
                OutputDirectory = repairOut
            };
            await repairVm.ScanFolderDirectAsync(repairSrc);
            await Task.Delay(50);

            var promptCounts = repairVm.ComputePromptCounts();
            Console.WriteLine($"[Phase4 Verify] Repair scanned: Rows={repairVm.Tasks.Count}, Pairs={repairVm.TotalPairsCount}, TotalEntries={repairVm.TotalPhotosCount}, Healthy={repairVm.ThumbCorrectCount}, NeedsRepair={repairVm.ThumbErrorCount}, PromptCounts=(JpgRot={promptCounts.JpegRotationCount}, Heic={promptCounts.HeicOrientationCount}, Thumb={promptCounts.ThumbnailCount}, VidRot={promptCounts.VideoRotationCount})");

            if (repairVm.Tasks.Count == 0)
            {
                Console.Error.WriteLine("[Phase4 Verify] FAIL: Repair scan returned 0 tasks.");
                return 7;
            }

            // Test filter projection
            repairVm.FilterMode = 1; // Paired / LivePhoto only
            await Task.Delay(30);
            int pairedFiltered = repairVm.FilteredTasks.Count;
            repairVm.FilterMode = 0;
            await Task.Delay(30);
            Console.WriteLine($"[Phase4 Verify] Repair filter(LivePhoto)={pairedFiltered}, restored={repairVm.FilteredTasks.Count}");

            await repairVm.RunRepairTasksAsync(showCompletionDialog: false);
            int repairFailed = repairVm.Tasks.SelectMany(t => t.Entries).Count(e => e.Status == ProcessStatus.Failed);
            Console.WriteLine($"[Phase4 Verify] Repair run finished: Status='{repairVm.FooterStatusText}', FailedEntries={repairFailed}");
            if (repairFailed > 0)
            {
                Console.Error.WriteLine($"[Phase4 Verify] FAIL: {repairFailed} repair entries failed.");
                return 8;
            }

            // Verify zero-overwrite safety on BOTH copied repair source files AND original corpus files
            foreach (var kv in repairSrcHashes)
            {
                string after = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(kv.Key)));
                if (!string.Equals(kv.Value, after, StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"[Phase4 Verify] FAIL: Repair modified source file: {kv.Key}");
                    return 9;
                }
            }
            foreach (var kv in hashesBefore)
            {
                string after = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(kv.Key)));
                if (!string.Equals(kv.Value, after, StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"[Phase4 Verify] FAIL: Corpus source file modified: {kv.Key}");
                    return 10;
                }
            }

            Console.WriteLine("[Phase4 Verify] PASS: Merge + Repair end-to-end pipelines, dual-file experimental toggle, Native output inspection, and zero-overwrite source safety all verified.");
            return 0;
        }
        finally
        {
            AppSettingsService.SetValue("PairingMethodIndex", origPair);
            AppSettingsService.SetValue("SelectedModeIndex", origMode);
            AppSettingsService.SetValue("OutputFormatIndex", origFmt);
            AppSettingsService.SetValue("MergeAfterCompletionActionIndex", origAfter);
            AppSettingsService.SetValue("MergeOverwriteExisting", origOverwrite);
            SettingsViewModel.Instance.IsExperimentalMergeDualFileEnabled = origExpDual;
            AppSettingsService.SetValue("IsOutputToDirectory", origRepairToDir);

            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
