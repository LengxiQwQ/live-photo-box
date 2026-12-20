using System;
using System.Diagnostics;
using System.IO;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

/// <summary>File-backed GUI previews belong to the process that created them.</summary>
internal static class PreviewTempFiles
{
    private static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "LivePhotoBox");
    private static readonly string Sessions = Path.Combine(TempRoot, "preview-sessions");
    internal static string CurrentSession { get; } = Path.Combine(Sessions, Environment.ProcessId.ToString());

    internal static void ClearCurrentSession()
    {
        try
        {
            if ((File.GetAttributes(TempRoot) & FileAttributes.ReparsePoint) == 0 &&
                (File.GetAttributes(Sessions) & FileAttributes.ReparsePoint) == 0)
                DeleteDirectory(CurrentSession);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Debug($"Preview cache cleanup deferred: {ex.Message}", LogSource.UI);
        }
    }

    internal static void PruneAbandonedSessions()
    {
        DateTime cutoff = DateTime.UtcNow.AddDays(-1);
        Prune(Sessions, cutoff);
        // Versions before preview-sessions already used PID-owned directories for live previews.
        Prune(Path.Combine(TempRoot, "live-preview"), cutoff);
        Prune(Path.Combine(Path.GetTempPath(), "LivePhotoBox_Update"), DateTime.UtcNow.AddDays(-7), updateStaging: true);
    }

    private static void Prune(string path, DateTime cutoff, bool updateStaging = false)
    {
        try
        {
            var root = new DirectoryInfo(path);
            if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0 ||
                (root.Parent!.Attributes & FileAttributes.ReparsePoint) != 0)
                return;

            foreach (DirectoryInfo dir in root.EnumerateDirectories())
            {
                if (dir.LastWriteTimeUtc > cutoff || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                string ownerId = dir.Name;
                if (updateStaging)
                {
                    int separator = ownerId.IndexOf('-');
                    if (separator < 1 || !Guid.TryParseExact(ownerId.AsSpan(separator + 1), "N", out _))
                        continue;
                    ownerId = ownerId[..separator];
                }
                if (!int.TryParse(ownerId, out int pid) || pid <= 0 || ownerId != pid.ToString())
                    continue;

                try
                {
                    using var owner = Process.GetProcessById(pid);
                }
                catch (ArgumentException)
                {
                    // No such process. Do not infer ownership from timestamp alone.
                    DeleteDirectory(dir.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Debug($"Preview cache sweep deferred: {ex.Message}", LogSource.UI);
        }
    }

    private static void DeleteDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogService.Debug($"Preview cache cleanup deferred: {ex.Message}", LogSource.UI);
        }
    }
}
