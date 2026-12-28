using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using LivePhotoBox.Controls;
using LivePhotoBox.Services;
using LivePhotoBox.ViewModels;
using LivePhotoBox.Views;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;

namespace LivePhotoBox;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["LpbUiFontFamily"] = LpbTypography.UiFontFamily;
        Resources["LpbMonospaceFontFamily"] = LpbTypography.MonospaceFontFamily;
        Resources["ContentControlThemeFontFamily"] = LpbTypography.UiFontFamily;
        LpbSystemAccent.Attach(this);
        LogService.Initialize();
        CrashHandler.Initialize();
        LogService.Info($"Live Photo Box build: {AppInfo.DisplayVersionWithRevision}", LogSource.System);
        ResourceService.SetProvider(LocalizationService.Instance);

        int langIndex = AppSettingsService.GetOptionIndex("LanguageIndex", 2);
        LocalizationService.Instance.ApplyLanguageIndex(langIndex);

        int themeIndex = AppSettingsService.GetOptionIndex("ElementTheme", 2);
        ApplyThemeIndex(themeIndex);

        _ = Task.Run(() =>
        {
            try
            {
                HardwareService.GetAvailableHardware();
            }
            catch (Exception ex)
            {
                LogService.Debug($"Background hardware warm-up skipped: {ex.Message}", LogSource.System);
            }
        });
        _ = Task.Run(() =>
        {
            PreviewTempFiles.PruneAbandonedSessions();
            AppSettingsService.PruneAbandonedTemporaryWrites();
        });
    }

    public static void ApplyThemeIndex(int elementThemeIndex)
    {
        if (Current == null) return;
        Current.RequestedThemeVariant = elementThemeIndex switch
        {
            1 => ThemeVariant.Light,
            2 => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        LpbSystemAccent.Sync(Current);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow();
            desktop.MainWindow = mainWindow;
            mainWindow.Opened += (_, _) =>
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        foreach (string issue in WindowsSplitOutputPublisher.RecoverPublications())
                            LogService.Warn(issue, source: LogSource.System);
                        foreach (string issue in WindowsSplitOutputPublisher.ReconcileSourceActions())
                            LogService.Warn(issue, source: LogSource.System);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        LogService.Warn($"Startup publication recovery unavailable: {error.Message}", source: LogSource.System);
                    }
                });

                if (LogService.CurrentLogPath == null)
                    NotificationService.Instance.ShowInAppBanner(
                        ResourceService.GetString("SettingsPage_StartupStorageWarning"),
                        ResourceService.GetString("SettingsPage_LogMemoryOnly"), InAppBannerSeverity.Warning);
                if (AppSettingsService.IsJsonStoreReadOnly)
                    NotificationService.Instance.ShowInAppBanner(
                        ResourceService.GetString("SettingsPage_StartupStorageWarning"),
                        ResourceService.GetString("SettingsPage_SettingsReadOnly"), InAppBannerSeverity.Warning);

                if (LogService.LastSessionShutdownTimedOut)
                    NotificationService.Instance.ShowInAppBanner(
                        ResourceService.GetString("SettingsPage_StartupStorageWarning"),
                        ResourceService.GetString("SettingsPage_LastShutdownTimedOut"), InAppBannerSeverity.Warning);

                int startupMs = (int)Math.Clamp(
                    Stopwatch.GetElapsedTime(Program.StartupTimestamp).TotalMilliseconds, 0, int.MaxValue);
                InsightsUpload.QueueStartupHeartbeat(startupMs, LogService.LastSessionCrashed);
                _ = Task.Run(() => InsightsUpload.ReportPendingNativeCrashArtifacts(LogService.LogDirectory, LogService.LastSessionCrashed));
                _ = UpdateDialogService.CheckAtStartupAsync();
            };

            if (Program.SingleInstance != null)
            {
                Program.SingleInstance.AttachActivationHandler(args =>
                {
                    if (!ApplicationShutdown.DeferActivation(args))
                        UiDispatcher.Instance.Post(() =>
                        {
                            if (!ApplicationShutdown.DeferActivation(args))
                                mainWindow.HandleExternalActivation(args);
                        });
                });
            }

            if (Program.StartupArgs.Length > 0)
            {
                mainWindow.Opened += (_, _) => mainWindow.HandleExternalActivation(Program.StartupArgs);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
