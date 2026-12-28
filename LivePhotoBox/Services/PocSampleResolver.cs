using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Services;

public sealed record PocSampleItem(
    string DisplayName,
    string SourcePath,
    bool IsEmbeddedLivePhoto);

/// <summary>
/// Resolves real-device test samples from designs/各个机型测试 (strictly read-only)
/// and extracts embedded motion videos into a managed temp workspace for playback PoC.
/// </summary>
public static class PocSampleResolver
{
    public static string? FindRepoRoot()
    {
#if LPB_DEV_HARNESS
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10 && !string.IsNullOrEmpty(dir); i++)
        {
            if (Directory.Exists(Path.Combine(dir, "designs", "各个机型测试")) &&
                File.Exists(Path.Combine(dir, "Live Photo Box.sln")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }

        string cwd = Directory.GetCurrentDirectory();
        if (Directory.Exists(Path.Combine(cwd, "designs", "各个机型测试")))
            return cwd;
#endif
        return null;
    }

    public static IReadOnlyList<PocSampleItem> DiscoverSamples()
    {
#if !LPB_DEV_HARNESS
        return [];
#else
        string? root = FindRepoRoot();
        if (root == null) return [];

        string corpusDir = Path.Combine(root, "designs", "各个机型测试");
        var list = new List<PocSampleItem>();

        void AddIfExists(string name, string fileName, bool embedded)
        {
            string full = Path.Combine(corpusDir, fileName);
            if (File.Exists(full))
                list.Add(new PocSampleItem(name, full, embedded));
        }

        AddIfExists("Apple MOV (双文件 苹果双文件.MOV)", "苹果双文件.MOV", embedded: false);
        AddIfExists("Apple MOV 2 (苹果-双文件.MOV)", "苹果-双文件.MOV", embedded: false);
        AddIfExists("vivo MP4 (vivo双文件.mp4)", "vivo双文件.mp4", embedded: false);
        AddIfExists("Huawei Mate80 HEIC (10-bit HDR 内嵌)", "华为Mate80.heic", embedded: true);
        AddIfExists("Huawei Mate80 JPG (内嵌)", "华为-Mate80.jpg", embedded: true);
        AddIfExists("OPPO JPG (内嵌)", "oppo.jpg", embedded: true);
        AddIfExists("OnePlus JPG (内嵌)", "一加.jpg", embedded: true);
        AddIfExists("Xiaomi JPG (内嵌)", "小米.jpg", embedded: true);
        AddIfExists("Samsung HEIC (内嵌)", "三星.heic", embedded: true);
        AddIfExists("vivo JPG (内嵌)", "vivo.jpg", embedded: true);

        return list;
#endif
    }

    public static async Task<(string? VideoPath, string? TempDirToClean)> ResolvePlayableVideoPathAsync(
        PocSampleItem sample,
        CancellationToken ct = default)
    {
        if (!sample.IsEmbeddedLivePhoto)
            return (sample.SourcePath, null);

        string tempDir = Path.Combine(
            Path.GetTempPath(),
            "LivePhotoBox",
            "poc-samples",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            string? extracted = await CoverChangeService.ExtractEmbeddedVideoForPreviewAsync(
                sample.SourcePath,
                LivePhotoProtocolType.Unknown,
                tempDir,
                ct).ConfigureAwait(false);

            if (string.IsNullOrEmpty(extracted) || !File.Exists(extracted))
            {
                TryDeleteDirectory(tempDir);
                return (null, null);
            }

            return (extracted, tempDir);
        }
        catch
        {
            TryDeleteDirectory(tempDir);
            throw;
        }
    }

    public static void TryDeleteDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
