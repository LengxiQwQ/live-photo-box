using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using FluentAvalonia.UI.Controls;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Helpers;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.ViewModels;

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
/// 零旧壳依赖的编辑页导出服务：
/// - 单帧导出：静态图走 Neutral/ImageFormatService；视频帧直接走 LivePhotoBox.Native 原画质单帧提取；
/// - 全部帧导出：FAContentDialog 配置目录/文件夹名/格式/EXIF 后按帧提取并输出（绝不覆写原文件）；
/// - 导出视频：支持 MP4 (H.264) / MOV (H.265) 经 Native VideoConverter 转换并安全落盘；
/// - 导出 GIF：展示 Rebuilt 友好说明。
/// </summary>
public sealed partial class EditExportService : IDisposable
{
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    private static string? ResolveExportCamera(EditDocument doc, EditDraftState draft)
    {
        if (draft.StripCameraModel || !InsightsUpload.IsDetailedEnabled) return null;
        string? make = null;
        string? model = null;
        doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraMake, out make);
        doc.Metadata.Photo?.Fields.TryGetValue(PhotoField.CameraModel, out model);
        return LocalInsights.NormalizeCameraModel(make, model);
    }

    private static void RecordExportFailure(string operation, Exception error, string? source = null, string? camera = null, long durationMs = 0)
    {
        bool cancelled = error is OperationCanceledException;
        LocalInsights.RecordItem(new(operation, null, null, 0, cancelled ? 0 : 1, cancelled ? 1 : 0,
            cancelled ? null : LocalInsights.Describe(error, operation),
            Source: source, Camera: camera, DurationMs: durationMs));
    }

    public async Task ExportCurrentFrameAsync(
        EditDocument? doc,
        EditDraftState draft,
        TimelineFrame? frame,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        CancellationToken cancellationToken = default,
        TimelinePositionMapping? positionMapping = null)
    {
        if (doc == null)
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNotLivePhoto"));
            return;
        }

        string? primaryPath = doc.PrimaryPath;
        bool isVideoDoc = doc.MediaKind == EditMediaKind.Video;
        string baseName = Path.GetFileNameWithoutExtension(primaryPath ?? "photo");

        string suggestedName;
        if (frame == null || frame.IsStillPhoto)
            suggestedName = baseName;
        else if (frame.IsOriginalPhoto)
            suggestedName = $"{baseName}_original";
        else
            suggestedName = $"{baseName}_frame{frame.FrameIndex + 1}";

        string? targetPath = explicitTargetPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = await FilePickerService.Instance.SaveFileAsync(
                suggestedName + ".jpg",
                ResourceService.GetString("EditPage_ExportFrame.Text"),
                [
                    new FilePickerFileType("JPEG Image") { Patterns = ["*.jpg", "*.jpeg"] },
                    new FilePickerFileType("HEIC Image") { Patterns = ["*.heic"] }
                ]);
        }

        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        // Guard against overwriting any source, replacement, externally edited, or inserted input file (including hard links)
        if (SourceFileOverwriteGuard.FindConflictingSourcePath(targetPath, doc, draft, playableVideoPath) != null)
        {
            progress.NotifyGuardError("Cannot overwrite original or replacement source file.");
            return;
        }

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportFrame");
        if (lease == null) return;
        using var stopping = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, work.Token)
            : null;
        cancellationToken = stopping?.Token ?? work.Token;

        using var insights = LocalInsights.Begin("ExportFrame", selection: "Explicit");
        var sw = Stopwatch.StartNew();
        string source = doc.SourceProtocol.ToString();
        string? camera = ResolveExportCamera(doc, draft);
        progress.NotifyBegin(ResourceService.GetString("EditPage_ExportCurrentFrameInProgress"));
        string? outputDir = Path.GetDirectoryName(targetPath);

        try
        {
            string targetExt = Path.GetExtension(targetPath);
            if (string.IsNullOrWhiteSpace(targetExt))
                targetExt = ".jpg";
            ImageContainer targetContainer = targetExt.Equals(".heic", StringComparison.OrdinalIgnoreCase)
                ? ImageContainer.Heic
                : ImageContainer.Jpeg;

            // Case 0: External image or external video clip at playhead
            if (positionMapping?.Clip.DisplayImagePath is { Length: > 0 } frameImagePath)
            {
                await ExportStaticImageWithDraftTransformsAsync(frameImagePath, targetPath, doc, draft, cancellationToken);
            }
            else if (positionMapping is { Clip.Kind: TimelineClipKind.ExternalVideo } extVidMap &&
                     !string.IsNullOrWhiteSpace(extVidMap.Clip.AssetPath) && File.Exists(extVidMap.Clip.AssetPath))
            {
                string? metadataSource = !isVideoDoc && File.Exists(primaryPath!) ? primaryPath : null;
                using var workspace = MediaWorkspace.TryCreate(cancellationToken).Workspace
                    ?? throw new IOException("Cannot create temporary export workspace.");
                string stagedPath = workspace.AllocateFilePath("native-ext-frame", targetExt);

                var attempt = await NativeMediaService.TryExtractVideoFrameAsync(
                    extVidMap.Clip.AssetPath,
                    stagedPath,
                    targetContainer,
                    targetPtsUs: Math.Max(0L, extVidMap.SourceUs),
                    targetFrameIndex: -1,
                    metadataSourceImagePath: metadataSource,
                    maxDimension: 0,
                    quality: 95,
                    token: cancellationToken).ConfigureAwait(false);

                if (!attempt.Succeeded)
                    throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "External video frame extraction failed.");

                string publishSource = await ApplyDraftImageEditsIfNeededAsync(stagedPath, doc, draft, workspace, cancellationToken).ConfigureAwait(false);
                await PublishCopySafeAsync(publishSource, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, cancellationToken);
            }
            // Case 1: Externally edited frame override
            else if (positionMapping != null && frame != null &&
                draft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out string? extFramePath) &&
                !string.IsNullOrWhiteSpace(extFramePath) && File.Exists(extFramePath))
            {
                await ExportStaticImageWithDraftTransformsAsync(extFramePath, targetPath, doc, draft, cancellationToken);
            }
            // Case 2: Replaced cover image override
            else if (positionMapping == null && frame == null &&
                !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath) && File.Exists(draft.ReplacedCoverPath))
            {
                await ExportStaticImageWithDraftTransformsAsync(draft.ReplacedCoverPath, targetPath, doc, draft, cancellationToken);
            }
            // Case 3: OPPO Original still photo
            else if (positionMapping == null && frame is { IsOriginalPhoto: true } && !draft.SelectedCoverFrameIndex.HasValue && !string.IsNullOrWhiteSpace(primaryPath) && File.Exists(primaryPath))
            {
                var orig = await EditTimingService.TryReadOriginalPhotoBytesAsync(primaryPath, cancellationToken);
                if (orig.Failure != null)
                    throw orig.Failure;
                if (orig.Bytes is not { Length: > 0 })
                    throw new InvalidDataException("Original image bytes are unavailable.");
                using var prepared = await ExportSourcePreparation.PrepareOriginalBytesAsync(orig.Bytes, cancellationToken);
                await ExportStaticImageWithDraftTransformsAsync(prepared.Path, targetPath, doc, draft, cancellationToken);
            }
            // Case 4: Source still frame (unchanged cover on photo/live photo)
            else if (positionMapping == null && !isVideoDoc && frame == null)
            {
                await ExportStaticImageWithDraftTransformsAsync(primaryPath!, targetPath, doc, draft, cancellationToken);
            }
            // Case 5: Video frame -> Native full-resolution single-frame extraction (Layer 3 exact fidelity + draft transforms)
            else
            {
                if (string.IsNullOrWhiteSpace(playableVideoPath) || !File.Exists(playableVideoPath))
                    throw new FileNotFoundException("Playable motion video source was not found.");

                string? metadataSource = !isVideoDoc && File.Exists(primaryPath!) ? primaryPath : null;
                long ptsUs = frame?.TimestampUs ?? 0L;
                int frameIdx = frame?.FrameIndex ?? 0;

                using var workspace = MediaWorkspace.TryCreate(cancellationToken).Workspace
                    ?? throw new IOException("Cannot create temporary export workspace.");
                string stagedPath = workspace.AllocateFilePath("native-frame", targetExt);

                var attempt = await NativeMediaService.TryExtractVideoFrameAsync(
                    playableVideoPath,
                    stagedPath,
                    targetContainer,
                    targetPtsUs: ptsUs,
                    targetFrameIndex: frameIdx,
                    metadataSourceImagePath: metadataSource,
                    maxDimension: 0,
                    quality: 95,
                    token: cancellationToken).ConfigureAwait(false);

                if (!attempt.Succeeded)
                    throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Native frame extraction failed.");

                string publishSource = await ApplyDraftImageEditsIfNeededAsync(stagedPath, doc, draft, workspace, cancellationToken).ConfigureAwait(false);
                await PublishCopySafeAsync(publishSource, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, cancellationToken);
            }

            sw.Stop();
            LocalInsights.RecordItem(new("ExportFrame", null, null, 0, 0, 0,
                Source: source, Images: 1, Camera: camera,
                ActualFormat: LocalInsights.ActualFormat([targetPath]),
                DurationMs: sw.ElapsedMilliseconds));
            LogService.FileOp($"ExportCurrentFrame -> '{targetPath}'", LogLevel.Info);
            progress.NotifyComplete(ResourceService.GetString("EditPage_ExportCurrentFrameComplete"), outputDir);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            LocalInsights.RecordItem(new("ExportFrame", null, null, 0, 0, 1,
                Source: source, Camera: camera, DurationMs: sw.ElapsedMilliseconds));
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportCurrentFrameFailed"), "Operation cancelled", outputDir);
        }
        catch (Exception ex)
        {
            sw.Stop();
            RecordExportFailure("ExportFrame", ex, source, camera, sw.ElapsedMilliseconds);
            LogService.FileOp($"ExportCurrentFrame failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportCurrentFrameFailed"), ex.Message, outputDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    internal sealed record FrameSliceSelection(
        TimelineProjection Projection,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> Slices,
        int[] Indices);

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
        ExportBatchFramesAsync(doc, draft, frames, playableVideoPath, progress, selectedFrameIndices,
            null, explicitExportDir, explicitFormatExt, cancellationToken);

    internal async Task ExportBatchFramesAsync(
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
        BatchExportFrameScope? explicitScope = null)
    {
        bool isImageSeqOrStatic = doc != null && draft.UsesImageSequence(doc);
        playableVideoPath = draft.ReplacedVideoPath ?? (string.IsNullOrWhiteSpace(playableVideoPath) ? draft.ExternalVideoSource : playableVideoPath);
        if (doc == null || frames.Count == 0 ||
            (!isImageSeqOrStatic && (string.IsNullOrWhiteSpace(playableVideoPath) || !File.Exists(playableVideoPath))))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
            return;
        }

        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "livephoto");
        string defaultParent = Path.GetDirectoryName(doc.PrimaryPath ?? string.Empty)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        string exportDir;
        string formatExt;
        int selectedCount = selection?.Indices.Length ?? selectedFrameIndices?.Count ?? 0;
        BatchExportFrameScope scope = selection == null
            ? BatchExportFrameScope.ActiveEditedFrames
            : BatchExportFrameScope.SelectedFramesOnly;
        if (!string.IsNullOrWhiteSpace(explicitExportDir))
        {
            exportDir = explicitExportDir;
            formatExt = explicitFormatExt;
            scope = explicitScope ?? scope;
        }
        else
        {
            int originalCount = OriginalFrameImages(doc, draft).Count;
            var opts = await ShowExportAllFramesDialogAsync(baseName, defaultParent,
                originalCount > 0 ? originalCount : frames.Count, selectedCount);
            if (opts == null)
                return;

            exportDir = GetUniqueFolderPath(opts.ParentDirectory, opts.FolderName);
            formatExt = opts.FormatExtension;
            scope = opts.Scope;
        }

        List<BatchFrameExportItem> exportItems = scope == BatchExportFrameScope.SelectedFramesOnly && selection != null
            ? BuildSelectedFrameItems(selection, frames, baseName, formatExt)
            : BuildBatchExportItems(doc, frames, draft, scope, selectedFrameIndices, baseName, formatExt);
        if (scope == BatchExportFrameScope.SelectedFramesOnly &&
            (exportItems.Count == 0 || exportItems.Count != selectedCount))
        {
            progress.NotifyGuardError(LocalizationService.Instance.IsChineseUi
                ? "部分选中的帧已不可用，请重新选择后导出。"
                : "Some selected frames are no longer available. Select the frames again and retry.");
            return;
        }
        if (exportItems.Count == 0)
        {
            progress.NotifyGuardError(LocalizationService.Instance.IsChineseUi
                ? "没有可导出的帧。" : "No frames available to export.");
            return;
        }

        // Keep the resolved media source, but never apply edits to original frames.
        if (scope == BatchExportFrameScope.AllRawFrames)
            draft = EditDraftState.CreateInitial(doc);

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportFrames");
        if (lease == null) return;

        CancelCurrentExport();
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, work.Token);
        _activeCts = active;
        CancellationToken token = active.Token;

        using var insights = LocalInsights.Begin("ExportFrames", selection: "Explicit");
        string source = doc.SourceProtocol.ToString();
        string? camera = ResolveExportCamera(doc, draft);
        progress.NotifyBegin($"0/{exportItems.Count}", ResourceService.GetString("EditPage_ExportAllFramesInProgress"));

        int succeeded = 0;
        int failed = 0;
        int cancelledItems = 0;
        try
        {
            Directory.CreateDirectory(exportDir);
            ImageContainer container = formatExt.Equals(".heic", StringComparison.OrdinalIgnoreCase)
                ? ImageContainer.Heic
                : ImageContainer.Jpeg;
            string? metadataSource = doc.MediaKind != EditMediaKind.Video && File.Exists(doc.PrimaryPath)
                ? doc.PrimaryPath
                : null;

            int completed = 0;
            string? firstError = null;

            draft.ValidateAssets(doc);
            using var workspace = MediaWorkspace.TryCreate(token).Workspace
                ?? throw new IOException("Cannot create temporary export workspace.");

            using var semaphore = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
            var tasks = exportItems.Select(async (item, seqIdx) =>
            {
                await semaphore.WaitAsync(token).ConfigureAwait(false);
                var itemSw = Stopwatch.StartNew();
                try
                {
                    token.ThrowIfCancellationRequested();
                    string finalPath = PathHelper.FindAvailableFilePath(exportDir, item.FileName);

                    if (item.Kind == BatchFrameExportItemKind.StaticImage &&
                        !string.IsNullOrWhiteSpace(item.AssetPath) && File.Exists(item.AssetPath))
                    {
                        await ExportStaticImageWithDraftTransformsAsync(item.AssetPath, finalPath, doc, draft, token).ConfigureAwait(false);
                    }
                    else if (item.Kind == BatchFrameExportItemKind.ExternalVideoFrame &&
                             !string.IsNullOrWhiteSpace(item.AssetPath) && File.Exists(item.AssetPath))
                    {
                        string staged = workspace.AllocateFilePath($"extf{seqIdx}", formatExt);
                        var attempt = await NativeMediaService.TryExtractVideoFrameAsync(
                            item.AssetPath,
                            staged,
                            container,
                            targetPtsUs: item.TargetPtsUs,
                            targetFrameIndex: item.TargetFrameIndex,
                            metadataSourceImagePath: metadataSource,
                            maxDimension: 0,
                            quality: 90,
                            token: token).ConfigureAwait(false);

                        if (!attempt.Succeeded)
                            throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "External frame extract failed.");

                        string publishSource = await ApplyDraftImageEditsIfNeededAsync(staged, doc, draft, workspace, token).ConfigureAwait(false);
                        await PublishCopySafeAsync(publishSource, finalPath, MediaArtifactKind.PrimaryImage, overwrite: false, token).ConfigureAwait(false);
                    }
                    else if (item.SourceFrame is { } frame)
                    {
                        if (draft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out string? editedPath) &&
                            !string.IsNullOrWhiteSpace(editedPath) && File.Exists(editedPath))
                        {
                            await ExportStaticImageWithDraftTransformsAsync(editedPath, finalPath, doc, draft, token).ConfigureAwait(false);
                        }
                        else
                        {
                            if (string.IsNullOrWhiteSpace(playableVideoPath))
                                throw new FileNotFoundException("Playable motion video source was not found.");
                            string staged = workspace.AllocateFilePath($"f{seqIdx}_{frame.FrameIndex}", formatExt);
                            var attempt = await NativeMediaService.TryExtractVideoFrameAsync(
                                playableVideoPath,
                                staged,
                                container,
                                targetPtsUs: frame.TimestampUs,
                                targetFrameIndex: frame.FrameIndex,
                                metadataSourceImagePath: metadataSource,
                                maxDimension: 0,
                                quality: 90,
                                token: token).ConfigureAwait(false);

                            if (!attempt.Succeeded)
                                throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Frame extract failed.");

                            string publishSource = await ApplyDraftImageEditsIfNeededAsync(staged, doc, draft, workspace, token).ConfigureAwait(false);
                            await PublishCopySafeAsync(publishSource, finalPath, MediaArtifactKind.PrimaryImage, overwrite: false, token).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        throw new FileNotFoundException("Frame source was not found.", item.AssetPath);
                    }

                    itemSw.Stop();
                    LocalInsights.RecordItem(new("ExportFrames", null, null, 0, 0, 0,
                        Source: source, Images: 1, Camera: camera,
                        ActualFormat: LocalInsights.ActualFormat([finalPath]),
                        DurationMs: itemSw.ElapsedMilliseconds));
                    Interlocked.Increment(ref succeeded);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref cancelledItems);
                    throw;
                }
                catch (Exception ex)
                {
                    itemSw.Stop();
                    RecordExportFailure("ExportFrames", ex, source, camera, itemSw.ElapsedMilliseconds);
                    Interlocked.Increment(ref failed);
                    Interlocked.CompareExchange(ref firstError, ex.Message, null);
                }
                finally
                {
                    int done = Interlocked.Increment(ref completed);
                    progress.NotifyProgress(done, exportItems.Count);
                    semaphore.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks).ConfigureAwait(false);

            if (succeeded < exportItems.Count)
            {
                progress.NotifyFailure(
                    ResourceService.GetString("EditPage_ExportAllFramesFailed"),
                    firstError ?? $"Exported {succeeded}/{exportItems.Count} frames.",
                    exportDir);
            }
            else
            {
                progress.NotifyComplete(ResourceService.Format("EditPage_ExportAllFramesComplete", succeeded), exportDir);
            }
        }
        catch (OperationCanceledException)
        {
            int remaining = Math.Max(0, exportItems.Count - succeeded - failed);
            int cancelledCount = remaining > 0 ? Math.Max(1, Math.Min(cancelledItems, remaining)) : 1;
            int unstartedCount = Math.Max(0, remaining - cancelledCount);
            for (int c = 0; c < cancelledCount; c++)
                LocalInsights.RecordItem(new("ExportFrames", null, null, 0, 0, 1, Source: source, Camera: camera));
            for (int u = 0; u < unstartedCount; u++)
                LocalInsights.RecordItem(new("ExportFrames", null, null, 0, 0, 0, Source: source, Camera: camera, Unstarted: 1));
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportAllFramesFailed"), "Operation cancelled", exportDir);
        }
        catch (Exception ex)
        {
            RecordExportFailure("ExportFrames", ex, source, camera);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportAllFramesFailed"), ex.Message, exportDir);
        }
        finally
        {
            if (ReferenceEquals(_activeCts, active))
                _activeCts = null;
            progress.NotifyFinalize();
        }
    }

    public async Task ExportVideoAsync(
        EditDocument? doc,
        EditDraftState draft,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        CancellationToken cancellationToken = default)
    {
        bool isPureImageSeq = doc != null && draft.UsesImageSequence(doc);
        playableVideoPath = draft.ReplacedVideoPath ?? (string.IsNullOrWhiteSpace(playableVideoPath) ? draft.ExternalVideoSource : playableVideoPath);
        if (doc == null || (!isPureImageSeq && (string.IsNullOrWhiteSpace(playableVideoPath) || !File.Exists(playableVideoPath))))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
            return;
        }

        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "video");
        string? targetPath = explicitTargetPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = await FilePickerService.Instance.SaveFileAsync(
                baseName + ".mp4",
                ResourceService.GetString("EditPage_ExportVideo.Text"),
                [
                    new FilePickerFileType("MP4 (H.264 + AAC)") { Patterns = ["*.mp4"] },
                    new FilePickerFileType("MOV (H.265 QuickTime + AAC)") { Patterns = ["*.mov"] }
                ]);
        }

        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        if (SourceFileOverwriteGuard.FindConflictingSourcePath(targetPath, doc, draft, playableVideoPath) != null)
        {
            progress.NotifyGuardError("Cannot overwrite original or replacement source file.");
            return;
        }

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportVideo");
        if (lease == null) return;
        using var stopping = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, work.Token)
            : null;
        cancellationToken = stopping?.Token ?? work.Token;

        using var insights = LocalInsights.Begin("ExportVideo", selection: "Explicit");
        var sw = Stopwatch.StartNew();
        string source = doc.SourceProtocol.ToString();
        string? camera = ResolveExportCamera(doc, draft);
        progress.NotifyBegin(ResourceService.GetString("EditPage_ExportVideoInProgress"));
        string? outputDir = Path.GetDirectoryName(targetPath);

        try
        {
            bool isMp4 = Path.GetExtension(targetPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
            VideoContainer targetContainer = isMp4 ? VideoContainer.Mp4 : VideoContainer.Mov;
            VideoCodec targetCodec = isMp4 ? VideoCodec.H264 : VideoCodec.Hevc;
            bool remuxUsed = false;
            bool reencoded = false;
            bool hdrDegraded = false;
            string? selectedEncoder = null;
            bool hwFallback = false;
            string? fallbackReason = null;

            draft.ValidateAssets(doc);
            var workspaceAttempt = MediaWorkspace.TryCreate(cancellationToken);
            if (workspaceAttempt.Failure is { } wsFail)
                throw wsFail;
            using var conversionWorkspace = workspaceAttempt.Workspace!;

            var eval = draft.Evaluate(doc);
            if (isPureImageSeq)
            {
                IReadOnlyList<TimelineVideoClip> seqClips = draft.VideoClips.Count > 0
                    ? draft.VideoClips
                    : doc.SequenceImagePaths
                        .Select(p => TimelineVideoClip.CreateExternalImage(p, doc.ImageFrameDurationUs))
                        .ToArray();
                var seqItems = seqClips
                    .Where(c => !string.IsNullOrWhiteSpace(c.DisplayImagePath) && File.Exists(c.DisplayImagePath))
                    .Select(c => new NativeMediaService.ImageSequenceFrameItem(Path.GetFullPath(c.DisplayImagePath!), Math.Max(TimelineVideoClip.MinPictureUs, c.DurationUs)))
                    .ToList();
                if (seqItems.Count == 0)
                    throw new InvalidDataException("Image sequence contains no valid frames.");

                string seqStagedPath = conversionWorkspace.AllocateFilePath("sequence-video-export", isMp4 ? ".mp4" : ".mov");
                var seqOpts = new NativeMediaService.EncodeImageSequenceOptions(
                    TargetContainer: targetContainer,
                    TargetCodec: targetCodec,
                    Crf: 18,
                    OutputWidth: 0,
                    OutputHeight: 0,
                    FitMode: (uint)draft.CanvasFitMode,
                    RotationDegrees: draft.RotationDegrees,
                    FlipHorizontal: draft.FlipHorizontal,
                    PreferHardware: HardwareService.ShouldPreferHardwareAcceleration());
                var seqAttempt = await NativeMediaService.TryEncodeImageSequenceAsync(
                    seqStagedPath, seqOpts, seqItems, cancellationToken).ConfigureAwait(false);
                if (!seqAttempt.Succeeded)
                    throw seqAttempt.Failure ?? new InvalidOperationException(seqAttempt.Diagnostic ?? "Native image sequence video export failed.");

                reencoded = true;
                selectedEncoder = !string.IsNullOrWhiteSpace(seqAttempt.Output?.EncoderName)
                    ? LocalInsights.NormalizeEncoder(seqAttempt.Output.EncoderName)
                    : null;
                if (string.IsNullOrEmpty(selectedEncoder)) selectedEncoder = null;

                await PublishCopySafeAsync(seqStagedPath, targetPath, MediaArtifactKind.MotionVideo, overwrite: true, cancellationToken).ConfigureAwait(false);
            }
            else if (eval.HasTrimChange || eval.HasTransformChange || eval.HasAudioChange || eval.HasFrameEdits)
            {
                string editedStagedPath = conversionWorkspace.AllocateFilePath("edited-video-export", isMp4 ? ".mp4" : ".mov");
                var editOpts = new NativeMediaService.EditVideoOptions
                {
                    TargetContainer = targetContainer,
                    TargetCodec = targetCodec,
                    Crf = 18,
                    RotationDegrees = draft.RotationDegrees,
                    FlipHorizontal = draft.FlipHorizontal,
                    RemoveAudio = draft.RemoveAudioTrack,
                    VolumePercent = draft.VolumePercent,
                    PreferHardware = HardwareService.ShouldPreferHardwareAcceleration(),
                    TrimStartUs = draft.TrimStartUs ?? 0L,
                    TrimEndUs = draft.TrimEndUs ?? 0L
                };

                List<NativeMediaService.EditVideoFrameOp>? frameOps =
                    (eval.HasFrameEdits || (!draft.RemoveAudioTrack && draft.MutedAudioRanges.Count > 0))
                        ? EditSavePipeline.BuildFrameEditOps(draft)
                        : null;

                var editAttempt = frameOps is { Count: > 0 }
                    ? await NativeMediaService.TryEditVideoFramesAsync(
                        playableVideoPath!, editedStagedPath, editOpts, frameOps, cancellationToken).ConfigureAwait(false)
                    : await NativeMediaService.TryEditVideoAsync(
                        playableVideoPath!, editedStagedPath, editOpts, cancellationToken).ConfigureAwait(false);

                if (!editAttempt.Succeeded)
                    throw editAttempt.Failure ?? new InvalidOperationException(editAttempt.Diagnostic ?? "Native video edit export failed.");

                reencoded = true;
                selectedEncoder = !string.IsNullOrWhiteSpace(editAttempt.Output?.EncoderName)
                    ? LocalInsights.NormalizeEncoder(editAttempt.Output.EncoderName)
                    : null;
                if (string.IsNullOrEmpty(selectedEncoder)) selectedEncoder = null;

                await PublishCopySafeAsync(editedStagedPath, targetPath, MediaArtifactKind.MotionVideo, overwrite: true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var probe = await NativeMediaService.TryProbeVideoAsync(playableVideoPath!, cancellationToken).ConfigureAwait(false);
                if (!probe.Succeeded || probe.Facts is not { } facts)
                    throw new InvalidDataException(probe.Diagnostic ?? "Video inspection failed.");

                long sourceLen = new FileInfo(playableVideoPath!).Length;
                var converter = new VideoConverter();
                var result = await converter.TryConvertAsync(new VideoConversionRequest
                {
                    SourceArtifact = new MediaArtifact
                    {
                        Path = playableVideoPath!,
                        Kind = MediaArtifactKind.MotionVideo,
                        MimeType = facts.Container == VideoContainer.Mov ? "video/quicktime" : "video/mp4",
                        VideoContainer = facts.Container,
                        VideoCodec = facts.Codec,
                        ByteLength = sourceLen
                    },
                    TargetContainer = targetContainer,
                    TargetCodec = targetCodec,
                    TargetDirectory = conversionWorkspace.RootDirectory,
                    Crf = 23,
                    KeepVideoStabilizationEdges = AppSettingsService.GetValue("KeepVideoStabilizationEdges", false),
                    PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration()
                }, cancellationToken).ConfigureAwait(false);

                if (!result.Success || result.OutputArtifact == null)
                    throw new InvalidOperationException(result.ErrorMessage ?? "Native video conversion failed.");

                var exec = result.ExecutionRecord;
                remuxUsed = exec.RemuxUsed || exec.StreamCopied;
                reencoded = !remuxUsed;
                hdrDegraded = exec.Truth.HdrGainMap == ConversionComponentOutcome.Degraded;
                selectedEncoder = !string.IsNullOrWhiteSpace(exec.SelectedEncoder)
                    ? LocalInsights.NormalizeEncoder(exec.SelectedEncoder)
                    : null;
                if (string.IsNullOrEmpty(selectedEncoder)) selectedEncoder = null;
                hwFallback = exec.HardwareFallbackOccurred;
                fallbackReason = hwFallback ? LocalInsights.NormalizeFallbackKey(exec.HardwareFallbackReason) : null;

                var pub = await WindowsOutputArtifactPublisher.TryPublishCopyAsync(
                    result.OutputArtifact,
                    targetPath,
                    true,
                    cancellationToken).ConfigureAwait(false);
                if (pub.Failure != null)
                    throw pub.Failure;
            }

            sw.Stop();
            LocalInsights.RecordItem(new("ExportVideo", null, targetContainer.ToString(), 0, 0, 0,
                Source: source, Videos: 1, Camera: camera,
                ActualFormat: LocalInsights.ActualFormat([targetPath]),
                DurationMs: sw.ElapsedMilliseconds,
                RemuxUsed: remuxUsed,
                Reencoded: reencoded,
                HdrDegraded: hdrDegraded,
                HardwareFallback: hwFallback,
                SelectedEncoder: selectedEncoder,
                FallbackReason: fallbackReason));
            LogService.FileOp($"ExportVideo -> '{targetPath}'", LogLevel.Info);
            progress.NotifyComplete(ResourceService.GetString("EditPage_ExportVideoComplete"), outputDir);
        }
        catch (Exception ex)
        {
            sw.Stop();
            RecordExportFailure("ExportVideo", ex, source, camera, sw.ElapsedMilliseconds);
            LogService.FileOp($"ExportVideo failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportVideoFailed"), ex.Message, outputDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    public sealed record GifExportOptions(
        uint MaxDimension = 720,
        bool PreserveFrameDurations = true,
        int TargetFps = 12,
        bool LoopForever = true,
        bool Dither = true);

    public async Task ExportGifAsync(
        EditDocument? doc,
        EditDraftState draft,
        IReadOnlyList<TimelineFrame> frames,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        GifExportOptions? explicitOptions = null,
        CancellationToken cancellationToken = default)
    {
        bool isPureImageSeq = doc != null && draft.UsesImageSequence(doc);
        playableVideoPath = draft.ReplacedVideoPath ?? (string.IsNullOrWhiteSpace(playableVideoPath) ? draft.ExternalVideoSource : playableVideoPath);
        if (doc == null || (!isPureImageSeq && (string.IsNullOrWhiteSpace(playableVideoPath) || !File.Exists(playableVideoPath))))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
            return;
        }

        GifExportOptions? options = explicitOptions;
        if (options == null)
        {
            options = await ShowExportGifDialogAsync(isPureImageSeq,
                draft.VideoClips.Count > 0 ? draft.VideoClips.Count : doc.SequenceImagePaths.Count,
                draft.VideoClips.Count > 0 ? draft.VideoClips.Sum(c => c.DurationUs) : doc.DurationUs);
            if (options == null)
                return;
        }

        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "animation");
        string? targetPath = explicitTargetPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = await FilePickerService.Instance.SaveFileAsync(
                baseName + ".gif",
                ResourceService.GetString("EditPage_ExportGif.Text"),
                [new FilePickerFileType("GIF Animation") { Patterns = ["*.gif"] }]);
        }

        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        if (SourceFileOverwriteGuard.FindConflictingSourcePath(targetPath, doc, draft, playableVideoPath) != null)
        {
            progress.NotifyGuardError("Cannot overwrite original or replacement source file.");
            return;
        }

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportGif");
        if (lease == null) return;

        CancelCurrentExport();
        using var active = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, work.Token);
        _activeCts = active;
        CancellationToken token = active.Token;

        using var insights = LocalInsights.Begin("ExportGif", selection: "Explicit");
        var sw = Stopwatch.StartNew();
        string source = doc.SourceProtocol.ToString();
        string? camera = ResolveExportCamera(doc, draft);
        progress.NotifyBegin(ResourceService.GetString("EditPage_ExportGifInProgress"));
        string? outputDir = Path.GetDirectoryName(targetPath);

        try
        {
            draft.ValidateAssets(doc);
            var workspaceAttempt = MediaWorkspace.TryCreate(token);
            if (workspaceAttempt.Failure is { } wsFail)
                throw wsFail;
            using var workspace = workspaceAttempt.Workspace!;

            int safeFps = Math.Clamp(options.TargetFps, 1, 30);
            long uniformStepUs = Math.Max(33_333L, (long)Math.Round(1_000_000.0 / safeFps));
            uint extractMaxDim = options.MaxDimension > 0 ? options.MaxDimension : 1920u;

            var gifInputs = new List<NativeMediaService.GifFrameInput>();

            if (isPureImageSeq)
            {
                IReadOnlyList<TimelineVideoClip> seqClips = draft.VideoClips.Count > 0
                    ? draft.VideoClips
                    : doc.SequenceImagePaths
                        .Select(p => TimelineVideoClip.CreateExternalImage(p, doc.ImageFrameDurationUs))
                        .ToArray();

                foreach (var vc in seqClips)
                {
                    if (vc.DisplayImagePath is { Length: > 0 } imgPath && File.Exists(imgPath))
                    {
                        long durUs = options.PreserveFrameDurations
                            ? vc.DurationUs
                            : uniformStepUs;
                        gifInputs.Add(new NativeMediaService.GifFrameInput(Path.GetFullPath(imgPath), durUs));
                    }
                }
            }
            else
            {
                // Build effective clips (honor timeline edits, trim, freeze frames, external images/videos)
                IReadOnlyList<TimelineVideoClip> clips;
                if (draft.VideoClips.Count > 0)
                {
                    clips = draft.VideoClips;
                }
                else
                {
                    var sourceInfo = await NativeMediaService.TryProbeVideoAsync(playableVideoPath!, token);
                    long totalUs = sourceInfo.Facts is { DurationSeconds: > 0 } facts
                        ? (long)Math.Round(facts.DurationSeconds * 1_000_000.0)
                        : frames.Count > 0 ? frames[^1].TimestampUs + 33_333L : Math.Max(1L, doc.DurationUs);
                    long startUs = Math.Clamp(draft.TrimStartUs ?? 0L, 0L, totalUs);
                    long endUs = draft.TrimEndUs is long te && te > startUs ? Math.Min(te, totalUs) : totalUs;
                    clips = [TimelineVideoClip.CreateSource(startUs, endUs, totalUs)];
                }

                // First gather sampling plan so we can report smooth progress
                var samplePlan = new List<(string? StaticImagePath, string? VideoPath, long PtsUs, int FrameIdx, long DurationUs)>();
                foreach (var vc in clips)
                {
                    if (vc.DurationUs <= 0L)
                        continue;

                    if (vc.DisplayImagePath is { Length: > 0 } staticPath && File.Exists(staticPath))
                    {
                        samplePlan.Add((Path.GetFullPath(staticPath), null, 0L, -1, vc.DurationUs));
                        continue;
                    }

                    if (vc.Kind == TimelineClipKind.FreezeFrame && vc.FreezeSourceFrameIndex >= 0)
                    {
                        if (draft.ExternallyEditedFrames.TryGetValue(vc.FreezeSourceFrameIndex, out string? editedFreeze) &&
                            !string.IsNullOrWhiteSpace(editedFreeze) && File.Exists(editedFreeze))
                        {
                            samplePlan.Add((Path.GetFullPath(editedFreeze), null, 0L, -1, vc.DurationUs));
                        }
                        else
                        {
                            long freezePts = vc.FreezeSourceFrameIndex < frames.Count
                                ? frames[vc.FreezeSourceFrameIndex].TimestampUs
                                : 0L;
                            samplePlan.Add((null, playableVideoPath!, freezePts, vc.FreezeSourceFrameIndex, vc.DurationUs));
                        }
                        continue;
                    }

                    string? videoSrc = vc.Kind == TimelineClipKind.ExternalVideo ? vc.AssetPath : playableVideoPath;
                    if (string.IsNullOrWhiteSpace(videoSrc) || !File.Exists(videoSrc))
                        throw new FileNotFoundException("Missing video", videoSrc);

                    for (long t = vc.SourceStartUs; t < vc.SourceEndUs; t += uniformStepUs)
                    {
                        long remUs = vc.SourceEndUs - t;
                        long durUs = Math.Min(uniformStepUs, remUs);
                        int matchedIdx = -1;
                        if (vc.Kind == TimelineClipKind.VideoSource && frames.Count > 0)
                        {
                            matchedIdx = FindNearestFrameIndex(frames, t);
                            if (matchedIdx >= 0 && draft.DeletedFrameIndices.Contains(matchedIdx))
                                continue;
                            if (matchedIdx >= 0 &&
                                draft.ExternallyEditedFrames.TryGetValue(matchedIdx, out string? editedFrame) &&
                                !string.IsNullOrWhiteSpace(editedFrame) && File.Exists(editedFrame))
                            {
                                samplePlan.Add((Path.GetFullPath(editedFrame), null, 0L, -1, durUs));
                                continue;
                            }
                        }
                        samplePlan.Add((null, videoSrc, t, matchedIdx, durUs));
                    }
                }

                if (samplePlan.Count == 0)
                    throw new InvalidDataException("No frames available to export as GIF.");

                // Dense selections from the main source can use one identical JPEG decode pass.
                // Leave sparse trims, timestamp-only samples and external videos on the original path.
                var selected = samplePlan.Where(s => s.VideoPath == playableVideoPath && s.FrameIdx >= 0)
                    .Select(s => s.FrameIdx).ToHashSet();
                IReadOnlyList<NativeMediaService.TimelineFrameMetadata>? batch = null;
                if (selected.Count >= 4 && selected.Max() < Math.Min(300, 2L * selected.Count))
                {
                    var attempt = await NativeMediaService.TryExtractVideoTimelineFramesAsync(
                        playableVideoPath!, workspace.RootDirectory, extractMaxDim, (uint)selected.Max() + 1, 92, token)
                        .ConfigureAwait(false);
                    if (!attempt.Succeeded)
                        throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "GIF batch extraction failed.");
                    batch = attempt.Frames;
                }

                int totalSteps = samplePlan.Count + 1;
                for (int i = 0; i < samplePlan.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var step = samplePlan[i];
                    if (step.StaticImagePath != null)
                    {
                        gifInputs.Add(new NativeMediaService.GifFrameInput(step.StaticImagePath, step.DurationUs));
                    }
                    else if (batch != null && step.VideoPath == playableVideoPath && (uint)step.FrameIdx < (uint)batch.Count)
                    {
                        gifInputs.Add(new NativeMediaService.GifFrameInput(batch[step.FrameIdx].FilePath, step.DurationUs));
                    }
                    else
                    {
                        string stagedFrame = workspace.AllocateFilePath($"gif-frame-{i:D4}", ".jpg");
                        var extAttempt = await NativeMediaService.TryExtractVideoFrameAsync(
                            step.VideoPath!,
                            stagedFrame,
                            ImageContainer.Jpeg,
                            targetPtsUs: step.PtsUs,
                            targetFrameIndex: step.FrameIdx,
                            metadataSourceImagePath: null,
                            maxDimension: extractMaxDim,
                            quality: 92,
                            token: token).ConfigureAwait(false);
                        if (!extAttempt.Succeeded)
                            throw extAttempt.Failure ?? new InvalidOperationException(extAttempt.Diagnostic ?? "GIF frame extraction failed.");

                        gifInputs.Add(new NativeMediaService.GifFrameInput(stagedFrame, step.DurationUs));
                    }
                    progress.NotifyProgress(i + 1, totalSteps);
                }
            }

            if (gifInputs.Count == 0)
                throw new InvalidDataException("No valid frames found for GIF export.");

            // GIF stores hundredths. Round boundaries instead of each frame, and
            // sample the picture at each output interval when the input exceeds 50 fps.
            var adjusted = new List<NativeMediaService.GifFrameInput>(gifInputs.Count);
            foreach (var (index, delay) in TimelineProjection.GifTiming(gifInputs.Select(g => g.DurationUs)))
                adjusted.Add(gifInputs[index] with { DurationUs = delay });
            gifInputs = adjusted;
            string stagedGif = workspace.AllocateFilePath("export-animation", ".gif");
            var gifOpts = new NativeMediaService.EncodeGifOptions(
                MaxDimension: options.MaxDimension,
                FitMode: (uint)draft.CanvasFitMode,
                RotationDegrees: draft.RotationDegrees,
                FlipHorizontal: draft.FlipHorizontal,
                LoopCount: options.LoopForever ? 0u : 1u,
                Dither: options.Dither,
                MaxColors: 256);

            var gifAttempt = await NativeMediaService.TryEncodeGifAsync(
                stagedGif, gifOpts, gifInputs, token).ConfigureAwait(false);
            if (!gifAttempt.Succeeded)
                throw gifAttempt.Failure ?? new InvalidOperationException(gifAttempt.Diagnostic ?? "Native GIF encoding failed.");

            await PublishCopySafeAsync(stagedGif, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token).ConfigureAwait(false);

            sw.Stop();
            LocalInsights.RecordItem(new("ExportGif", null, "Gif", 0, 0, 0,
                Source: source, Images: 1, Camera: camera,
                ActualFormat: LocalInsights.ActualFormat([targetPath]),
                DurationMs: sw.ElapsedMilliseconds));
            LogService.FileOp($"ExportGif -> '{targetPath}' ({gifInputs.Count} frames)", LogLevel.Info);
            progress.NotifyComplete(ResourceService.GetString("EditPage_ExportGifComplete"), outputDir);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            LocalInsights.RecordItem(new("ExportGif", null, "Gif", 0, 0, 1,
                Source: source, Camera: camera, DurationMs: sw.ElapsedMilliseconds));
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportGifFailed"), "Operation cancelled", outputDir);
        }
        catch (Exception ex)
        {
            sw.Stop();
            RecordExportFailure("ExportGif", ex, source, camera, sw.ElapsedMilliseconds);
            LogService.FileOp($"ExportGif failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportGifFailed"), ex.Message, outputDir);
        }
        finally
        {
            if (ReferenceEquals(_activeCts, active))
                _activeCts = null;
            progress.NotifyFinalize();
        }
    }

    private static int FindNearestFrameIndex(IReadOnlyList<TimelineFrame> frames, long ptsUs)
    {
        int best = -1;
        long bestDiff = long.MaxValue;
        for (int i = 0; i < frames.Count; i++)
        {
            long diff = Math.Abs(frames[i].TimestampUs - ptsUs);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = frames[i].FrameIndex;
            }
        }
        return best;
    }

    private static async Task<GifExportOptions?> ShowExportGifDialogAsync(bool isImageSequence, int frameCount, long durationUs)
    {
        bool isZh = LocalizationService.Instance.IsChineseUi;

        var resCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 1,
            Items =
            {
                new ComboBoxItem { Content = isZh ? "原始分辨率（最大 1920px）" : "Original (up to 1920px)", Tag = 0u },
                new ComboBoxItem { Content = isZh ? "720p（推荐 · 体积与清晰度平衡）" : "720p (Recommended)", Tag = 720u },
                new ComboBoxItem { Content = isZh ? "480p（轻量 · 适合聊天表情/社交分享）" : "480p (Compact · Great for chat/web)", Tag = 480u }
            }
        };

        var timingCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        if (isImageSequence)
        {
            timingCombo.Items.Add(new ComboBoxItem
            {
                Content = isZh ? "保留每帧独立时长（推荐）" : "Preserve per-frame durations (Recommended)",
                Tag = 0
            });
        }
        timingCombo.Items.Add(new ComboBoxItem { Content = isZh ? "10 fps（轻量省体积）" : "10 fps (Compact)", Tag = 10 });
        timingCombo.Items.Add(new ComboBoxItem { Content = isZh ? "12 fps（推荐 · 流畅自然）" : "12 fps (Recommended)", Tag = 12 });
        timingCombo.Items.Add(new ComboBoxItem { Content = isZh ? "15 fps（高流畅度）" : "15 fps (Smooth)", Tag = 15 });
        timingCombo.Items.Add(new ComboBoxItem { Content = isZh ? "20 fps（丝滑 · 体积较大）" : "20 fps (High smoothness)", Tag = 20 });
        var durationInfo = new TextBlock { IsVisible = isImageSequence, Classes = { "lpb-caption" } };
        timingCombo.SelectionChanged += (_, _) =>
        {
            int fps = (timingCombo.SelectedItem as ComboBoxItem)?.Tag is int rate ? rate : 0;
            double seconds = fps > 0 ? (double)frameCount / fps : durationUs / 1_000_000d;
            durationInfo.Text = isZh ? $"{frameCount} 帧 · 每次循环约 {seconds:0.##} 秒"
                : $"{frameCount} frames · about {seconds:0.##} s per loop";
        };
        timingCombo.SelectedIndex = isImageSequence ? 0 : 1;

        var loopCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0,
            Items =
            {
                new ComboBoxItem { Content = isZh ? "无限循环（推荐）" : "Infinite loop (Recommended)", Tag = true },
                new ComboBoxItem { Content = isZh ? "仅播放一次" : "Play once", Tag = false }
            }
        };

        var ditherCheck = new CheckBox
        {
            Content = isZh ? "启用 Floyd-Steinberg 色彩抖动（减少渐变色带）" : "Enable Floyd-Steinberg dithering (smoother gradients)",
            IsChecked = true
        };

        var panel = new StackPanel
        {
            Spacing = 10,
            Width = 380,
            Children =
            {
                new TextBlock
                {
                    Text = isZh
                        ? "GIF 不包含声音。按 10 毫秒对齐，过短的帧会合并，尽量保持总时长。"
                        : "GIFs have no sound. Timing is rounded to 10 ms and very short frames are combined.",
                    Classes = { "lpb-body-compact" },
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock { Text = isZh ? "输出尺寸" : "Resolution", Classes = { "lpb-body-compact" } },
                resCombo,
                new TextBlock { Text = isZh ? (isImageSequence ? "帧时长与帧率" : "采样帧率") : "Timing / Frame Rate", Classes = { "lpb-body-compact" } },
                timingCombo,
                durationInfo,
                new TextBlock { Text = isZh ? "循环方式" : "Looping", Classes = { "lpb-caption" } },
                loopCombo,
                ditherCheck
            }
        };

        var dialog = new FAContentDialog
        {
            Title = ResourceService.GetString("EditPage_ExportGif.Text"),
            Content = panel,
            PrimaryButtonText = ResourceService.GetString("EditPage_ExportDialog_ExportBtn"),
            CloseButtonText = ResourceService.GetString("Msg_Cancel"),
            DefaultButton = FAContentDialogButton.Primary
        };

        FAContentDialogResult result = await DialogService.Instance.ShowCustomAsync(dialog);
        if (result != FAContentDialogResult.Primary)
            return null;

        uint maxDim = (resCombo.SelectedItem as ComboBoxItem)?.Tag is uint d ? d : 720u;
        int timingTag = (timingCombo.SelectedItem as ComboBoxItem)?.Tag is int t ? t : 12;
        bool preserveDurations = timingTag == 0;
        int fps = timingTag > 0 ? timingTag : 12;
        bool loopForever = (loopCombo.SelectedItem as ComboBoxItem)?.Tag is bool lf ? lf : true;
        bool dither = ditherCheck.IsChecked ?? true;
        return new GifExportOptions(maxDim, preserveDurations, fps, loopForever, dither);
    }

    public void CancelCurrentExport()
    {
        try
        {
            _activeCts?.Cancel();
        }
        catch { }
        finally
        {
            _activeCts = null;
        }
    }

    private static async Task ExportStaticImageAsync(string sourcePath, string targetPath, CancellationToken token)
    {
        string srcExt = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (srcExt is not (".jpg" or ".jpeg" or ".heic" or ".heif"))
        {
            using var ws = MediaWorkspace.TryCreate(token).Workspace
                ?? throw new IOException("Cannot create temporary export workspace.");
            string targetExt = Path.GetExtension(targetPath);
            if (string.IsNullOrWhiteSpace(targetExt)) targetExt = ".jpg";
            string staged = ws.AllocateFilePath("wic-image-conv", targetExt);
            var attempt = await NativeMediaService.TryEditImageAsync(sourcePath, staged, new NativeMediaService.EditImageOptions
            {
                RotationDegrees = 0,
                FlipHorizontal = false,
                Quality = 92
            }, token).ConfigureAwait(false);
            if (!attempt.Succeeded)
                throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Native image conversion failed.");
            await PublishCopySafeAsync(staged, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token).ConfigureAwait(false);
            return;
        }

        Exception? failure = await ImageFormatService.TryConvertImageAsync(sourcePath, targetPath, quality: 88, token: token)
            .ConfigureAwait(false);
        if (failure != null)
            throw failure;
    }

    private static async Task ExportStaticImageWithDraftTransformsAsync(
        string sourcePath,
        string targetPath,
        EditDocument doc,
        EditDraftState draft,
        CancellationToken token)
    {
        var eval = draft.Evaluate(doc);
        if (!eval.HasTransformChange && !eval.HasMetadataChange)
        {
            await ExportStaticImageAsync(sourcePath, targetPath, token).ConfigureAwait(false);
            return;
        }

        using var workspace = MediaWorkspace.TryCreate(token).Workspace
            ?? throw new IOException("Cannot create temporary export workspace.");
        string ext = Path.GetExtension(targetPath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".jpg";
        string convertedPath = workspace.AllocateFilePath("static-conv", ext);
        await ExportStaticImageAsync(sourcePath, convertedPath, token).ConfigureAwait(false);
        string transformed = await ApplyDraftImageEditsIfNeededAsync(convertedPath, doc, draft, workspace, token).ConfigureAwait(false);
        await PublishCopySafeAsync(transformed, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token).ConfigureAwait(false);
    }

    private static Task<string> ApplyDraftImageEditsIfNeededAsync(
        string stagedImagePath,
        EditDocument doc,
        EditDraftState draft,
        MediaWorkspace workspace,
        CancellationToken token) =>
        EditPhotoMetadataService.ApplyAsync(stagedImagePath, doc, draft, workspace, token, transformQuality: 94);

    private enum BatchFrameExportItemKind
    {
        SourceVideoFrame,
        StaticImage,
        ExternalVideoFrame
    }

    private sealed record BatchFrameExportItem(
        BatchFrameExportItemKind Kind,
        string FileName,
        TimelineFrame? SourceFrame,
        string? AssetPath,
        long TargetPtsUs,
        int TargetFrameIndex);

    private static List<BatchFrameExportItem> BuildSelectedFrameItems(
        FrameSliceSelection selection,
        IReadOnlyList<TimelineFrame> frames,
        string baseName,
        string formatExt)
    {
        // Grid indices identify occurrences in the edited timeline. A source frame can appear more than once.
        var items = new List<BatchFrameExportItem>(selection.Indices.Length);
        foreach (int index in selection.Indices)
        {
            if ((uint)index >= (uint)selection.Slices.Count) return [];
            var slice = selection.Slices[index];
            var projected = selection.Projection.VideoClips[slice.ClipIndex];
            var clip = projected.Clip;
            string name = $"{baseName}_frame_{index + 1:D3}{formatExt}";
            if (clip.DisplayImagePath is { Length: > 0 } imagePath)
            {
                items.Add(new(BatchFrameExportItemKind.StaticImage, name, null, imagePath, 0L, -1));
            }
            else if (clip.Kind == TimelineClipKind.ExternalVideo && clip.AssetPath is { Length: > 0 } videoPath)
            {
                long sourceUs = clip.SourceStartUs + (slice.TimelineStartUs - projected.TimelineStartUs);
                int sourceIndex = -1;
                if (!clip.ExternalFrameStartUs.IsDefaultOrEmpty)
                {
                    // A trim can start partway through the first visible frame.
                    var pts = clip.ExternalFrameStartUs.AsSpan();
                    int match = pts.BinarySearch(sourceUs);
                    sourceIndex = match >= 0 ? match : Math.Max(0, ~match - 1);
                    sourceUs = pts[sourceIndex];
                }
                items.Add(new(BatchFrameExportItemKind.ExternalVideoFrame, name, null, videoPath, sourceUs, sourceIndex));
            }
            else if ((uint)slice.SourceFrameIndex < (uint)frames.Count)
            {
                var frame = frames[slice.SourceFrameIndex];
                items.Add(new(BatchFrameExportItemKind.SourceVideoFrame, name, frame, null, frame.TimestampUs, frame.FrameIndex));
            }
            else
            {
                return [];
            }
        }
        return items;
    }

    // A clipped first frame remains visible even when its timestamp precedes the cut.
    private static bool IntersectsFrame(long start, long end, long from, long to) =>
        from < to && start < to && end > from;

    private static IReadOnlyList<string> OriginalFrameImages(EditDocument doc, EditDraftState draft)
    {
        if (draft.ReplacedVideoPath != null) return [];
        if (doc.MediaKind == EditMediaKind.ImageSequence) return doc.SequenceImagePaths;
        if (doc.MediaKind == EditMediaKind.Photo && draft.UsesImageSequence(doc))
            return draft.VideoClips.Select(c => c.AssetPath!).ToArray();
        return [];
    }

    private static List<BatchFrameExportItem> BuildBatchExportItems(
        EditDocument doc,
        IReadOnlyList<TimelineFrame> allFrames,
        EditDraftState draft,
        BatchExportFrameScope scope,
        IReadOnlySet<int>? selectedFrameIndices,
        string baseName,
        string formatExt)
    {
        if (scope == BatchExportFrameScope.AllRawFrames && OriginalFrameImages(doc, draft) is { Count: > 0 } images)
            return images.Select((path, i) => new BatchFrameExportItem(
                BatchFrameExportItemKind.StaticImage, $"{baseName}_frame_{i + 1:D3}{formatExt}",
                null, path, 0L, -1)).ToList();

        if (scope == BatchExportFrameScope.ActiveEditedFrames &&
            (draft.HasModifiedTimelineClips(doc) || draft.UsesImageSequence(doc)))
        {
            IReadOnlyList<TimelineVideoClip> activeClips = draft.VideoClips.Count > 0
                ? draft.VideoClips
                : doc.SequenceImagePaths
                    .Select(p => TimelineVideoClip.CreateExternalImage(p, doc.ImageFrameDurationUs))
                    .ToArray();
            if (activeClips.Count == 0)
                return new List<BatchFrameExportItem>();
            var proj = TimelineProjection.Build(activeClips, draft.AudioClips);
            var items = new List<BatchFrameExportItem>();
            int seq = 0;
            foreach (var pc in proj.VideoClips)
            {
                var vc = pc.Clip;
                if (vc.DisplayImagePath is { Length: > 0 } imagePath)
                {
                    seq++;
                    items.Add(new BatchFrameExportItem(
                        BatchFrameExportItemKind.StaticImage,
                        $"{baseName}_frame_{seq:D3}{formatExt}", null, imagePath, 0L, -1));
                    continue;
                }
                switch (vc.Kind)
                {
                    case TimelineClipKind.VideoSource:
                    {
                        var matched = allFrames.Where((f, i) => IntersectsFrame(
                            f.TimestampUs, i + 1 < allFrames.Count ? allFrames[i + 1].TimestampUs : vc.SourceDurationUs,
                            vc.SourceStartUs, vc.SourceEndUs));
                        foreach (var f in matched)
                        {
                            seq++;
                            items.Add(new BatchFrameExportItem(
                                BatchFrameExportItemKind.SourceVideoFrame,
                                $"{baseName}_frame_{seq:D3}{formatExt}",
                                f,
                                null,
                                f.TimestampUs,
                                f.FrameIndex));
                        }
                        break;
                    }
                    case TimelineClipKind.FreezeFrame:
                    {
                        if (allFrames.Count > 0)
                        {
                            int idx = Math.Clamp(vc.FreezeSourceFrameIndex, 0, allFrames.Count - 1);
                            var f = allFrames[idx];
                            seq++;
                            items.Add(new BatchFrameExportItem(
                                BatchFrameExportItemKind.SourceVideoFrame,
                                $"{baseName}_frame_{seq:D3}{formatExt}",
                                f,
                                null,
                                f.TimestampUs,
                                f.FrameIndex));
                        }
                        break;
                    }
                    case TimelineClipKind.ExternalVideo:
                    {
                        if (!string.IsNullOrWhiteSpace(vc.AssetPath) && File.Exists(vc.AssetPath))
                        {
                            long stepUs = 33_333L;
                            long[]? extPts = null;
                            try
                            {
                                using var extSession = NativeVideoFrameSession.TryOpen(vc.AssetPath);
                                if (extSession != null)
                                {
                                    if (extSession.Probe.Fps > 1.0)
                                        stepUs = Math.Max(16_667L, (long)Math.Round(1_000_000.0 / extSession.Probe.Fps));
                                    if (extSession.Probe.FramePtsUs is { Length: > 0 })
                                        extPts = extSession.Probe.FramePtsUs;
                                }
                            }
                            catch { }

                            if (extPts != null)
                            {
                                bool anyAdded = false;
                                for (int i = 0; i < extPts.Length; i++)
                                {
                                    if (IntersectsFrame(extPts[i],
                                        i + 1 < extPts.Length ? extPts[i + 1] : vc.SourceDurationUs,
                                        vc.SourceStartUs, vc.SourceEndUs))
                                    {
                                        seq++;
                                        anyAdded = true;
                                        items.Add(new BatchFrameExportItem(
                                            BatchFrameExportItemKind.ExternalVideoFrame,
                                            $"{baseName}_frame_{seq:D3}{formatExt}",
                                            null,
                                            vc.AssetPath,
                                            extPts[i],
                                            i));
                                    }
                                }
                                if (!anyAdded)
                                {
                                    seq++;
                                    items.Add(new BatchFrameExportItem(
                                        BatchFrameExportItemKind.ExternalVideoFrame,
                                        $"{baseName}_frame_{seq:D3}{formatExt}",
                                        null,
                                        vc.AssetPath,
                                        vc.SourceStartUs,
                                        -1));
                                }
                            }
                            else
                            {
                                for (long t = vc.SourceStartUs; t < vc.SourceEndUs; t += stepUs)
                                {
                                    seq++;
                                    items.Add(new BatchFrameExportItem(
                                        BatchFrameExportItemKind.ExternalVideoFrame,
                                        $"{baseName}_frame_{seq:D3}{formatExt}",
                                        null,
                                        vc.AssetPath,
                                        t,
                                        -1));
                                }
                            }
                        }
                        break;
                    }
                }
            }
            return items;
        }

        IReadOnlyList<TimelineFrame> targetFrames = FilterFramesByExportScope(allFrames, draft, scope, selectedFrameIndices);
        return targetFrames.Select(f => new BatchFrameExportItem(
            BatchFrameExportItemKind.SourceVideoFrame,
            f.IsStillPhoto ? $"{baseName}{formatExt}" : $"{baseName}_frame_{f.FrameIndex + 1:D3}{formatExt}",
            f,
            null,
            f.TimestampUs,
            f.FrameIndex)).ToList();
    }

    private static IReadOnlyList<TimelineFrame> FilterFramesByExportScope(
        IReadOnlyList<TimelineFrame> allFrames,
        EditDraftState draft,
        BatchExportFrameScope scope,
        IReadOnlySet<int>? selectedFrameIndices)
    {
        if (scope == BatchExportFrameScope.SelectedFramesOnly && selectedFrameIndices is { Count: > 0 })
        {
            return allFrames.Where(f => selectedFrameIndices.Contains(f.FrameIndex)).ToList();
        }

        if (scope == BatchExportFrameScope.ActiveEditedFrames)
        {
            return allFrames
                .Where((f, i) =>
                    !draft.DeletedFrameIndices.Contains(f.FrameIndex) &&
                    IntersectsFrame(f.TimestampUs,
                        i + 1 < allFrames.Count ? allFrames[i + 1].TimestampUs : long.MaxValue,
                        draft.TrimStartUs ?? 0L, draft.TrimEndUs ?? long.MaxValue))
                .ToList();
        }

        return allFrames;
    }

    private static async Task PublishCopySafeAsync(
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

    private static string GetUniqueFolderPath(string parentDir, string baseName)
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

    internal enum BatchExportFrameScope
    {
        ActiveEditedFrames = 0,
        SelectedFramesOnly = 1,
        AllRawFrames = 2
    }

    private sealed record BatchFrameExportOptions(
        string ParentDirectory,
        string FolderName,
        string FormatExtension,
        BatchExportFrameScope Scope);

    private static async Task<BatchFrameExportOptions?> ShowExportAllFramesDialogAsync(
        string defaultFolderName,
        string defaultParentDir,
        int totalFrameCount = 0,
        int selectedFrameCount = 0)
    {
        bool isZh = LocalizationService.Instance.IsChineseUi;
        var pathBox = new TextBox
        {
            Text = defaultParentDir,
            PlaceholderText = defaultParentDir
        };

        var browseBtn = new Button
        {
            Content = "...",
            Width = 34,
            Height = 30,
            Classes = { "lpb-btn" }
        };
        browseBtn.Click += async (_, _) =>
        {
            try
            {
                string? picked = await FilePickerService.Instance.PickFolderAsync();
                if (!string.IsNullOrWhiteSpace(picked))
                    pathBox.Text = picked;
            }
            catch (Exception ex)
            {
                LogService.Warn($"Browse export folder failed: {ex.Message}", source: LogSource.UI);
            }
        };

        var pathRow = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"),
            ColumnSpacing = 6
        };
        Grid.SetColumn(pathBox, 0);
        Grid.SetColumn(browseBtn, 1);
        pathRow.Children.Add(pathBox);
        pathRow.Children.Add(browseBtn);

        var folderNameBox = new TextBox
        {
            Text = defaultFolderName,
            PlaceholderText = defaultFolderName
        };

        var scopeCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        if (selectedFrameCount >= 2)
        {
            scopeCombo.Items.Add(new ComboBoxItem
            {
                Content = isZh ? $"仅导出当前选中的 {selectedFrameCount} 帧" : $"Selected frames only ({selectedFrameCount})",
                Tag = BatchExportFrameScope.SelectedFramesOnly
            });
        }
        scopeCombo.Items.Add(new ComboBoxItem
        {
            Content = isZh ? "导出裁剪区间内有效帧（自动排除已删除帧）" : "Active edited range (exclude deleted frames)",
            Tag = BatchExportFrameScope.ActiveEditedFrames
        });
        scopeCombo.Items.Add(new ComboBoxItem
        {
            Content = isZh ? $"导出原始全部帧 ({totalFrameCount})" : $"All original frames ({totalFrameCount})",
            Tag = BatchExportFrameScope.AllRawFrames
        });
        scopeCombo.SelectedIndex = 0;

        var formatCombo = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedIndex = 0,
            Items =
            {
                new ComboBoxItem { Content = "JPEG (.jpg)", Tag = ".jpg" },
                new ComboBoxItem { Content = "HEIC (.heic)", Tag = ".heic" }
            }
        };

        var panel = new StackPanel
        {
            Spacing = 10,
            Width = 400,
            Children =
            {
                new TextBlock
                {
                    Text = ResourceService.GetString("EditPage_ExportDialog_Description"),
                    Classes = { "lpb-body-compact" },
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock { Text = ResourceService.GetString("EditPage_ExportDialog_FolderPathLabel"), Classes = { "lpb-body-compact" } },
                pathRow,
                new TextBlock { Text = ResourceService.GetString("EditPage_ExportDialog_FolderNameLabel"), Classes = { "lpb-body-compact" } },
                folderNameBox,
                new TextBlock { Text = isZh ? "导出范围" : "Export Scope", Classes = { "lpb-body-compact" } },
                scopeCombo,
                new TextBlock { Text = ResourceService.GetString("EditPage_ExportDialog_FormatLabel"), Classes = { "lpb-body-compact" } },
                formatCombo
            }
        };

        var dialog = new FAContentDialog
        {
            Title = ResourceService.GetString("EditPage_ExportDialog_Title"),
            Content = panel,
            PrimaryButtonText = ResourceService.GetString("EditPage_ExportDialog_ExportBtn"),
            CloseButtonText = ResourceService.GetString("Msg_Cancel"),
            DefaultButton = FAContentDialogButton.Primary
        };

        FAContentDialogResult result = await DialogService.Instance.ShowCustomAsync(dialog);
        if (result != FAContentDialogResult.Primary)
            return null;

        string parent = (pathBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(parent) || !Path.IsPathRooted(parent))
            parent = defaultParentDir;
        string folder = (folderNameBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(folder))
            folder = defaultFolderName;
        string ext = (formatCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? ".jpg";
        BatchExportFrameScope chosenScope = (scopeCombo.SelectedItem as ComboBoxItem)?.Tag is BatchExportFrameScope s
            ? s
            : BatchExportFrameScope.ActiveEditedFrames;
        return new BatchFrameExportOptions(parent, folder, ext, chosenScope);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelCurrentExport();
    }
}
