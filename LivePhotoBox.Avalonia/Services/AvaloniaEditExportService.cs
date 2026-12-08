using System;
using System.Collections.Generic;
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
using LivePhotoBox.Avalonia.Media;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Helpers;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.Services;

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
public sealed class AvaloniaEditExportService : IDisposable
{
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    public async Task ExportCurrentFrameAsync(
        EditDocument? doc,
        EditDraftState draft,
        AvaloniaTimelineFrame? frame,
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
            targetPath = await AvaloniaFilePickerService.Instance.SaveFileAsync(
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
            if (positionMapping is { Clip.Kind: TimelineClipKind.ExternalImage } extImgMap &&
                !string.IsNullOrWhiteSpace(extImgMap.Clip.AssetPath) && File.Exists(extImgMap.Clip.AssetPath))
            {
                await ExportStaticImageWithDraftTransformsAsync(extImgMap.Clip.AssetPath, targetPath, doc, draft, cancellationToken);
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

                string publishSource = await ApplyDraftImageEditsIfNeededAsync(stagedPath, targetExt, doc, draft, workspace, cancellationToken).ConfigureAwait(false);
                await PublishCopySafeAsync(publishSource, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, cancellationToken);
            }
            // Case 1: Externally edited frame override
            else if (frame != null &&
                draft.ExternallyEditedFrames.TryGetValue(frame.FrameIndex, out string? extFramePath) &&
                !string.IsNullOrWhiteSpace(extFramePath) && File.Exists(extFramePath))
            {
                await ExportStaticImageWithDraftTransformsAsync(extFramePath, targetPath, doc, draft, cancellationToken);
            }
            // Case 2: Replaced cover image override
            else if ((frame == null || frame.IsStillPhoto) &&
                !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath) && File.Exists(draft.ReplacedCoverPath))
            {
                await ExportStaticImageWithDraftTransformsAsync(draft.ReplacedCoverPath, targetPath, doc, draft, cancellationToken);
            }
            // Case 3: OPPO Original still photo
            else if (frame is { IsOriginalPhoto: true } && !string.IsNullOrWhiteSpace(primaryPath) && File.Exists(primaryPath))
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
            else if (!isVideoDoc && (frame == null || (frame.IsSourceStillFrame && !draft.SelectedCoverFrameIndex.HasValue)))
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

                string publishSource = await ApplyDraftImageEditsIfNeededAsync(stagedPath, targetExt, doc, draft, workspace, cancellationToken).ConfigureAwait(false);
                await PublishCopySafeAsync(publishSource, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, cancellationToken);
            }

            LogService.FileOp($"Avalonia ExportCurrentFrame -> '{targetPath}'", LogLevel.Info);
            progress.NotifyComplete(ResourceService.GetString("EditPage_ExportCurrentFrameComplete"), outputDir);
        }
        catch (OperationCanceledException)
        {
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportCurrentFrameFailed"), "Operation cancelled", outputDir);
        }
        catch (Exception ex)
        {
            LogService.FileOp($"Avalonia ExportCurrentFrame failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportCurrentFrameFailed"), ex.Message, outputDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    public async Task ExportAllFramesAsync(
        EditDocument? doc,
        EditDraftState draft,
        IReadOnlyList<AvaloniaTimelineFrame> frames,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitExportDir = null,
        string explicitFormatExt = ".jpg",
        CancellationToken cancellationToken = default,
        IReadOnlySet<int>? selectedFrameIndices = null)
    {
        if (doc == null || frames.Count == 0 || string.IsNullOrWhiteSpace(playableVideoPath) || !File.Exists(playableVideoPath))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
            return;
        }

        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "livephoto");
        string defaultParent = Path.GetDirectoryName(doc.PrimaryPath ?? string.Empty)
            ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        string exportDir;
        string formatExt;
        BatchExportFrameScope scope = BatchExportFrameScope.ActiveEditedFrames;
        if (!string.IsNullOrWhiteSpace(explicitExportDir))
        {
            exportDir = explicitExportDir;
            formatExt = explicitFormatExt;
        }
        else
        {
            int selCount = selectedFrameIndices?.Count ?? 0;
            var opts = await ShowExportAllFramesDialogAsync(baseName, defaultParent, frames.Count, selCount);
            if (opts == null)
                return;

            exportDir = GetUniqueFolderPath(opts.ParentDirectory, opts.FolderName);
            formatExt = opts.FormatExtension;
            scope = opts.Scope;
        }

        List<BatchFrameExportItem> exportItems = BuildBatchExportItems(
            doc, frames, draft, scope, selectedFrameIndices, baseName, formatExt);
        if (exportItems.Count == 0)
        {
            exportItems = frames.Select(f => new BatchFrameExportItem(
                Kind: BatchFrameExportItemKind.SourceVideoFrame,
                FileName: f.IsStillPhoto ? $"{baseName}{formatExt}" : $"{baseName}_frame_{f.FrameIndex + 1:D3}{formatExt}",
                SourceFrame: f,
                AssetPath: null,
                TargetPtsUs: f.TimestampUs,
                TargetFrameIndex: f.FrameIndex)).ToList();
        }

        Directory.CreateDirectory(exportDir);

        CancelCurrentExport();
        _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = _activeCts.Token;

        progress.NotifyBegin($"0/{exportItems.Count}", ResourceService.GetString("EditPage_ExportAllFramesInProgress"));

        try
        {
            ImageContainer container = formatExt.Equals(".heic", StringComparison.OrdinalIgnoreCase)
                ? ImageContainer.Heic
                : ImageContainer.Jpeg;
            string? metadataSource = doc.MediaKind != EditMediaKind.Video && File.Exists(doc.PrimaryPath)
                ? doc.PrimaryPath
                : null;

            int completed = 0;
            int succeeded = 0;
            string? firstError = null;

            using var workspace = MediaWorkspace.TryCreate(token).Workspace
                ?? throw new IOException("Cannot create temporary export workspace.");

            using var semaphore = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
            var tasks = exportItems.Select(async (item, seqIdx) =>
            {
                await semaphore.WaitAsync(token).ConfigureAwait(false);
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

                        string publishSource = await ApplyDraftImageEditsIfNeededAsync(staged, formatExt, doc, draft, workspace, token).ConfigureAwait(false);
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

                            string publishSource = await ApplyDraftImageEditsIfNeededAsync(staged, formatExt, doc, draft, workspace, token).ConfigureAwait(false);
                            await PublishCopySafeAsync(publishSource, finalPath, MediaArtifactKind.PrimaryImage, overwrite: false, token).ConfigureAwait(false);
                        }
                    }

                    Interlocked.Increment(ref succeeded);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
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
                progress.NotifyComplete(ResourceService.GetString("EditPage_ExportAllFramesComplete"), exportDir);
            }
        }
        catch (OperationCanceledException)
        {
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportAllFramesFailed"), "Operation cancelled", exportDir);
        }
        catch (Exception ex)
        {
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportAllFramesFailed"), ex.Message, exportDir);
        }
        finally
        {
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
        if (doc == null || string.IsNullOrWhiteSpace(playableVideoPath) || !File.Exists(playableVideoPath))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
            return;
        }

        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "video");
        string? targetPath = explicitTargetPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = await AvaloniaFilePickerService.Instance.SaveFileAsync(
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

        progress.NotifyBegin(ResourceService.GetString("EditPage_ExportVideoInProgress"));
        string? outputDir = Path.GetDirectoryName(targetPath);

        try
        {
            bool isMp4 = Path.GetExtension(targetPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);
            VideoContainer targetContainer = isMp4 ? VideoContainer.Mp4 : VideoContainer.Mov;
            VideoCodec targetCodec = isMp4 ? VideoCodec.H264 : VideoCodec.Hevc;

            var workspaceAttempt = MediaWorkspace.TryCreate(cancellationToken);
            if (workspaceAttempt.Failure is { } wsFail)
                throw wsFail;
            using var conversionWorkspace = workspaceAttempt.Workspace!;

            var eval = draft.Evaluate(doc);
            if (eval.HasTrimChange || eval.HasTransformChange || eval.HasAudioChange || eval.HasFrameEdits)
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
                        playableVideoPath, editedStagedPath, editOpts, frameOps, cancellationToken).ConfigureAwait(false)
                    : await NativeMediaService.TryEditVideoAsync(
                        playableVideoPath, editedStagedPath, editOpts, cancellationToken).ConfigureAwait(false);

                if (!editAttempt.Succeeded)
                    throw editAttempt.Failure ?? new InvalidOperationException(editAttempt.Diagnostic ?? "Native video edit export failed.");

                await PublishCopySafeAsync(editedStagedPath, targetPath, MediaArtifactKind.MotionVideo, overwrite: true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var probe = await NativeMediaService.TryProbeVideoAsync(playableVideoPath, cancellationToken).ConfigureAwait(false);
                if (!probe.Succeeded || probe.Facts is not { } facts)
                    throw new InvalidDataException(probe.Diagnostic ?? "Video inspection failed.");

                long sourceLen = new FileInfo(playableVideoPath).Length;
                var converter = new VideoConverter();
                var result = await converter.TryConvertAsync(new VideoConversionRequest
                {
                    SourceArtifact = new MediaArtifact
                    {
                        Path = playableVideoPath,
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
                    PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration()
                }, cancellationToken).ConfigureAwait(false);

                if (!result.Success || result.OutputArtifact == null)
                    throw new InvalidOperationException(result.ErrorMessage ?? "Native video conversion failed.");

                var pub = await WindowsOutputArtifactPublisher.TryPublishCopyAsync(
                    result.OutputArtifact,
                    targetPath,
                    true,
                    cancellationToken).ConfigureAwait(false);
                if (pub.Failure != null)
                    throw pub.Failure;
            }

            LogService.FileOp($"Avalonia ExportVideo -> '{targetPath}'", LogLevel.Info);
            progress.NotifyComplete(ResourceService.GetString("EditPage_ExportVideoComplete"), outputDir);
        }
        catch (Exception ex)
        {
            LogService.FileOp($"Avalonia ExportVideo failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportVideoFailed"), ex.Message, outputDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    public Task ExportGifAsync(IEditExportProgressNotifier progress)
    {
        progress.NotifyGuardError(ResourceService.GetString("EditPage_RebuiltGifUnsupported"));
        return Task.CompletedTask;
    }

    public void CancelCurrentExport()
    {
        try
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
        }
        catch { }
        finally
        {
            _activeCts = null;
        }
    }

    private static async Task ExportStaticImageAsync(string sourcePath, string targetPath, CancellationToken token)
    {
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
        string transformed = await ApplyDraftImageEditsIfNeededAsync(convertedPath, ext, doc, draft, workspace, token).ConfigureAwait(false);
        await PublishCopySafeAsync(transformed, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token).ConfigureAwait(false);
    }

    private static async Task<string> ApplyDraftImageEditsIfNeededAsync(
        string stagedImagePath,
        string targetExt,
        EditDocument doc,
        EditDraftState draft,
        MediaWorkspace workspace,
        CancellationToken token)
    {
        var eval = draft.Evaluate(doc);
        if (!eval.HasTransformChange && !eval.HasMetadataChange)
            return stagedImagePath;

        string editedPath = workspace.AllocateFilePath("edited-img", targetExt);
        string? captureDateTimeExif = draft.CaptureDateTimeOverride is DateTime dt &&
                                      dt != doc.Metadata.DateTaken
            ? dt.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
            : null;

        var attempt = await NativeMediaService.TryEditImageAsync(
            stagedImagePath,
            editedPath,
            new NativeMediaService.EditImageOptions
            {
                RotationDegrees = draft.RotationDegrees,
                FlipHorizontal = draft.FlipHorizontal,
                StripGps = draft.StripGpsLocation,
                StripCameraModel = draft.StripCameraModel,
                Quality = 94,
                CaptureDateTimeExif = captureDateTimeExif
            },
            token).ConfigureAwait(false);

        if (!attempt.Succeeded)
            throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Native image edit failed.");

        return editedPath;
    }

    private enum BatchFrameExportItemKind
    {
        SourceVideoFrame,
        StaticImage,
        ExternalVideoFrame
    }

    private sealed record BatchFrameExportItem(
        BatchFrameExportItemKind Kind,
        string FileName,
        AvaloniaTimelineFrame? SourceFrame,
        string? AssetPath,
        long TargetPtsUs,
        int TargetFrameIndex);

    private static List<BatchFrameExportItem> BuildBatchExportItems(
        EditDocument doc,
        IReadOnlyList<AvaloniaTimelineFrame> allFrames,
        EditDraftState draft,
        BatchExportFrameScope scope,
        IReadOnlySet<int>? selectedFrameIndices,
        string baseName,
        string formatExt)
    {
        if (scope == BatchExportFrameScope.ActiveEditedFrames &&
            draft.HasModifiedTimelineClips(doc) &&
            draft.VideoClips.Count > 0)
        {
            var proj = TimelineProjection.Build(draft.VideoClips, draft.AudioClips);
            var items = new List<BatchFrameExportItem>();
            int seq = 0;
            foreach (var pc in proj.VideoClips)
            {
                var vc = pc.Clip;
                switch (vc.Kind)
                {
                    case TimelineClipKind.VideoSource:
                    {
                        var matched = allFrames
                            .Where(f => f.TimestampUs >= vc.SourceStartUs && f.TimestampUs < vc.SourceEndUs)
                            .ToList();
                        if (matched.Count == 0 && allFrames.Count > 0)
                        {
                            var nearest = allFrames.OrderBy(f => Math.Abs(f.TimestampUs - vc.SourceStartUs)).First();
                            matched.Add(nearest);
                        }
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
                    case TimelineClipKind.ExternalImage:
                    {
                        if (!string.IsNullOrWhiteSpace(vc.AssetPath) && File.Exists(vc.AssetPath))
                        {
                            seq++;
                            items.Add(new BatchFrameExportItem(
                                BatchFrameExportItemKind.StaticImage,
                                $"{baseName}_frame_{seq:D3}{formatExt}",
                                null,
                                vc.AssetPath,
                                0L,
                                -1));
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
                                    if (extPts[i] >= vc.SourceStartUs && extPts[i] < vc.SourceEndUs)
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

        IReadOnlyList<AvaloniaTimelineFrame> targetFrames = FilterFramesByExportScope(allFrames, draft, scope, selectedFrameIndices);
        return targetFrames.Select(f => new BatchFrameExportItem(
            BatchFrameExportItemKind.SourceVideoFrame,
            f.IsStillPhoto ? $"{baseName}{formatExt}" : $"{baseName}_frame_{f.FrameIndex + 1:D3}{formatExt}",
            f,
            null,
            f.TimestampUs,
            f.FrameIndex)).ToList();
    }

    private static IReadOnlyList<AvaloniaTimelineFrame> FilterFramesByExportScope(
        IReadOnlyList<AvaloniaTimelineFrame> allFrames,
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
                .Where(f =>
                    !draft.DeletedFrameIndices.Contains(f.FrameIndex) &&
                    (!draft.TrimStartUs.HasValue || f.TimestampUs >= draft.TrimStartUs.Value) &&
                    (!draft.TrimEndUs.HasValue || f.TimestampUs <= draft.TrimEndUs.Value))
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

    private enum BatchExportFrameScope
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
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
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
            string? picked = await AvaloniaFilePickerService.Instance.PickFolderAsync();
            if (!string.IsNullOrWhiteSpace(picked))
                pathBox.Text = picked;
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
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock { Text = ResourceService.GetString("EditPage_ExportDialog_FolderPathLabel"), FontSize = 12, FontWeight = FontWeight.Normal },
                pathRow,
                new TextBlock { Text = ResourceService.GetString("EditPage_ExportDialog_FolderNameLabel"), FontSize = 12, FontWeight = FontWeight.Normal },
                folderNameBox,
                new TextBlock { Text = isZh ? "导出范围" : "Export Scope", FontSize = 12, FontWeight = FontWeight.Normal },
                scopeCombo,
                new TextBlock { Text = ResourceService.GetString("EditPage_ExportDialog_FormatLabel"), FontSize = 12, FontWeight = FontWeight.Normal },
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

        FAContentDialogResult result = await AvaloniaDialogService.Instance.ShowCustomAsync(dialog);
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
