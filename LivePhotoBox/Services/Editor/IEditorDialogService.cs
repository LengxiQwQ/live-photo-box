using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services.Editor;

public sealed record EditorGifExportOptions(
    uint MaxDimension = 720,
    bool PreserveFrameDurations = true,
    int TargetFps = 12,
    bool LoopForever = true,
    bool Dither = true);

public enum EditorBatchFrameExportScope
{
    ActiveEditedFrames = 0,
    AllRawFrames = 1,
    SelectedFrames = 2
}

public sealed record EditorBatchFrameExportRequest(
    string ParentDirectory,
    string OutputSubfolderName,
    string FormatExtension,
    EditorBatchFrameExportScope Scope,
    bool IncludeMetadata = true);

public sealed record EditorCandidateOption(
    string DisplayName,
    string Detail,
    int Index);

public interface IEditorDialogService
{
    Task<EditorGifExportOptions?> ShowExportGifDialogAsync(
        bool isImageSequence,
        int frameCount,
        long durationUs,
        CancellationToken ct = default,
        bool? supportsPreserveFrameDurations = null);

    Task<EditorBatchFrameExportRequest?> ShowExportAllFramesDialogAsync(
        string defaultFolderName,
        string defaultParentDir,
        int totalFrames,
        int activeFrames = 0,
        int selectedFrames = 0,
        bool hasEdits = false,
        bool hasSelection = false,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>?> ShowFrameInsertionOrderDialogAsync(
        IReadOnlyList<string> paths,
        CancellationToken ct = default);

    Task<int?> ShowCandidatePickerDialogAsync(
        IReadOnlyList<EditorCandidateOption> candidates,
        CancellationToken ct = default);

    Task<bool> ConfirmDiscardUnsavedDraftAsync(
        int pendingChangeCount,
        CancellationToken ct = default);

    Task<bool> ConfirmResetTimelineAsync(
        CancellationToken ct = default);

    Task<long?> ShowInsertDurationDialogAsync(
        long defaultDurationUs,
        long minDurationUs,
        long maxDurationUs,
        string? title = null,
        string? description = null,
        CancellationToken ct = default);
}
