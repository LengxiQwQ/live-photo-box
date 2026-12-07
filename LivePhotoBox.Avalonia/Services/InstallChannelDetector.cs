using System;
using System.Diagnostics;
using System.IO;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

/// <summary>
/// GUI installation channel enum — kept strictly identical across Store / InnoSetup / Scoop / Portable.
/// </summary>
public enum GuiInstallChannel
{
    Store,
    InnoSetup,
    Scoop,
    Portable
}

/// <summary>
/// Detects current GUI installation channel with the exact same 4-channel rules as WinUI 3 and CLI:
/// Store (MSIX) -> Inno Setup (unins000.exe v51.* / unins000.dat) -> Scoop (apps\ tree) -> Portable.
/// </summary>
public static class InstallChannelDetector
{
    public static GuiInstallChannel GetChannel(string? baseDirectory = null)
    {
        string dir = baseDirectory ?? AppContext.BaseDirectory;

        GuiInstallChannel channel;
        if (AppInfo.IsPackaged)
            channel = GuiInstallChannel.Store;
        else if (IsInnoSetupUninstaller(dir))
            channel = GuiInstallChannel.InnoSetup;
        else if (IsScoopManaged(dir))
            channel = GuiInstallChannel.Scoop;
        else
            channel = GuiInstallChannel.Portable;

        LogService.Info($"InstallChannel detected: {channel} (dir={dir})", LogSource.System);
        return channel;
    }

    public static bool IsInnoSetup() => IsInnoSetupUninstaller(AppContext.BaseDirectory);

    public static bool IsInnoSetupUninstaller(string dir)
    {
        string uninstaller = Path.Combine(dir, "unins000.exe");
        if (!File.Exists(uninstaller))
            return false;

        try
        {
            var vi = FileVersionInfo.GetVersionInfo(uninstaller);
            if (vi.FileVersion != null &&
                vi.FileVersion.StartsWith("51.", StringComparison.Ordinal))
            {
                return true;
            }
        }
        catch
        {
            // Fall through to loose fallback.
        }

        return File.Exists(Path.Combine(dir, "unins000.dat"));
    }

    public static bool IsScoopManaged(string dir)
    {
        if (IsUnderScoopApps(dir, Environment.GetEnvironmentVariable("SCOOP"), Environment.SpecialFolder.UserProfile))
            return true;

        return IsUnderScoopApps(dir, Environment.GetEnvironmentVariable("SCOOP_GLOBAL"), Environment.SpecialFolder.CommonApplicationData);
    }

    public static string GetDistributionDisplayText()
    {
        string mode = ResourceService.GetString(AppInfo.DeploymentModeResourceKey);
        bool hasCli = File.Exists(Path.Combine(AppContext.BaseDirectory, "livephotobox-boot.exe"));
        string cliSuffix = hasCli
            ? ResourceService.GetString("AboutPage_Mode_HasCli")
            : ResourceService.GetString("AboutPage_Mode_GuiOnly");
        return mode + cliSuffix;
    }

    private static bool IsUnderScoopApps(string dir, string? envOverride, Environment.SpecialFolder defaultFolder)
    {
        string root = !string.IsNullOrEmpty(envOverride)
            ? envOverride
            : Path.Combine(Environment.GetFolderPath(defaultFolder), "scoop");

        if (string.IsNullOrEmpty(root))
            return false;

        string appsDir = Path.Combine(root, "apps");
        return dir.StartsWith(appsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
