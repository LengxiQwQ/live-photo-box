using System;
using System.Reflection;
using System.Runtime.InteropServices;

namespace LivePhotoBox.Avalonia.Services;

/// <summary>
/// Application identity, version and packaging helper (zero WinAppSDK dependency).
/// </summary>
public static class AppInfo
{
    private static bool? _isPackaged;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, IntPtr packageFullName);

    public static bool IsPackaged
    {
        get
        {
            if (_isPackaged.HasValue)
                return _isPackaged.Value;

            try
            {
                uint length = 0;
                int status = GetCurrentPackageFullName(ref length, IntPtr.Zero);
                _isPackaged = status is 0 or 122; // APPMODEL_ERROR_NO_PACKAGE = 15700
            }
            catch
            {
                _isPackaged = false;
            }

            return _isPackaged.Value;
        }
    }

    public static string AppVersion
    {
        get
        {
            if (IsPackaged)
            {
                try
                {
                    var v = Windows.ApplicationModel.Package.Current.Id.Version;
                    return $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
                }
                catch
                {
                    // Fall through to assembly version.
                }
            }

            Version? av = Assembly.GetEntryAssembly()?.GetName()?.Version;
            return av != null ? $"{av.Major}.{av.Minor}.{Math.Max(0, av.Build)}" : "0.0.0";
        }
    }

    public static string DisplayVersion
    {
        get
        {
            if (LivePhotoBox.Services.ReleaseChannel.BetaTag is { } tag) return tag[1..];
            string[] parts = AppVersion.Split('.');
            return parts.Length > 3
                ? string.Join('.', parts[0], parts[1], parts[2])
                : AppVersion;
        }
    }

    public static string? SourceRevisionShort
    {
        get
        {
            string? infoVer = Assembly.GetEntryAssembly()
                ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            if (string.IsNullOrWhiteSpace(infoVer))
                return null;

            int plusIdx = infoVer.IndexOf('+');
            if (plusIdx < 0 || plusIdx + 1 >= infoVer.Length)
                return null;

            string rev = infoVer[(plusIdx + 1)..].Trim();
            if (rev.Length == 0)
                return null;

            return rev.Length > 7 ? rev[..7] : rev;
        }
    }

    public static string DisplayVersionWithRevision =>
        string.IsNullOrWhiteSpace(SourceRevisionShort)
            ? DisplayVersion
            : $"{DisplayVersion} ({SourceRevisionShort})";

    public static string DeploymentModeResourceKey => InstallChannelDetector.GetChannel() switch
    {
        GuiInstallChannel.Store => "AboutPage_Mode_Store",
        GuiInstallChannel.InnoSetup => "AboutPage_Mode_Installer",
        GuiInstallChannel.Scoop => "AboutPage_Mode_Scoop",
        _ => "AboutPage_Mode_Portable"
    };
}
