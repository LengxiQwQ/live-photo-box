using System;
using System.IO;

namespace LivePhotoBox.Interop;

internal static class WindowsNativePath
{
    internal static string Extended(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    internal static string NtObjectPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\??\UNC\" + full[8..];
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return @"\??\" + full[4..];
        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\??\UNC\" + full[2..] : @"\??\" + full;
    }
}
