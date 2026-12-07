using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace LivePhotoBox.Avalonia.Services;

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
    void SetWindowHandle(nint handle);
    void ShowInAppBanner(string title, string message, InAppBannerSeverity severity = InAppBannerSeverity.Informational, string? actionText = null, Action? actionCallback = null);
    void ShowBatchCompleted(string feature, int succeeded, int failed, double elapsedSeconds, string? outputDir = null);
    string? GetSoundEventWavPath(int soundIndex);
    void PreviewSound(int soundIndex);
}

/// <summary>
/// Zero-WinAppSDK notification service:
/// Uses built-in Windows 10/11 WinRT ToastNotificationManager when packaged/registered,
/// with automatic in-app FAInfoBar fallback for portable builds, plus Win32 PlaySoundW sound preview.
/// </summary>
public sealed class AvaloniaNotificationService : INotificationService
{
    public static AvaloniaNotificationService Instance { get; } = new();

    private const string AppUserModelId = "LengxiQwQ.LivePhotoBox";
    private nint _windowHandle;

    public event Action<InAppBannerMessage>? InAppBannerRequested;

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? pszSound, nint hmod, uint fdwSound);

    private const uint SND_FILENAME = 0x00020000;
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;

    public void SetWindowHandle(nint handle) => _windowHandle = handle;

    public void ShowInAppBanner(
        string title,
        string message,
        InAppBannerSeverity severity = InAppBannerSeverity.Informational,
        string? actionText = null,
        Action? actionCallback = null)
    {
        var payload = new InAppBannerMessage(title, message, severity, actionText, actionCallback);
        AvaloniaUiDispatcher.Instance.Post(() => InAppBannerRequested?.Invoke(payload));
    }

    public void ShowBatchCompleted(string feature, int succeeded, int failed, double elapsedSeconds, string? outputDir = null)
    {
        int frequencyIndex = AppSettingsService.GetValue("NotificationFrequencyIndex", 0);
        int thresholdSeconds = frequencyIndex switch
        {
            1 => 15,
            2 => 30,
            3 => 60,
            4 => 120,
            5 => 300,
            6 => int.MaxValue,
            _ => 0
        };

        if (elapsedSeconds < thresholdSeconds)
            return;

        bool backgroundOnly = AppSettingsService.GetValue("IsBackgroundOnlyNotification", true);
        if (backgroundOnly && IsAppInForeground())
            return;

        string title = ResourceService.GetString("Notif_BatchDone_Title");
        string body = failed > 0
            ? ResourceService.Format("Notif_BatchDone_Body_WithFailed", feature, succeeded, failed, FormatElapsed(elapsedSeconds))
            : ResourceService.Format("Notif_BatchDone_Body", feature, succeeded, FormatElapsed(elapsedSeconds));

        bool toastShown = TryShowWindowsToast(title, body);
        if (!toastShown)
        {
            Action? openFolder = string.IsNullOrWhiteSpace(outputDir)
                ? null
                : () => AvaloniaFilePickerService.Instance.OpenFolderInExplorer(outputDir);
            string? actionText = openFolder != null
                ? ResourceService.GetString("Notif_OpenOutputFolder")
                : null;
            ShowInAppBanner(
                title,
                body,
                failed > 0 ? InAppBannerSeverity.Warning : InAppBannerSeverity.Success,
                actionText,
                openFolder);
        }
    }

    private bool TryShowWindowsToast(string title, string body)
    {
        try
        {
            int soundIndex = AppSettingsService.GetValue("NotificationSoundIndex", 0);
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
            string xmlText =
                $"<toast scenario=\"reminder\">" +
                $"<visual><binding template=\"ToastGeneric\">" +
                $"<text>{safeTitle}</text>" +
                $"<text>{safeBody}</text>" +
                $"</binding></visual>" +
                $"<audio src=\"{soundUri}\" />" +
                $"</toast>";

            var xml = new XmlDocument();
            xml.LoadXml(xmlText);
            var toast = new ToastNotification(xml);

            ToastNotifier notifier = AppInfo.IsPackaged
                ? ToastNotificationManager.CreateToastNotifier()
                : ToastNotificationManager.CreateToastNotifier(AppUserModelId);
            notifier.Show(toast);
            return true;
        }
        catch (Exception ex)
        {
            LogService.Debug($"Native Windows toast unavailable (using in-app fallback): {ex.Message}", LogSource.App);
            return false;
        }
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

    public void PreviewSound(int soundIndex)
    {
        string? wavPath = GetSoundEventWavPath(soundIndex);
        if (string.IsNullOrWhiteSpace(wavPath) || !File.Exists(wavPath))
            return;

        try
        {
            PlaySoundW(wavPath, nint.Zero, SND_FILENAME | SND_ASYNC | SND_NODEFAULT);
            LogService.Info($"Notification sound preview: {Path.GetFileName(wavPath)}", LogSource.Settings);
        }
        catch (Exception ex)
        {
            LogService.Debug($"Notification preview failed: {ex.Message}", LogSource.Settings);
        }
    }

    private bool IsAppInForeground()
    {
        if (_windowHandle == nint.Zero) return false;
        return GetForegroundWindow() == _windowHandle;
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
