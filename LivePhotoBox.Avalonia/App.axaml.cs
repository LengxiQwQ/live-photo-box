using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using LivePhotoBox.Avalonia.Controls;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Avalonia.ViewModels;
using LivePhotoBox.Avalonia.Views;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["LpbUiFontFamily"] = LpbTypography.UiFontFamily;
        Resources["LpbMonospaceFontFamily"] = LpbTypography.MonospaceFontFamily;
        Resources["ContentControlThemeFontFamily"] = LpbTypography.UiFontFamily;
        LogService.Initialize();
        AvaloniaCrashHandler.Initialize();
        LogService.Info($"Avalonia build: {AppInfo.DisplayVersionWithRevision}", LogSource.System);
        ResourceService.SetProvider(AvaloniaLocalizationService.Instance);

        int langIndex = AppSettingsService.GetValue("LanguageIndex", 0);
        AvaloniaLocalizationService.Instance.ApplyLanguageIndex(langIndex);

        int themeIndex = AppSettingsService.GetValue("ElementTheme", 0);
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
        _ = Task.Run(UpdateService.CleanupUpdateTempFiles);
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
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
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

            bool verifyInsightsExit = Array.IndexOf(Program.StartupArgs, "--verify-insights-exit") >= 0;
            var mainWindow = new MainWindow(isOffscreenAuditMode: verifyInsightsExit);
            if (verifyInsightsExit) mainWindow.EnableOffscreenAuditMode();
            desktop.MainWindow = mainWindow;
            mainWindow.Opened += (_, _) =>
            {
                if (verifyInsightsExit)
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var auxiliary = new global::Avalonia.Controls.Window
                        {
                            Position = new PixelPoint(-30000, -30000), ShowInTaskbar = false
                        };
                        auxiliary.Show(mainWindow);
                        auxiliary.Closed += (_, _) => Console.WriteLine("INSIGHTS_TEST_AUXILIARY_CLOSED");
                        mainWindow.Closed += (_, _) => Console.WriteLine("INSIGHTS_TEST_MAIN_CLOSED");
                        AvaloniaApplicationShutdown.BeginShutdown(mainWindow, true, false, () => { }, () => { });
                    });
                }
                else
                {
                    _ = Task.Run(InsightsUpload.QueueActivity);
                    _ = UpdateDialogService.CheckAtStartupAsync();
                }
            };

            if (Program.SingleInstance != null)
            {
                Program.SingleInstance.ActivationReceived += args =>
                {
                    if (!AvaloniaApplicationShutdown.DeferActivation(args))
                        AvaloniaUiDispatcher.Instance.Post(() =>
                        {
                            if (!AvaloniaApplicationShutdown.DeferActivation(args))
                                mainWindow.HandleExternalActivation(args);
                        });
                };
            }

            if (Program.StartupArgs.Length > 0)
            {
                mainWindow.Opened += (_, _) => mainWindow.HandleExternalActivation(Program.StartupArgs);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
