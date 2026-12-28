using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Services;

public interface IFilePickerService
{
    Task<string?> PickFolderAsync(string? title = null);
    Task<string?> PickFileAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null);
    Task<IReadOnlyList<string>> PickFilesAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null);
    Task<string?> SaveFileAsync(string suggestedFileName, string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null);
    void OpenFolderInExplorer(string folderPath);
    void RevealFileInExplorer(string filePath);
    Task<bool> OpenFileAsync(string filePath);
    Task<bool> OpenUriAsync(string uri);
}

internal enum FileCopyExportResult
{
    Saved,
    Cancelled,
    Failed
}

public sealed class FilePickerService : IFilePickerService
{
    public static FilePickerService Instance { get; } = new();

    private Window? _hostWindow;

    public void AttachHostWindow(Window window) => _hostWindow = window;

    public Task<string?> PickFolderAsync(string? title = null) =>
        UiDispatcher.Instance.InvokeAsync(async () =>
        {
            var storage = _hostWindow?.StorageProvider;
            if (storage == null) return null;

            var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                AllowMultiple = false,
                Title = title ?? ResourceService.GetString("History_SelectFolder.Text")
            });

            return folders.FirstOrDefault()?.TryGetLocalPath();
        });

    public Task<string?> PickFileAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null) =>
        UiDispatcher.Instance.InvokeAsync(async () =>
        {
            var storage = _hostWindow?.StorageProvider;
            if (storage == null) return null;

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                Title = title ?? "Select File",
                FileTypeFilter = fileTypes
            });

            return files.FirstOrDefault()?.TryGetLocalPath();
        });

    public Task<IReadOnlyList<string>> PickFilesAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null) =>
        UiDispatcher.Instance.InvokeAsync<IReadOnlyList<string>>(async () =>
        {
            var storage = _hostWindow?.StorageProvider;
            if (storage == null) return Array.Empty<string>();

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = true,
                Title = title ?? ResourceService.GetString("SplitPage_AddFilesBtn_Text.Text"),
                FileTypeFilter = fileTypes
            });

            return files
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Cast<string>()
                .ToArray();
        });

    public Task<string?> SaveFileAsync(string suggestedFileName, string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null) =>
        UiDispatcher.Instance.InvokeAsync(async () =>
        {
            var storage = _hostWindow?.StorageProvider;
            if (storage == null) return null;

            string ext = Path.GetExtension(suggestedFileName);
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = suggestedFileName,
                DefaultExtension = string.IsNullOrEmpty(ext) ? null : ext.TrimStart('.'),
                Title = title ?? suggestedFileName,
                FileTypeChoices = fileTypes
            });

            return file?.TryGetLocalPath();
        });

    internal async Task<FileCopyExportResult> ExportFileCopyAsync(string sourcePath, string suggestedFileName)
    {
        try
        {
            if (!File.Exists(sourcePath))
                return FileCopyExportResult.Failed;

            string? destPath = await UiDispatcher.Instance.InvokeAsync<string?>(async () =>
            {
                if (_hostWindow?.StorageProvider is not { } storage || !storage.CanSave)
                    return null;

                var destination = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = suggestedFileName,
                    SuggestedFileName = suggestedFileName,
                    DefaultExtension = Path.GetExtension(suggestedFileName).TrimStart('.')
                });
                return destination == null ? string.Empty : (destination.TryGetLocalPath() ?? null);
            });

            if (destPath == null)
                return FileCopyExportResult.Failed;
            if (destPath.Length == 0)
                return FileCopyExportResult.Cancelled;

            string fullSrc = Path.GetFullPath(sourcePath);
            string fullDst = Path.GetFullPath(destPath);
            if (string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
                return FileCopyExportResult.Failed;

            await CopyFileForExportAsync(fullSrc, fullDst);
            return FileCopyExportResult.Saved;
        }
        catch (Exception ex)
        {
            LogService.Warn($"ExportFileCopy failed: {ex.Message}", source: LogSource.UI);
            return FileCopyExportResult.Failed;
        }
    }

    private static async Task CopyFileForExportAsync(string sourcePath, string destPath)
    {
        string stagePath = Path.Combine(Path.GetDirectoryName(destPath)!, $".lpb-export-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920, useAsync: true))
            await using (var stage = new FileStream(stagePath, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, bufferSize: 81920, useAsync: true))
            {
                await source.CopyToAsync(stage).ConfigureAwait(false);
            }

            File.Move(stagePath, destPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(stagePath))
            {
                try { File.Delete(stagePath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogService.Warn($"Could not remove staged log export: {ex.Message}", source: LogSource.UI);
                }
            }
        }
    }

    public void OpenFolderInExplorer(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{folderPath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            LogService.Warn($"OpenFolderInExplorer failed: {ex.Message}", source: LogSource.UI);
        }
    }

    public void RevealFileInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            if (File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true
                });
            }
            else if (Path.GetDirectoryName(filePath) is { } dir && Directory.Exists(dir))
            {
                OpenFolderInExplorer(dir);
            }
        }
        catch (Exception ex)
        {
            LogService.Warn($"RevealFileInExplorer failed: {ex.Message}", source: LogSource.UI);
        }
    }

    public Task<bool> OpenFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return Task.FromResult(false);

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            LogService.Warn($"OpenFileAsync failed: {ex.Message}", source: LogSource.UI);
            return Task.FromResult(false);
        }
    }

    public Task<bool> OpenUriAsync(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return Task.FromResult(false);

        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed) ||
            parsed.Scheme is not ("https" or "http" or "ms-windows-store" or "mailto"))
        {
            LogService.Warn($"Blocked unsupported URI scheme: {uri}", source: LogSource.UI);
            return Task.FromResult(false);
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = parsed.AbsoluteUri,
                UseShellExecute = true
            });
            return Task.FromResult(true);
        }
        catch (Exception ex)
        {
            LogService.Warn($"OpenUriAsync failed ({uri}): {ex.Message}", source: LogSource.UI);
            return Task.FromResult(false);
        }
    }
}
