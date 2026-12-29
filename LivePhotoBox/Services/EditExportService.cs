using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services.Editor;

namespace LivePhotoBox.Services;

public interface IEditExportProgressNotifier
{
    void NotifyBegin(string progressText, string? progressPrefix = null);
    void NotifyProgress(int completed, int total);
    void NotifyComplete(string completionText, string? outputDir);
    void NotifyFailure(string failureText, string errorMessage, string? outputDir = null);
    void NotifyWarning(string message, string? outputDir);
    void NotifyGuardError(string errorText);
    void NotifyFinalize();
}

/// <summary>
/// 编辑页导出服务统一门面，将具体导出管线委托给 4 个职责单一的子服务：
/// - <see cref="Frames"/>（<see cref="EditFrameExportService"/>）：单帧 / 封面与批量帧导出；
/// - <see cref="Video"/>（<see cref="EditVideoExportService"/>）：独立 MP4 / MOV 视频导出（含隐私与元数据同步）；
/// - <see cref="Gif"/>（<see cref="EditGifExportService"/>）：保留帧时长与均匀采样 GIF 动画编码；
/// - <see cref="Assets"/>（<see cref="EditAssetExportService"/>）：封面与动态视频素材包组合导出及原流复制。
/// </summary>
public sealed partial class EditExportService : IDisposable
{
    private readonly ExportCancellationCoordinator _cancellation = new();
    private bool _disposed;

    public EditFrameExportService Frames { get; }
    public EditVideoExportService Video { get; }
    public EditGifExportService Gif { get; }
    public EditAssetExportService Assets { get; }

    public EditExportService()
        : this(null)
    {
    }

    public EditExportService(IEditorDialogService? dialogs = null)
    {
        IEditorDialogService effectiveDialogs = dialogs ?? AvaloniaEditorDialogService.Instance;
        Frames = new EditFrameExportService(effectiveDialogs, _cancellation);
        Video = new EditVideoExportService(_cancellation);
        Gif = new EditGifExportService(effectiveDialogs, _cancellation);
        Assets = new EditAssetExportService(Frames, Video, _cancellation);
    }

    internal sealed record FrameSliceSelection(
        TimelineProjection Projection,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> Slices,
        int[] Indices);

    public sealed record GifExportOptions(
        uint MaxDimension = 720,
        bool PreserveFrameDurations = true,
        int TargetFps = 12,
        bool LoopForever = true,
        bool Dither = true);

    internal enum BatchExportFrameScope
    {
        ActiveEditedFrames = 0,
        SelectedFramesOnly = 1,
        AllRawFrames = 2
    }

    public Task ExportCurrentFrameAsync(
        EditDocument? doc,
        EditDraftState draft,
        TimelineFrame? frame,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        CancellationToken cancellationToken = default,
        TimelinePositionMapping? positionMapping = null) =>
        Frames.ExportCurrentFrameAsync(
            doc,
            draft,
            frame,
            playableVideoPath,
            progress,
            explicitTargetPath,
            cancellationToken,
            positionMapping);

    public Task ExportAllFramesAsync(
        EditDocument? doc,
        EditDraftState draft,
        IReadOnlyList<TimelineFrame> frames,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitExportDir = null,
        string explicitFormatExt = ".jpg",
        CancellationToken cancellationToken = default,
        IReadOnlySet<int>? selectedFrameIndices = null) =>
        Frames.ExportAllFramesAsync(
            doc,
            draft,
            frames,
            playableVideoPath,
            progress,
            explicitExportDir,
            explicitFormatExt,
            cancellationToken,
            selectedFrameIndices);

    internal Task ExportBatchFramesAsync(
        EditDocument? doc,
        EditDraftState draft,
        IReadOnlyList<TimelineFrame> frames,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        IReadOnlySet<int>? selectedFrameIndices,
        FrameSliceSelection? selection,
        string? explicitExportDir = null,
        string explicitFormatExt = ".jpg",
        CancellationToken cancellationToken = default,
        BatchExportFrameScope? explicitScope = null) =>
        Frames.ExportBatchFramesAsync(
            doc,
            draft,
            frames,
            playableVideoPath,
            progress,
            selectedFrameIndices,
            selection,
            explicitExportDir,
            explicitFormatExt,
            cancellationToken,
            explicitScope);

    public Task ExportVideoAsync(
        EditDocument? doc,
        EditDraftState draft,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        CancellationToken cancellationToken = default) =>
        Video.ExportVideoAsync(
            doc,
            draft,
            playableVideoPath,
            progress,
            explicitTargetPath,
            cancellationToken);

    public Task ExportGifAsync(
        EditDocument? doc,
        EditDraftState draft,
        IReadOnlyList<TimelineFrame> frames,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        GifExportOptions? explicitOptions = null,
        CancellationToken cancellationToken = default) =>
        Gif.ExportGifAsync(
            doc,
            draft,
            frames,
            playableVideoPath,
            progress,
            explicitTargetPath,
            explicitOptions,
            cancellationToken);

    public void CancelCurrentExport() => _cancellation.CancelCurrent();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cancellation.Dispose();
    }

    // ══════════════════════════════════════════════════════════════
    //  Shared export infrastructure primitives used by sub-services
    // ══════════════════════════════════════════════════════════════

    internal static string? ResolveExportCamera(EditDocument doc, EditDraftState draft)
    {
        if (PhotoMetadata.IsCameraStripped(draft, doc.Metadata.Photo) || !InsightsUpload.IsDetailedEnabled)
            return null;
        string? make = null;
        string? model = null;
        doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraMake, out make);
        doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraModel, out model);
        return LocalInsights.NormalizeCameraModel(make, model);
    }

    internal static void RecordExportFailure(
        string operation,
        Exception error,
        string? source = null,
        string? camera = null,
        long durationMs = 0)
    {
        bool cancelled = error is OperationCanceledException;
        LocalInsights.RecordItem(new(operation, null, null, 0, cancelled ? 0 : 1, cancelled ? 1 : 0,
            cancelled ? null : LocalInsights.Describe(error, operation),
            Source: source, Camera: camera, DurationMs: durationMs));
    }

    internal static bool HasConflictingSourcePath(
        string targetPath,
        EditDocument? doc,
        EditDraftState draft,
        string? playableVideoPath) =>
        SourceFileOverwriteGuard.FindConflictingSourcePath(targetPath, doc, draft, playableVideoPath) != null;

    internal static MediaWorkspace CreateExportWorkspace(CancellationToken token)
    {
        var attempt = MediaWorkspace.TryCreate(token);
        if (attempt.Failure is { } failure)
            throw failure;
        return attempt.Workspace ?? throw new IOException("Cannot create temporary export workspace.");
    }

    internal static async Task PublishCopySafeAsync(
        string sourcePath,
        string targetPath,
        MediaArtifactKind kind,
        bool overwrite,
        CancellationToken token)
    {
        long len = new FileInfo(sourcePath).Length;
        var attempt = await WindowsOutputArtifactPublisher.TryPublishCopyAsync(
            new MediaArtifact { Path = sourcePath, Kind = kind, ByteLength = len },
            targetPath,
            overwrite,
            token).ConfigureAwait(false);
        if (attempt.Failure != null)
            throw attempt.Failure;
    }

    internal static Task<NativeMediaService.ExtractVideoFrameAttempt> ExtractVideoFrameAsync(
        string inputVideoPath,
        string outputImagePath,
        ImageContainer targetContainer,
        long targetPtsUs,
        int targetFrameIndex,
        string? metadataSourceImagePath,
        uint maxDimension,
        int quality,
        CancellationToken token) =>
        NativeMediaService.TryExtractVideoFrameAsync(
            inputVideoPath,
            outputImagePath,
            targetContainer,
            targetPtsUs: targetPtsUs,
            targetFrameIndex: targetFrameIndex,
            metadataSourceImagePath: metadataSourceImagePath,
            maxDimension: maxDimension,
            quality: quality,
            token: token);

    internal static async Task<WindowsOwnedTemporaryArtifact> PrepareOriginalPhotoSourceAsync(
        string primaryPath,
        CancellationToken token)
    {
        var orig = await EditTimingService.TryReadOriginalPhotoBytesAsync(primaryPath, token)
            .ConfigureAwait(false);
        if (orig.Failure != null)
            throw orig.Failure;
        if (orig.Bytes is not { Length: > 0 })
            throw new InvalidDataException("Original image bytes are unavailable.");
        return await ExportSourcePreparation.PrepareOriginalBytesAsync(orig.Bytes, token)
            .ConfigureAwait(false);
    }

    internal static string GetUniqueFolderPath(string parentDir, string baseName)
    {
        string candidate = Path.Combine(parentDir, baseName);
        if (!Directory.Exists(candidate))
            return candidate;
        for (int i = 2; i < 999; i++)
        {
            candidate = Path.Combine(parentDir, $"{baseName} ({i})");
            if (!Directory.Exists(candidate))
                return candidate;
        }
        return Path.Combine(parentDir, $"{baseName} ({Guid.NewGuid():N})");
    }
}
