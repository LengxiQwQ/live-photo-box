using System;
using System.IO;
using System.Runtime.InteropServices;

namespace LivePhotoBox.Cli.Infrastructure
{
    /// <summary>CLI 安装渠道。</summary>
    internal enum CliInstallChannel
    {
        /// <summary>Microsoft Store (MSIX) 安装。</summary>
        MicrosoftStore,

        /// <summary>便携 zip（独立 CLI zip 或便携版解压）。</summary>
        PortableCli,

        /// <summary>GUI + CLI 便携包（Live Photo Box.exe 与 CLI 同目录）。</summary>
        PortableBundle,

        /// <summary>Inno Setup 安装版（setup.exe）。</summary>
        InnoSetup,

        /// <summary>Scoop 包管理器安装（scoop install，路径位于 ~\scoop\apps\）。</summary>
        Scoop,

        /// <summary>WinGet portable 包安装。</summary>
        WinGet
    }

    /// <summary>
    /// 检测当前 CLI 副本的安装渠道，用于 --version / --info 展示。
    /// 判定顺序：Microsoft Store (MSIX) → WinGet（ARP 注册表）→ Scoop（路径）→ Inno Setup（unins000.exe）→ 便携。
    /// </summary>
    internal static class InstallChannelDetector
    {
        private const int ErrorInsufficientBuffer = 122;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, nint packageFullName);

        private static readonly Lazy<bool> IsPackagedProcess = new(() =>
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                uint len = 0;
                return GetCurrentPackageFullName(ref len, nint.Zero) == ErrorInsufficientBuffer;
            }
            catch
            {
                return false;
            }
        });

        /// <summary>
        /// 返回当前副本的安装渠道。
        /// </summary>
        /// <param name="baseDirectory">运行目录，默认取 AppContext.BaseDirectory。</param>
        public static CliInstallChannel GetChannel(string? baseDirectory = null)
        {
            if (baseDirectory is null && IsPackagedProcess.Value)
                return CliInstallChannel.MicrosoftStore;

            var dir = baseDirectory ?? AppContext.BaseDirectory;

            if (WingetInstallDetector.IsWingetManaged(dir))
                return CliInstallChannel.WinGet;

            // Scoop 包管理器安装：无卸载器，按路径识别（~\scoop\apps\ 或 SCOOP 自定义根）
            if (IsScoopManaged(dir))
                return CliInstallChannel.Scoop;

            // Inno Setup 安装版会在应用目录生成卸载器，便携版不会
            if (File.Exists(Path.Combine(dir, "unins000.exe")))
                return CliInstallChannel.InnoSetup;

            // GUI 便携包：GUI 主程序与 CLI 同目录
            if (IsGuiCoLocated(dir))
                return CliInstallChannel.PortableBundle;

            return CliInstallChannel.PortableCli;
        }

        private static bool IsScoopManaged(string dir)
        {
            if (IsUnderScoopApps(dir, Environment.GetEnvironmentVariable("SCOOP"),
                    Environment.SpecialFolder.UserProfile))
                return true;

            return IsUnderScoopApps(dir, Environment.GetEnvironmentVariable("SCOOP_GLOBAL"),
                Environment.SpecialFolder.CommonApplicationData);
        }

        private static bool IsUnderScoopApps(string dir, string? envOverride,
            Environment.SpecialFolder defaultFolder)
        {
            string? trimmedEnv = envOverride?.Trim().Trim('"').Trim();
            string root = !string.IsNullOrWhiteSpace(trimmedEnv)
                ? trimmedEnv
                : Path.Combine(Environment.GetFolderPath(defaultFolder), "scoop");
            if (string.IsNullOrWhiteSpace(root))
                return false;

            try
            {
                string fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                string appsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root, "apps")));
                return fullDir.StartsWith(appsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 返回安装渠道的展示文本。统一格式：&lt;渠道名&gt; (CLI-only | GUI + CLI)。
        /// </summary>
        /// <param name="baseDirectory">运行目录，默认取 AppContext.BaseDirectory。</param>
        public static string GetChannelDisplay(string? baseDirectory = null)
        {
            var dir = baseDirectory ?? AppContext.BaseDirectory;
            return GetChannel(baseDirectory) switch
            {
                CliInstallChannel.MicrosoftStore => "Microsoft Store (MSIX)",
                // WinGet 包发布的是 CLI-only zip，固定为 CLI-only
                CliInstallChannel.WinGet => "WinGet (CLI-only)",
                CliInstallChannel.Scoop => IsGuiCoLocated(dir)
                    ? "Scoop (GUI + CLI)"
                    : "Scoop (CLI-only)",
                CliInstallChannel.InnoSetup => "Inno Setup installer (GUI + CLI)",
                CliInstallChannel.PortableBundle => "Portable (GUI + CLI)",
                // 枚举剩余值仅 PortableCli，这里只作防御性兜底
                _ => "Portable (CLI-only)"
            };
        }

        // GUI 主程序是否与 CLI 同目录（注意：Windows NTFS 大小写不敏感，绝不能检查 LivePhotoBox.exe，否则会误命中 CLI 别名 livephotobox.exe）
        internal static bool IsGuiCoLocated(string dir) =>
            File.Exists(Path.Combine(dir, "Live Photo Box.exe")) ||
            File.Exists(Path.Combine(dir, "LivePhotoBox.Avalonia.exe"));
    }
}
