using System;
using System.IO;

namespace LivePhotoBox.Helpers;

/// <summary>
/// 实况照片文件名展示格式化工具（单文件保留常规后缀，双文件显示 (JPG+MOV) 组合后缀）。
/// </summary>
public static class DisplayFileNameFormatter
{
    public static string FormatDisplayFileName(string fileName, bool isDualFileLivePhoto, string? videoExtension = null)
    {
        if (string.IsNullOrEmpty(fileName))
            return string.Empty;

        string nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
        string imageExt = Path.GetExtension(fileName).ToUpperInvariant();

        if (isDualFileLivePhoto && !string.IsNullOrEmpty(videoExtension))
        {
            string truncatedName = nameWithoutExt.Length > 19
                ? nameWithoutExt[..19] + "…"
                : nameWithoutExt;
            string imgNoDot = imageExt.TrimStart('.');
            string vidNoDot = videoExtension.TrimStart('.').ToUpperInvariant();
            return $"{truncatedName} ({imgNoDot}+{vidNoDot})";
        }

        if (nameWithoutExt.Length > 19)
            return nameWithoutExt[..19] + "…" + nameWithoutExt[^4..] + imageExt;

        return nameWithoutExt + imageExt;
    }

    public static string FormatFullDisplayFileName(string fileName, bool isDualFileLivePhoto, string? videoExtension = null)
    {
        if (string.IsNullOrEmpty(fileName))
            return string.Empty;

        string nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
        string imageExt = Path.GetExtension(fileName).ToUpperInvariant();

        if (isDualFileLivePhoto && !string.IsNullOrEmpty(videoExtension))
        {
            string imgNoDot = imageExt.TrimStart('.');
            string vidNoDot = videoExtension.TrimStart('.').ToUpperInvariant();
            return $"{nameWithoutExt} ({imgNoDot}+{vidNoDot})";
        }

        return nameWithoutExt + imageExt;
    }
}
