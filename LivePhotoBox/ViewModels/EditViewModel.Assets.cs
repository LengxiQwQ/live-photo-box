using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

/// <summary>
/// 导出状态与命令转发分片（逻辑位于 <see cref="Editor.EditOutputAndExportViewModel"/>）。
/// </summary>
public sealed partial class EditViewModel
{
    public bool CanExportCurrentFrame => Output.CanExportCurrentFrame;
    public bool CanExportMultiFrame => Output.CanExportMultiFrame;

    public bool IsExporting => Output.IsExporting;
    public string? LastExportError => Output.LastExportError;
    public bool IsExportInProgress => Output.IsExportInProgress;

    public IAsyncRelayCommand ExportCurrentFrameCommand => Output.ExportCurrentFrameCommand;
    public IAsyncRelayCommand ExportAllFramesCommand => Output.ExportAllFramesCommand;

    public Task<EditSaveResult?> SaveCopyToPathAsync(string outputPath, bool overwriteExisting = false, CancellationToken ct = default) =>
        Output.SaveCopyToPathAsync(outputPath, overwriteExisting, ct);
    public Task ExportCurrentFrameToPathAsync(string targetPath, CancellationToken ct = default) =>
        Output.ExportCurrentFrameToPathAsync(targetPath, ct);
    public Task ExportVideoToPathAsync(string targetPath, CancellationToken ct = default) =>
        Output.ExportVideoToPathAsync(targetPath, ct);
}
