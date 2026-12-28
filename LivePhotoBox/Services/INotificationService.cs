using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace LivePhotoBox.Services;

public enum InAppBannerSeverity
{
    Informational,
    Success,
    Warning,
    Error
}

public sealed record InAppBannerMessage(
    string Title,
    string Message,
    InAppBannerSeverity Severity = InAppBannerSeverity.Informational,
    string? ActionText = null,
    Action? ActionCallback = null);

public interface INotificationService
{
    event Action<InAppBannerMessage>? InAppBannerRequested;
    event Action<string?>? SystemNotificationActivated;
    void Initialize();
    void SetWindowHandle(nint handle);
    void ShowInAppBanner(string title, string message, InAppBannerSeverity severity = InAppBannerSeverity.Informational, string? actionText = null, Action? actionCallback = null);
    void ShowBatchCompleted(string feature, int succeeded, int failed, double elapsedSeconds, string? outputDir = null);
    bool ShowTestSystemNotification();
    string? GetSoundEventWavPath(int soundIndex);
    bool TryPreviewSound(int soundIndex);
}

/// <summary>
/// Windows 10/11 native system Toast Notification service:
/// - MSIX packaged mode: uses package identity directly via ToastNotificationManager.CreateToastNotifier().
/// - Unpackaged mode (Installer / Portable / Dev): registers per-user AUMID under
///   HKCU\Software\Classes\AppUserModelId\LengxiQwQ.LivePhotoBox (zero admin required) and binds the process
///   via SetCurrentProcessExplicitAppUserModelID so real Windows system notifications, Action Center history,
///   selected system audio events, and "Open Output Folder" buttons work across all distributions.
/// </summary>
public sealed class NotificationService : INotificationService
{
    public static NotificationService Instance { get; } = new();

    public const string AppUserModelId = "LengxiQwQ.LivePhotoBox";
    private const string AppDisplayName = "Live Photo Box";

    private readonly object _activeToastsLock = new();
    private readonly HashSet<ToastNotification> _activeToasts = new();
    private nint _windowHandle;
    private int _initialized;
    private Task? _aumidRegistrationTask;

    public event Action<InAppBannerMessage>? InAppBannerRequested;
    public event Action<string?>? SystemNotificationActivated;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? pszSound, nint hmod, uint fdwSound);

    private const int SW_RESTORE = 9;
    private const uint SND_FILENAME = 0x00020000;
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;

    public void Initialize()
    {
        if (Interlocked.Exchange(ref _initialized, 1) != 0) return;

        if (AppInfo.IsPackaged)
            return;

        try
        {
            int hr = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            if (hr != 0)
                LogService.Debug($"SetCurrentProcessExplicitAppUserModelID returned 0x{hr:X8}", LogSource.App);
        }
        catch (Exception ex)
        {
            LogService.Debug($"SetCurrentProcessExplicitAppUserModelID error: {ex.Message}", LogSource.App);
        }

        _aumidRegistrationTask = Task.Run(EnsureUnpackagedAumidRegistered);
    }

    public void SetWindowHandle(nint handle)
    {
        _windowHandle = handle;
        Initialize();
    }

    public void ShowInAppBanner(
        string title,
        string message,
        InAppBannerSeverity severity = InAppBannerSeverity.Informational,
        string? actionText = null,
        Action? actionCallback = null)
    {
        var payload = new InAppBannerMessage(title, message, severity, actionText, actionCallback);
        UiDispatcher.Instance.Post(() => InAppBannerRequested?.Invoke(payload));
    }

    public void ShowBatchCompleted(string feature, int succeeded, int failed, double elapsedSeconds, string? outputDir = null)
    {
        Initialize();

        int frequencyIndex = AppSettingsService.GetOptionIndex("NotificationFrequencyIndex", 6);
        if (!ShouldNotifyForDuration(frequencyIndex, elapsedSeconds))
            return;

        bool backgroundOnly = AppSettingsService.GetValue("IsBackgroundOnlyNotification", true);
        if (backgroundOnly && IsAppInForeground())
        {
            LogService.Debug("System notification suppressed: app is in foreground (background-only mode).", LogSource.App);
            return;
        }

        string title = ResourceService.GetString("Notif_BatchDone_Title");
        string body = failed > 0
            ? ResourceService.Format("Notif_BatchDone_Body_WithFailed", feature, succeeded, failed, FormatElapsed(elapsedSeconds))
            : ResourceService.Format("Notif_BatchDone_Body", feature, succeeded, FormatElapsed(elapsedSeconds));

        string? pageTag = ResolveFeaturePageTag(feature);
        TryShowWindowsToast(title, body, outputDir, pageTag);
    }

    internal static bool ShouldNotifyForDuration(int frequencyIndex, double elapsedSeconds) => frequencyIndex switch
    {
        1 => elapsedSeconds > 15,
        2 => elapsedSeconds > 30,
        3 => elapsedSeconds > 60,
        4 => elapsedSeconds > 120,
        5 => elapsedSeconds > 300,
        6 => false,
        _ => true
    };

    public bool ShowTestSystemNotification()
    {
        Initialize();

        string title = ResourceService.GetString("Notif_BatchDone_Title");
        string body = ResourceService.GetString("SettingsPage_TestNotification_Body");
        if (string.IsNullOrWhiteSpace(body) || body == "SettingsPage_TestNotification_Body")
        {
            body = LocalizationService.Instance.IsChineseUi
                ? "Windows 系统通知已正常连接，批处理完成后将在此处提醒您。"
                : "Windows system notifications are active. You will be notified here when batch tasks finish.";
        }

        return TryShowWindowsToast(title, body, outputDir: null, pageTag: "Settings");
    }

    private bool TryShowWindowsToast(string title, string body, string? outputDir, string? pageTag)
    {
        try
        {
            if (_aumidRegistrationTask is { IsCompleted: false } regTask && !UiDispatcher.Instance.CheckAccess())
                regTask.Wait(TimeSpan.FromSeconds(2));

            int soundIndex = AppSettingsService.GetOptionIndex("NotificationSoundIndex", 4);
            string soundUri = soundIndex switch
            {
                0 => "ms-winsoundevent:Notification.Mail",
                1 => "ms-winsoundevent:Notification.Default",
                2 => "ms-winsoundevent:Notification.Reminder",
                3 => "ms-winsoundevent:Notification.IM",
                4 => "ms-winsoundevent:Notification.Looping.Alarm",
                _ => "ms-winsoundevent:Notification.Mail"
            };

            string safeTitle = SecurityElement.Escape(title) ?? string.Empty;
            string safeBody = SecurityElement.Escape(body) ?? string.Empty;
            string safePageArg = SecurityElement.Escape(pageTag ?? string.Empty) ?? string.Empty;

            string actionsXml = string.Empty;
            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                string openBtnLabel = SecurityElement.Escape(ResourceService.GetString("Notif_OpenOutputFolder")) ?? "Open";
                actionsXml = $"<actions><action content=\"{openBtnLabel}\" arguments=\"open_output\" /></actions>";
            }

            string audioXml = soundIndex == 4
                ? $"<audio src=\"{soundUri}\" loop=\"false\" />"
                : $"<audio src=\"{soundUri}\" />";

            string xmlText =
                $"<toast launch=\"{safePageArg}\">" +
                $"<visual><binding template=\"ToastGeneric\">" +
                $"<text>{safeTitle}</text>" +
                $"<text>{safeBody}</text>" +
                $"</binding></visual>" +
                actionsXml +
                audioXml +
                $"</toast>";

            var xml = new XmlDocument();
            xml.LoadXml(xmlText);
            var toast = new ToastNotification(xml);

            TrackToastLifecycle(toast, outputDir, pageTag);

            ToastNotifier notifier = AppInfo.IsPackaged
                ? ToastNotificationManager.CreateToastNotifier()
                : ToastNotificationManager.CreateToastNotifier(AppUserModelId);
            notifier.Show(toast);
            LogService.Info($"Windows system toast shown (soundIndex={soundIndex}, page={pageTag ?? "none"}).", LogSource.App);
            return true;
        }
        catch (Exception ex)
        {
            LogService.Warn($"Windows system toast failed: {ex.Message}", source: LogSource.App);
            return false;
        }
    }

    private void TrackToastLifecycle(ToastNotification toast, string? outputDir, string? pageTag)
    {
        lock (_activeToastsLock)
        {
            _activeToasts.Add(toast);
        }

        void Untrack(ToastNotification sender)
        {
            lock (_activeToastsLock)
            {
                _activeToasts.Remove(sender);
            }
        }

        toast.Activated += (sender, args) =>
        {
            Untrack(sender);
            try
            {
                string? invokedArgs = (args as ToastActivatedEventArgs)?.Arguments;
                if (string.Equals(invokedArgs, "open_output", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(outputDir))
                {
                    UiDispatcher.Instance.Post(() =>
                        FilePickerService.Instance.OpenFolderInExplorer(outputDir));
                    return;
                }

                UiDispatcher.Instance.Post(() =>
                {
                    BringMainWindowToForeground();
                    if (!string.IsNullOrWhiteSpace(pageTag))
                        SystemNotificationActivated?.Invoke(pageTag);
                });
            }
            catch (Exception ex)
            {
                LogService.Debug($"Toast activation handler error: {ex.Message}", LogSource.App);
            }
        };

        toast.Dismissed += (sender, _) => Untrack(sender);
        toast.Failed += (sender, args) =>
        {
            Untrack(sender);
            LogService.Warn($"Windows toast delivery failed: 0x{args.ErrorCode.HResult:X8}", source: LogSource.App);
        };
    }

    private void BringMainWindowToForeground()
    {
        if (_windowHandle == nint.Zero) return;
        try
        {
            if (IsIconic(_windowHandle))
                ShowWindow(_windowHandle, SW_RESTORE);
            SetForegroundWindow(_windowHandle);
        }
        catch { }
    }

    private static void EnsureUnpackagedAumidRegistered()
    {
        try
        {
            string localDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LivePhotoBox");
            Directory.CreateDirectory(localDataDir);

            string iconPath = Path.Combine(localDataDir, "AppNotificationIcon.png");
            if (!File.Exists(iconPath))
            {
                try
                {
                    using Stream assetStream = AssetLoader.Open(
                        new Uri("avares://LivePhotoBox/Assets/Icons/AppIcon-Store-300.png"));
                    using var fs = new FileStream(iconPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                    assetStream.CopyTo(fs);
                }
                catch (Exception iconEx)
                {
                    LogService.Debug($"Notification icon extraction skipped: {iconEx.Message}", LogSource.App);
                }
            }

            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(
                $@"Software\Classes\AppUserModelId\{AppUserModelId}");
            if (key != null)
            {
                key.SetValue("DisplayName", AppDisplayName, RegistryValueKind.String);
                key.SetValue("IconBackgroundColor", "00000000", RegistryValueKind.String);
                if (File.Exists(iconPath))
                    key.SetValue("IconUri", iconPath, RegistryValueKind.String);
            }
        }
        catch (Exception ex)
        {
            LogService.Warn($"Unpackaged AUMID registry setup failed: {ex.Message}", source: LogSource.App);
        }
    }

    private static string? ResolveFeaturePageTag(string feature)
    {
        if (string.IsNullOrWhiteSpace(feature)) return null;
        if (feature == ResourceService.GetString("Notif_Feature_Merge") ||
            feature == ResourceService.GetString("Nav_Merge.Content"))
            return "Merge";
        if (feature == ResourceService.GetString("Notif_Feature_Split") ||
            feature == ResourceService.GetString("Nav_Split.Content"))
            return "Split";
        if (feature == ResourceService.GetString("Notif_Feature_Repair") ||
            feature == ResourceService.GetString("Nav_Repair.Content"))
            return "Repair";
        return null;
    }

    public string? GetSoundEventWavPath(int soundIndex)
    {
        string eventName = soundIndex switch
        {
            0 => "Notification.Mail",
            1 => "Notification.Default",
            2 => "Notification.Reminder",
            3 => "Notification.IM",
            4 => "Notification.Looping.Alarm",
            _ => "Notification.Mail"
        };

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                $@"AppEvents\Schemes\Apps\.Default\{eventName}\.current");
            string? path = key?.GetValue(null) as string;
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch (Exception ex)
        {
            LogService.Debug($"Failed to read sound event path: {ex.Message}", LogSource.App);
            return null;
        }
    }

    public bool TryPreviewSound(int soundIndex)
    {
        string? wavPath = GetSoundEventWavPath(soundIndex);
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
            return false;

        try
        {
            if (!PlaySoundW(wavPath, nint.Zero, SND_FILENAME | SND_ASYNC | SND_NODEFAULT))
                return false;

            LogService.Info($"Notification sound preview: {Path.GetFileName(wavPath)}", LogSource.Settings);
            return true;
        }
        catch (Exception ex)
        {
            LogService.Debug($"Notification preview failed: {ex.Message}", LogSource.Settings);
            return false;
        }
    }

    private bool IsAppInForeground()
    {
        nint foregroundWindow = GetForegroundWindow();
        return foregroundWindow != nint.Zero
            && GetWindowThreadProcessId(foregroundWindow, out uint processId) != 0
            && processId == (uint)Environment.ProcessId;
    }

    private static string FormatElapsed(double seconds)
    {
        if (seconds < 60)
            return ResourceService.Format("Time_Seconds", (int)seconds);

        int minutes = (int)(seconds / 60);
        int secs = (int)(seconds % 60);
        return ResourceService.Format("Time_MinutesSeconds", minutes, secs);
    }
}
