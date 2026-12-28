using System;
using System.Runtime.InteropServices;

namespace LivePhotoBox.Controls;

/// <summary>
/// Queries Windows "Animation effects" accessibility preference (SPI_GETCLIENTAREAANIMATION)
/// with lightweight caching so UI transitions respect reduced-motion settings.
/// </summary>
public static class LpbSystemMotion
{
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    private static long _lastQueryTicksMs;
    private static bool _cachedEnabled = true;

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out bool pvParam, uint fWinIni);

    public static bool IsAnimationEnabled
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return true;

            long now = Environment.TickCount64;
            if (now - _lastQueryTicksMs < 2000)
                return _cachedEnabled;

            _lastQueryTicksMs = now;
            try
            {
                if (SystemParametersInfo(SPI_GETCLIENTAREAANIMATION, 0, out bool enabled, 0))
                    _cachedEnabled = enabled;
            }
            catch
            {
                _cachedEnabled = true;
            }

            return _cachedEnabled;
        }
    }

    public static void InvalidateCache() => _lastQueryTicksMs = 0;
}
