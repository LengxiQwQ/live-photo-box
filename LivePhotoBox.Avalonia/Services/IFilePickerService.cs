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

namespace LivePhotoBox.Avalonia.Services;

public interface IFilePickerService
{
    Task<string?> PickFolderAsync(string? title = null);
    Task<string?> PickFileAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null);
    Task<IReadOnlyList<string>> PickFilesAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null);
    Task<string?> SaveFileAsync(string suggestedFileName, string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null);
    Task<bool> ExportFileCopyAsync(string sourcePath, string suggestedFileName);
    void OpenFolderInExplorer(string folderPath);
    void RevealFileInExplorer(string filePath);
    Task<bool> OpenFileAsync(string filePath);
    Task<bool> OpenUriAsync(string uri);
}

public sealed class AvaloniaFilePickerService : IFilePickerService
{
    public static AvaloniaFilePickerService Instance { get; } = new();

    private Window? _hostWindow;

    public void AttachHostWindow(Window window) => _hostWindow = window;

    public async Task<string?> PickFolderAsync(string? title = null)
    {
        var storage = _hostWindow?.StorageProvider;
        if (storage == null) return null;

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            Title = title ?? ResourceService.GetString("History_SelectFolder.Text")
        });

        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickFileAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null)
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
    }

    public async Task<IReadOnlyList<string>> PickFilesAsync(string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null)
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
    }

    public async Task<string?> SaveFileAsync(string suggestedFileName, string? title = null, IReadOnlyList<FilePickerFileType>? fileTypes = null)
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
    }

    public async Task<bool> ExportFileCopyAsync(string sourcePath, string suggestedFileName)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return false;

        string? destPath = await SaveFileAsync(suggestedFileName);
        if (string.IsNullOrWhiteSpace(destPath))
            return false;

        try
        {
            string fullSrc = Path.GetFullPath(sourcePath);
            string fullDst = Path.GetFullPath(destPath);
            if (string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
                return true;

            await Task.Run(() => File.Copy(fullSrc, fullDst, overwrite: true));
            return true;
        }
        catch (Exception ex)
        {
            LogService.Warn($"ExportFileCopy failed: {ex.Message}", source: LogSource.UI);
            return false;
        }
    }

    public void OpenFolderInExplorer(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        try
        {
            Directory.CreateDirectory(folderPath);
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

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri,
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
