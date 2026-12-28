using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using LivePhotoBox.Models;
using Microsoft.Win32.SafeHandles;

namespace LivePhotoBox.Services;

/// <summary>
/// Unified protection guard preventing export/save operations from overwriting any source,
/// replacement, externally edited, or inserted input file—even across hard links, symbolic links,
/// junction points, or 8.3 short paths on Windows NTFS.
/// </summary>
public static class SourceFileOverwriteGuard
{
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004; // READ | WRITE | DELETE
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint dwVolumeSerialNumber;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint nNumberOfLinks;
        public uint nFileIndexHigh;
        public uint nFileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    /// <summary>
    /// Collects all protected input paths associated with an edit document and draft state.
    /// </summary>
    public static IReadOnlyList<string> CollectProtectedSourcePaths(
        EditDocument? doc,
        EditDraftState? draft,
        params string?[] extraPaths)
    {
        var list = new List<string>(8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfPresent(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;
            string normalized = NormalizePathOrOriginal(candidate);
            if (seen.Add(normalized))
                list.Add(normalized);
        }

        if (doc != null)
        {
            AddIfPresent(doc.PrimaryPath);
            AddIfPresent(doc.MotionPath);
            foreach (string seqPath in doc.SequenceImagePaths)
                AddIfPresent(seqPath);
        }

        if (draft != null)
        {
            AddIfPresent(draft.ReplacedCoverPath);
            AddIfPresent(draft.ReplacedVideoPath);

            foreach (string extFramePath in draft.ExternallyEditedFrames.Values)
                AddIfPresent(extFramePath);

            foreach (EditInsertedFrame inserted in draft.InsertedFrames)
            {
                if (!inserted.IsFreezeCopy)
                    AddIfPresent(inserted.ImagePath);
            }

            foreach (TimelineVideoClip clip in draft.VideoClips)
            {
                AddIfPresent(clip.AssetPath);
                AddIfPresent(clip.FrameImagePath);
            }

            foreach (TimelineAudioClip audioClip in draft.AudioClips)
            {
                AddIfPresent(audioClip.AssetPath);
            }
        }

        if (extraPaths != null)
        {
            foreach (string? extra in extraPaths)
                AddIfPresent(extra);
        }

        return list;
    }

    /// <summary>
    /// Returns the first protected source path that refers to the same file as <paramref name="targetPath"/>,
    /// or null when <paramref name="targetPath"/> is safe to write.
    /// </summary>
    public static string? FindConflictingSourcePath(
        string? targetPath,
        EditDocument? doc,
        EditDraftState? draft,
        params string?[] extraPaths)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return null;

        IReadOnlyList<string> sources = CollectProtectedSourcePaths(doc, draft, extraPaths);
        return FindConflictingSourcePath(targetPath, sources);
    }

    public static string? FindConflictingSourcePath(
        string? targetPath,
        IEnumerable<string?> protectedSources)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || protectedSources == null)
            return null;

        string normalizedTarget = NormalizePathOrOriginal(targetPath);
        FileIdentity? targetId = TryGetFileIdentity(normalizedTarget);

        foreach (string? src in protectedSources)
        {
            if (string.IsNullOrWhiteSpace(src))
                continue;

            string normalizedSrc = NormalizePathOrOriginal(src);
            if (string.Equals(normalizedTarget, normalizedSrc, StringComparison.OrdinalIgnoreCase))
                return src;

            if (targetId.HasValue)
            {
                FileIdentity? srcId = TryGetFileIdentity(normalizedSrc);
                if (srcId.HasValue && targetId.Value.Equals(srcId.Value))
                    return src;
            }
        }

        return null;
    }

    public static bool IsSameFile(string? pathA, string? pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
            return false;

        string normA = NormalizePathOrOriginal(pathA);
        string normB = NormalizePathOrOriginal(pathB);
        if (string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase))
            return true;

        FileIdentity? idA = TryGetFileIdentity(normA);
        if (!idA.HasValue)
            return false;

        FileIdentity? idB = TryGetFileIdentity(normB);
        return idB.HasValue && idA.Value.Equals(idB.Value);
    }

    public static void EnsureNotSourceOverwrite(
        string? targetPath,
        EditDocument? doc,
        EditDraftState? draft,
        params string?[] extraPaths)
    {
        if (FindConflictingSourcePath(targetPath, doc, draft, extraPaths) != null)
        {
            throw new InvalidOperationException(
                "Output path must not overwrite source, replacement, or edited input files in-place.");
        }
    }

    private static string NormalizePathOrOriginal(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            if (full.Length > 3)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full;
        }
        catch
        {
            return path.Trim();
        }
    }

    private readonly record struct FileIdentity(uint VolumeSerialNumber, uint FileIndexHigh, uint FileIndexLow);

    private static FileIdentity? TryGetFileIdentity(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            using SafeFileHandle handle = CreateFileW(
                LivePhotoBox.Interop.WindowsNativePath.Extended(path),
                dwDesiredAccess: 0,
                dwShareMode: FileShareAll,
                lpSecurityAttributes: nint.Zero,
                dwCreationDisposition: OpenExisting,
                dwFlagsAndAttributes: FileFlagBackupSemantics,
                hTemplateFile: nint.Zero);

            if (handle.IsInvalid)
                return null;

            if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION info))
                return null;

            if (info.dwVolumeSerialNumber == 0 && info.nFileIndexHigh == 0 && info.nFileIndexLow == 0)
                return null;

            return new FileIdentity(info.dwVolumeSerialNumber, info.nFileIndexHigh, info.nFileIndexLow);
        }
        catch
        {
            return null;
        }
    }
}
