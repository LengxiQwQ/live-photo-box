using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Models;
using LivePhotoBox.Services.Editor;

namespace LivePhotoBox.Services;

public sealed partial class EditExportService
{
    internal Task ExportCoverSnapshotAsync(
        EditDocument doc,
        EditDraftState draft,
        TimelineFrame? frame,
        string? video,
        string path,
        CancellationToken cancellationToken = default) =>
        Assets.ExportCoverSnapshotAsync(doc, draft, frame, video, path, cancellationToken);

    public Task<string> ExportAssetsAsync(
        EditDocument doc,
        EditDraftState draft,
        TimelineFrame? coverFrame,
        string? selectedImage,
        string? video,
        string parent,
        CancellationToken token = default) =>
        Assets.ExportAssetsAsync(doc, draft, coverFrame, selectedImage, video, parent, token);

    public static Task CopyOriginalAsync(string source, string target, CancellationToken token) =>
        EditAssetExportService.CopyOriginalAsync(source, target, token);
}
