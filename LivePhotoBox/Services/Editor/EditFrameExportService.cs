using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Services.Editor;

/// <summary>
/// Thread-safe cancellation coordinator shared across all editor export sub-services so
/// <see cref="EditExportService.CancelCurrentExport"/> and <see cref="EditExportService.Dispose"/>
/// cleanly cancel any in-flight frame, batch, video, GIF, or asset export.
/// </summary>
internal sealed class ExportCancellationCoordinator : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    internal ActiveExportScope BeginScope(CancellationToken callerToken, CancellationToken workToken)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource next;
        lock (_gate)
        {
            if (_disposed)
            {
                next = CancellationTokenSource.CreateLinkedTokenSource(callerToken, workToken);
                next.Cancel();
                return new ActiveExportScope(this, next, registered: false);
            }

            previous = _activeCts;
            next = CancellationTokenSource.CreateLinkedTokenSource(callerToken, workToken);
            _activeCts = next;
        }

        CancelSafely(previous);
        return new ActiveExportScope(this, next, registered: true);
    }

    internal void CancelCurrent()
    {
        CancellationTokenSource? current;
        lock (_gate)
        {
            current = _activeCts;
            _activeCts = null;
        }

        CancelSafely(current);
    }

    private void EndScope(CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_activeCts, cts))
                _activeCts = null;
        }

        cts.Dispose();
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts == null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? current;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            current = _activeCts;
            _activeCts = null;
        }

        CancelSafely(current);
    }

    internal readonly struct ActiveExportScope : IDisposable
    {
        private readonly ExportCancellationCoordinator _owner;
        private readonly CancellationTokenSource _cts;
        private readonly bool _registered;

        internal ActiveExportScope(ExportCancellationCoordinator owner, CancellationTokenSource cts, bool registered)
        {
            _owner = owner;
            _cts = cts;
            _registered = registered;
        }

        internal CancellationToken Token => _cts.Token;

        public void Dispose()
        {
            if (_registered)
                _owner.EndScope(_cts);
            else
                _cts.Dispose();
        }
    }
}

/// <summary>
/// Editor single-frame and batch-frame export service.
/// </summary>
public sealed class EditFrameExportService
{
    private readonly IEditorDialogService _dialogs;
    private readonly ExportCancellationCoordinator _cancellation;

    public EditFrameExportService(IEditorDialogService? dialogs = null)
        : this(dialogs ?? AvaloniaEditorDialogService.Instance, new ExportCancellationCoordinator())
    {
    }

    internal EditFrameExportService(IEditorDialogService dialogs, ExportCancellationCoordinator cancellation)
    {
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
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
        string baseName = Path.GetFileNameWithoutExtension(primaryPath ?? "photo");
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "photo";

        string suggestedName;
        if (frame == null)
            suggestedName = $"{baseName}_cover";
        else if (frame.IsStillPhoto)
            suggestedName = frame.FrameIndex >= 0 ? $"{baseName}_frame{frame.FrameIndex + 1}" : $"{baseName}_still";
        else if (frame.IsOriginalPhoto)
            suggestedName = $"{baseName}_original";
        else
            suggestedName = frame.FrameIndex >= 0 ? $"{baseName}_frame{frame.FrameIndex + 1}" : $"{baseName}_frame";

        string? targetPath = explicitTargetPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = await FilePickerService.Instance.SaveFileAsync(
                suggestedName + ".jpg",
                ResourceService.GetString("EditPage_ExportFrame.Text"),
                [
                    new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterJpeg")) { Patterns = ["*.jpg", "*.jpeg"] },
                    new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterHeic")) { Patterns = ["*.heic"] }
                ]);
        }

        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        if (EditExportService.HasConflictingSourcePath(targetPath, doc, draft, playableVideoPath))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardSourceOverwrite"));
            return;
        }

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportFrame");
        if (lease == null)
            return;

        using var activeScope = _cancellation.BeginScope(cancellationToken, work.Token);
        CancellationToken token = activeScope.Token;

        using var insights = LocalInsights.Begin("ExportFrame", selection: "Explicit");
        var sw = Stopwatch.StartNew();
        string source = doc.SourceProtocol.ToString();
        string? camera = EditExportService.ResolveExportCamera(doc, draft);
        progress.NotifyBegin(ResourceService.GetString("EditPage_ExportCurrentFrameInProgress"));
        string? outputDir = Path.GetDirectoryName(targetPath);

        try
        {
            await ExportFrameFileAsync(doc, draft, frame, playableVideoPath, targetPath, positionMapping, token)
                .ConfigureAwait(false);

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
            progress.NotifyFailure(
                ResourceService.GetString("EditPage_ExportCurrentFrameFailed"),
                ResourceService.GetString("EditPage_ExportCancelled"),
                outputDir);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EditExportService.RecordExportFailure("ExportFrame", ex, source, camera, sw.ElapsedMilliseconds);
            LogService.FileOp($"ExportCurrentFrame failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportCurrentFrameFailed"), ex.Message, outputDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    internal async Task ExportFrameFileAsync(
        EditDocument doc,
        EditDraftState draft,
        TimelineFrame? frame,
        string? playableVideoPath,
        string targetPath,
        TimelinePositionMapping? positionMapping,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(draft);
        token.ThrowIfCancellationRequested();

        string? effectiveVideoPath = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath)
            ? draft.ReplacedVideoPath
            : (!string.IsNullOrWhiteSpace(playableVideoPath)
                ? playableVideoPath
                : draft.ExternalVideoSource);

        if (EditExportService.HasConflictingSourcePath(targetPath, doc, draft, playableVideoPath) ||
            (!string.Equals(effectiveVideoPath, playableVideoPath, StringComparison.OrdinalIgnoreCase) &&
             EditExportService.HasConflictingSourcePath(targetPath, doc, draft, effectiveVideoPath)))
        {
            throw new InvalidOperationException(ResourceService.GetString("EditPage_GuardSourceOverwrite"));
        }

        string? primaryPath = doc.PrimaryPath;
        bool isVideoDoc = doc.MediaKind == EditMediaKind.Video;

        string targetExt = Path.GetExtension(targetPath);
        if (string.IsNullOrWhiteSpace(targetExt))
            targetExt = ".jpg";
        ImageContainer targetContainer = targetExt.Equals(".heic", StringComparison.OrdinalIgnoreCase)
            ? ImageContainer.Heic
            : ImageContainer.Jpeg;

        string? metadataSource = !isVideoDoc && !string.IsNullOrWhiteSpace(primaryPath) && File.Exists(primaryPath)
            ? primaryPath
            : null;

        if (positionMapping is { } mapped)
        {
            if (mapped.Clip.DisplayImagePath is { Length: > 0 } mappedImagePath && File.Exists(mappedImagePath))
            {
                await ExportStaticImageWithDraftTransformsAsync(mappedImagePath, targetPath, doc, draft, token)
                    .ConfigureAwait(false);
            }
            else if (mapped.Clip.Kind == TimelineClipKind.ExternalVideo &&
                     !string.IsNullOrWhiteSpace(mapped.Clip.AssetPath) && File.Exists(mapped.Clip.AssetPath))
            {
                await ExtractAndPublishVideoFrameAsync(
                    mapped.Clip.AssetPath,
                    Math.Max(0L, mapped.SourceUs),
                    targetFrameIndex: -1,
                    metadataSource,
                    targetContainer,
                    targetExt,
                    targetPath,
                    doc,
                    draft,
                    token).ConfigureAwait(false);
            }
            else if (mapped.Clip.Kind == TimelineClipKind.FreezeFrame &&
                     mapped.Clip.Original is { Kind: TimelineClipKind.ExternalVideo } extOrig &&
                     !string.IsNullOrWhiteSpace(mapped.Clip.AssetPath) && File.Exists(mapped.Clip.AssetPath))
            {
                await ExtractAndPublishVideoFrameAsync(
                    mapped.Clip.AssetPath,
                    Math.Max(0L, extOrig.Start),
                    targetFrameIndex: -1,
                    metadataSource,
                    targetContainer,
                    targetExt,
                    targetPath,
                    doc,
                    draft,
                    token).ConfigureAwait(false);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(effectiveVideoPath) || !File.Exists(effectiveVideoPath))
                    throw new FileNotFoundException("Playable motion video source was not found.");

                long ptsUs = frame?.TimestampUs ?? mapped.SourceUs;
                int frameIdx = frame?.FrameIndex ?? mapped.SourceFrameIndex;
                await ExtractAndPublishVideoFrameAsync(
                    effectiveVideoPath,
                    ptsUs,
                    frameIdx,
                    metadataSource,
                    targetContainer,
                    targetExt,
                    targetPath,
                    doc,
                    draft,
                    token).ConfigureAwait(false);
            }
        }
        else
        {
            EditCoverSelection effectiveCover = draft.ResolveEffectiveCoverSelection();
            TimelineVideoClip? coverClip = ResolveCoverClip(draft, effectiveCover);
            bool frameMatchesCover = frame == null || DoesFrameMatchCover(frame, effectiveCover, draft);
            bool isOppoOriginalStillRequest = doc.SourceProtocol == SourceProtocol.OppoLivePhoto &&
                                              frame is { IsOriginalPhoto: true } &&
                                              !draft.SelectedCoverFrameIndex.HasValue &&
                                              effectiveCover.Kind == EditCoverSourceKind.OriginalStill;

            // Case 1: Replaced cover image override (when exporting cover directly with frame == null)
            if (frame == null && TryResolveReplacedCoverPath(draft, effectiveCover, out string? replacedCoverPath))
            {
                await ExportStaticImageWithDraftTransformsAsync(replacedCoverPath!, targetPath, doc, draft, token)
                    .ConfigureAwait(false);
            }
            // Case 2: Cover clip DisplayImagePath (FrameImagePath / HeldImagePath / ExternalImage) or CoverSelection.ImagePath
            else if (frameMatchesCover &&
                     effectiveCover.Kind == EditCoverSourceKind.TimelineFrame &&
                     TryResolveCoverTimelineImagePath(effectiveCover, coverClip, out string? coverTimelineImg))
            {
                await ExportStaticImageWithDraftTransformsAsync(coverTimelineImg!, targetPath, doc, draft, token)
                    .ConfigureAwait(false);
            }
            // Case 3: Timeline clip FrameImagePath matching the requested frame
            else if (!isOppoOriginalStillRequest &&
                     frame != null &&
                     TryResolveMatchingClipImagePath(draft, frame, out string? clipFrameImagePath))
            {
                await ExportStaticImageWithDraftTransformsAsync(clipFrameImagePath!, targetPath, doc, draft, token)
                    .ConfigureAwait(false);
            }
            // Case 5: External video clip selected as cover via CoverSelection / SelectedCoverClipId
            else if (frameMatchesCover &&
                     TryResolveCoverExternalVideo(effectiveCover, coverClip, frame, out string? extCoverVideoPath, out long extCoverPtsUs))
            {
                await ExtractAndPublishVideoFrameAsync(
                    extCoverVideoPath!,
                    extCoverPtsUs,
                    targetFrameIndex: -1,
                    metadataSource,
                    targetContainer,
                    targetExt,
                    targetPath,
                    doc,
                    draft,
                    token).ConfigureAwait(false);
            }
            // Case 6: OPPO Original still photo
            else if (isOppoOriginalStillRequest &&
                     !string.IsNullOrWhiteSpace(primaryPath) && File.Exists(primaryPath))
            {
                using var prepared = await EditExportService.PrepareOriginalPhotoSourceAsync(primaryPath, token)
                    .ConfigureAwait(false);
                await ExportStaticImageWithDraftTransformsAsync(prepared.Path, targetPath, doc, draft, token)
                    .ConfigureAwait(false);
            }
            // Case 7: Source still frame (unchanged cover on photo / live photo / image sequence)
            else if (!isVideoDoc && frame == null && effectiveCover.Kind == EditCoverSourceKind.OriginalStill)
            {
                string? stillPath = doc.MediaKind == EditMediaKind.ImageSequence &&
                                    draft.VideoClips.FirstOrDefault(c =>
                                        c.DisplayImagePath is { Length: > 0 } && File.Exists(c.DisplayImagePath))?.DisplayImagePath is { } firstClipImg
                    ? firstClipImg
                    : primaryPath;

                if (string.IsNullOrWhiteSpace(stillPath) || !File.Exists(stillPath))
                    throw new FileNotFoundException("Source image file was not found.", stillPath);

                await ExportStaticImageWithDraftTransformsAsync(stillPath, targetPath, doc, draft, token)
                    .ConfigureAwait(false);
            }
            // Case 8: Video frame -> Native full-resolution single-frame extraction
            else
            {
                if (string.IsNullOrWhiteSpace(effectiveVideoPath) || !File.Exists(effectiveVideoPath))
                    throw new FileNotFoundException("Playable motion video source was not found.");

                long ptsUs = frame?.TimestampUs ?? effectiveCover.SourceUs ?? 0L;
                int frameIdx = frame?.FrameIndex ?? effectiveCover.SourceFrameIndex ?? 0;
                await ExtractAndPublishVideoFrameAsync(
                    effectiveVideoPath,
                    ptsUs,
                    frameIdx,
                    metadataSource,
                    targetContainer,
                    targetExt,
                    targetPath,
                    doc,
                    draft,
                    token).ConfigureAwait(false);
            }
        }

        if (!File.Exists(targetPath) || new FileInfo(targetPath).Length == 0)
            throw new IOException($"Exported frame file was not created: '{Path.GetFileName(targetPath)}'.");
    }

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
        ExportBatchFramesAsync(
            doc,
            draft,
            frames,
            playableVideoPath,
            progress,
            selectedFrameIndices,
            selection: null,
            explicitExportDir,
            explicitFormatExt,
            cancellationToken);

    internal async Task ExportBatchFramesAsync(
        EditDocument? doc,
        EditDraftState draft,
        IReadOnlyList<TimelineFrame> frames,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        IReadOnlySet<int>? selectedFrameIndices,
        EditExportService.FrameSliceSelection? selection,
        string? explicitExportDir = null,
        string explicitFormatExt = ".jpg",
        CancellationToken cancellationToken = default,
        EditExportService.BatchExportFrameScope? explicitScope = null)
    {
        // Preserve the pre-replacement playable video path so AllRawFrames can export original frames.
        string? originalPlayableVideoPath = playableVideoPath;
        bool isImageSeqOrStatic = doc != null && draft.UsesImageSequence(doc);
        bool hasOriginalImageSeq = doc is { MediaKind: EditMediaKind.ImageSequence, SequenceImagePaths.Count: > 0 };
        string? activeVideoPath = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath)
            ? draft.ReplacedVideoPath
            : (!string.IsNullOrWhiteSpace(originalPlayableVideoPath)
                ? originalPlayableVideoPath
                : draft.ExternalVideoSource);

        bool hasActiveVideo = !string.IsNullOrWhiteSpace(activeVideoPath) && File.Exists(activeVideoPath);
        bool hasOriginalVideo = !string.IsNullOrWhiteSpace(originalPlayableVideoPath) && File.Exists(originalPlayableVideoPath);

        if (doc == null ||
            (frames.Count == 0 && !hasOriginalImageSeq) ||
            (!isImageSeqOrStatic && !hasOriginalImageSeq && !hasActiveVideo && !hasOriginalVideo))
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
        EditExportService.BatchExportFrameScope scope = selection == null
            ? EditExportService.BatchExportFrameScope.ActiveEditedFrames
            : EditExportService.BatchExportFrameScope.SelectedFramesOnly;

        if (!string.IsNullOrWhiteSpace(explicitExportDir))
        {
            exportDir = explicitExportDir;
            formatExt = explicitFormatExt;
            scope = explicitScope ?? scope;
        }
        else
        {
            int originalCount = OriginalFrameImages(doc, draft).Count;
            int totalRawCount = originalCount > 0 ? originalCount : frames.Count;
            var eval = draft.Evaluate(doc);
            bool hasEdits = eval.HasTrimChange || eval.HasFrameEdits;
            int activeEstimate = EstimateLightweightActiveFrameCount(doc, frames, draft);

            EditorBatchFrameExportRequest? opts = await _dialogs.ShowExportAllFramesDialogAsync(
                defaultFolderName: baseName,
                defaultParentDir: defaultParent,
                totalFrames: totalRawCount,
                activeFrames: activeEstimate,
                selectedFrames: selectedCount,
                hasEdits: hasEdits,
                hasSelection: selectedCount >= 2,
                ct: cancellationToken);
            if (opts == null)
                return;

            exportDir = EditExportService.GetUniqueFolderPath(opts.ParentDirectory, opts.OutputSubfolderName);
            formatExt = opts.FormatExtension;
            scope = MapDialogScope(opts.Scope);
        }

        string? effectiveVideoPath = ResolveBatchVideoPath(doc, draft, scope, originalPlayableVideoPath, activeVideoPath);

        List<BatchFrameExportItem> exportItems =
            scope == EditExportService.BatchExportFrameScope.SelectedFramesOnly && selection != null
                ? BuildSelectedFrameItems(selection, frames, baseName, formatExt)
                : BuildBatchExportItems(doc, frames, draft, scope, selectedFrameIndices, baseName, formatExt);

        if (scope == EditExportService.BatchExportFrameScope.SelectedFramesOnly &&
            (exportItems.Count == 0 || exportItems.Count != selectedCount))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_ExportSelectedFramesUnavailable"));
            return;
        }

        if (exportItems.Count == 0)
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_ExportNoFramesAvailable"));
            return;
        }

        if (exportItems.Any(i => i.Kind == BatchFrameExportItemKind.SourceVideoFrame) &&
            (string.IsNullOrWhiteSpace(effectiveVideoPath) || !File.Exists(effectiveVideoPath)))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
            return;
        }

        // Preserve user's camera privacy intent for Insights, while exporting original raw frames without edits.
        EditDraftState privacyDraft = draft;
        EditDraftState exportDraft = scope == EditExportService.BatchExportFrameScope.AllRawFrames
            ? EditDraftState.CreateInitial(doc)
            : draft;

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportFrames");
        if (lease == null)
            return;

        using var activeScope = _cancellation.BeginScope(cancellationToken, work.Token);
        CancellationToken token = activeScope.Token;

        using var insights = LocalInsights.Begin("ExportFrames", selection: "Explicit");
        string source = doc.SourceProtocol.ToString();
        string? camera = EditExportService.ResolveExportCamera(doc, privacyDraft);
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

            exportDraft.ValidateAssets(doc);
            using var workspace = EditExportService.CreateExportWorkspace(token);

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
                        await ExportStaticImageWithDraftTransformsAsync(item.AssetPath, finalPath, doc, exportDraft, token)
                            .ConfigureAwait(false);
                    }
                    else if (item.Kind == BatchFrameExportItemKind.ExternalVideoFrame &&
                             !string.IsNullOrWhiteSpace(item.AssetPath) && File.Exists(item.AssetPath))
                    {
                        string staged = workspace.AllocateFilePath($"extf{seqIdx}", formatExt);
                        var attempt = await EditExportService.ExtractVideoFrameAsync(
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

                        string publishSource = await ApplyDraftImageEditsIfNeededAsync(staged, doc, exportDraft, workspace, token)
                            .ConfigureAwait(false);
                        await EditExportService.PublishCopySafeAsync(
                            publishSource, finalPath, MediaArtifactKind.PrimaryImage, overwrite: false, token)
                            .ConfigureAwait(false);
                    }
                    else if (item.SourceFrame is { } frame)
                    {
                        if (string.IsNullOrWhiteSpace(effectiveVideoPath))
                            throw new FileNotFoundException("Playable motion video source was not found.");

                        string staged = workspace.AllocateFilePath($"f{seqIdx}_{frame.FrameIndex}", formatExt);
                        var attempt = await EditExportService.ExtractVideoFrameAsync(
                            effectiveVideoPath,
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

                        string publishSource = await ApplyDraftImageEditsIfNeededAsync(staged, doc, exportDraft, workspace, token)
                            .ConfigureAwait(false);
                        await EditExportService.PublishCopySafeAsync(
                            publishSource, finalPath, MediaArtifactKind.PrimaryImage, overwrite: false, token)
                            .ConfigureAwait(false);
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
                    EditExportService.RecordExportFailure("ExportFrames", ex, source, camera, itemSw.ElapsedMilliseconds);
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
                    firstError ?? ResourceService.Format("EditPage_ExportAllFramesPartialFmt", succeeded, exportItems.Count),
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
            progress.NotifyFailure(
                ResourceService.GetString("EditPage_ExportAllFramesFailed"),
                ResourceService.GetString("EditPage_ExportCancelled"),
                exportDir);
        }
        catch (Exception ex)
        {
            EditExportService.RecordExportFailure("ExportFrames", ex, source, camera);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportAllFramesFailed"), ex.Message, exportDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    private static EditExportService.BatchExportFrameScope MapDialogScope(EditorBatchFrameExportScope scope) =>
        scope switch
        {
            EditorBatchFrameExportScope.AllRawFrames => EditExportService.BatchExportFrameScope.AllRawFrames,
            EditorBatchFrameExportScope.SelectedFrames => EditExportService.BatchExportFrameScope.SelectedFramesOnly,
            _ => EditExportService.BatchExportFrameScope.ActiveEditedFrames
        };

    private static string? ResolveBatchVideoPath(
        EditDocument doc,
        EditDraftState draft,
        EditExportService.BatchExportFrameScope scope,
        string? originalPlayableVideoPath,
        string? activeVideoPath)
    {
        if (scope != EditExportService.BatchExportFrameScope.AllRawFrames)
            return activeVideoPath;

        bool passedIsReplaced = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath) &&
                                !string.IsNullOrWhiteSpace(originalPlayableVideoPath) &&
                                SourceFileOverwriteGuard.IsSameFile(originalPlayableVideoPath, draft.ReplacedVideoPath);

        if (!passedIsReplaced && !string.IsNullOrWhiteSpace(originalPlayableVideoPath) && File.Exists(originalPlayableVideoPath))
            return originalPlayableVideoPath;

        if (doc.MediaKind == EditMediaKind.Video && File.Exists(doc.PrimaryPath))
            return doc.PrimaryPath;

        if (!string.IsNullOrWhiteSpace(doc.MotionPath) && File.Exists(doc.MotionPath))
            return doc.MotionPath;

        return originalPlayableVideoPath;
    }

    private static int EstimateLightweightActiveFrameCount(
        EditDocument doc,
        IReadOnlyList<TimelineFrame> frames,
        EditDraftState draft)
    {
        if (draft.VideoClips.Any(c => c.Kind == TimelineClipKind.ExternalVideo))
            return 0;

        if (draft.HasModifiedTimelineClips(doc) || draft.UsesImageSequence(doc))
        {
            return BuildBatchExportItems(
                doc,
                frames,
                draft,
                EditExportService.BatchExportFrameScope.ActiveEditedFrames,
                selectedFrameIndices: null,
                baseName: "frame",
                formatExt: ".jpg").Count;
        }

        return FilterFramesByExportScope(
            frames,
            EditExportService.BatchExportFrameScope.ActiveEditedFrames,
            selectedFrameIndices: null).Count;
    }

    private static async Task ExtractAndPublishVideoFrameAsync(
        string videoPath,
        long ptsUs,
        int targetFrameIndex,
        string? metadataSource,
        ImageContainer targetContainer,
        string targetExt,
        string targetPath,
        EditDocument doc,
        EditDraftState draft,
        CancellationToken token)
    {
        using var workspace = EditExportService.CreateExportWorkspace(token);
        string stagedPath = workspace.AllocateFilePath("native-frame", targetExt);

        var attempt = await EditExportService.ExtractVideoFrameAsync(
            videoPath,
            stagedPath,
            targetContainer,
            targetPtsUs: ptsUs,
            targetFrameIndex: targetFrameIndex,
            metadataSourceImagePath: metadataSource,
            maxDimension: 0,
            quality: 95,
            token: token).ConfigureAwait(false);

        if (!attempt.Succeeded)
            throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Native frame extraction failed.");

        string publishSource = await ApplyDraftImageEditsIfNeededAsync(stagedPath, doc, draft, workspace, token)
            .ConfigureAwait(false);
        await EditExportService.PublishCopySafeAsync(
            publishSource, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token)
            .ConfigureAwait(false);
    }

    private static TimelineVideoClip? ResolveCoverClip(EditDraftState draft, EditCoverSelection effectiveCover)
    {
        Guid? coverClipId = effectiveCover.ClipId ?? draft.SelectedCoverClipId;
        if (coverClipId is Guid cid)
        {
            var matchedById = draft.VideoClips.FirstOrDefault(c => c.ClipId == cid);
            if (matchedById != null)
                return matchedById;
        }

        if (effectiveCover.OccurrenceId is Guid occId)
            return draft.VideoClips.FirstOrDefault(c => c.OccurrenceId == occId);

        return null;
    }

    private static bool DoesFrameMatchCover(TimelineFrame frame, EditCoverSelection effectiveCover, EditDraftState draft)
    {
        if (frame.IsOriginalPhoto && effectiveCover.Kind == EditCoverSourceKind.OriginalStill)
            return false;
        if (effectiveCover.SourceFrameIndex is int coverIdx)
            return frame.FrameIndex == coverIdx;
        if (draft.SelectedCoverFrameIndex is int legacyIdx)
            return frame.FrameIndex == legacyIdx;
        if (effectiveCover.SourceUs is long coverUs)
            return frame.TimestampUs == coverUs;
        if (draft.SelectedCoverTimestampUs is long legacyUs)
            return frame.TimestampUs == legacyUs;
        return true;
    }

    private static bool TryResolveReplacedCoverPath(
        EditDraftState draft,
        EditCoverSelection effectiveCover,
        out string? imagePath)
    {
        string? candidate = !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath)
            ? draft.ReplacedCoverPath
            : (effectiveCover is { Kind: EditCoverSourceKind.ExternalImage, ImagePath.Length: > 0 }
                ? effectiveCover.ImagePath
                : null);

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            imagePath = candidate;
            return true;
        }

        imagePath = null;
        return false;
    }

    private static bool TryResolveCoverTimelineImagePath(
        EditCoverSelection effectiveCover,
        TimelineVideoClip? coverClip,
        out string? imagePath)
    {
        string? candidate = coverClip?.DisplayImagePath
            ?? (effectiveCover.ImagePath is { Length: > 0 } ? effectiveCover.ImagePath : null);

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            imagePath = candidate;
            return true;
        }

        imagePath = null;
        return false;
    }

    private static bool TryResolveMatchingClipImagePath(
        EditDraftState draft,
        TimelineFrame frame,
        out string? imagePath)
    {
        imagePath = null;
        if (draft.VideoClips.Count == 0)
            return false;

        foreach (var clip in draft.VideoClips)
        {
            if (clip.FrameImagePath is not { Length: > 0 } frameImg || !File.Exists(frameImg))
                continue;

            if (clip.Kind == TimelineClipKind.FreezeFrame &&
                frame.FrameIndex >= 0 &&
                clip.FreezeSourceFrameIndex == frame.FrameIndex)
            {
                imagePath = frameImg;
                return true;
            }

            if (clip.Kind == TimelineClipKind.VideoSource &&
                frame.TimestampUs >= clip.SourceStartUs &&
                frame.TimestampUs < clip.SourceEndUs)
            {
                imagePath = frameImg;
                return true;
            }
        }

        return false;
    }

    private static bool TryResolveCoverExternalVideo(
        EditCoverSelection effectiveCover,
        TimelineVideoClip? coverClip,
        TimelineFrame? frame,
        out string? videoPath,
        out long ptsUs)
    {
        string? candidate = coverClip is { Kind: TimelineClipKind.ExternalVideo, AssetPath.Length: > 0 }
            ? coverClip.AssetPath
            : (!string.IsNullOrWhiteSpace(effectiveCover.ExternalVideoPath)
                ? effectiveCover.ExternalVideoPath
                : null);

        if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
        {
            videoPath = candidate;
            ptsUs = Math.Max(0L, frame?.TimestampUs ?? effectiveCover.SourceUs ?? coverClip?.SourceStartUs ?? 0L);
            return true;
        }

        videoPath = null;
        ptsUs = 0L;
        return false;
    }

    private static async Task ExportStaticImageAsync(string sourcePath, string targetPath, CancellationToken token)
    {
        string srcExt = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (srcExt is not (".jpg" or ".jpeg" or ".heic" or ".heif"))
        {
            using var ws = EditExportService.CreateExportWorkspace(token);
            string targetExt = Path.GetExtension(targetPath);
            if (string.IsNullOrWhiteSpace(targetExt))
                targetExt = ".jpg";
            string staged = ws.AllocateFilePath("wic-image-conv", targetExt);
            var attempt = await NativeMediaService.TryEditImageAsync(sourcePath, staged, new NativeMediaService.EditImageOptions
            {
                RotationDegrees = 0,
                FlipHorizontal = false,
                Quality = 92
            }, token).ConfigureAwait(false);
            if (!attempt.Succeeded)
                throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Native image conversion failed.");
            await EditExportService.PublishCopySafeAsync(staged, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token)
                .ConfigureAwait(false);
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

        using var workspace = EditExportService.CreateExportWorkspace(token);
        string ext = Path.GetExtension(targetPath);
        if (string.IsNullOrWhiteSpace(ext))
            ext = ".jpg";
        string convertedPath = workspace.AllocateFilePath("static-conv", ext);
        await ExportStaticImageAsync(sourcePath, convertedPath, token).ConfigureAwait(false);
        string transformed = await ApplyDraftImageEditsIfNeededAsync(convertedPath, doc, draft, workspace, token)
            .ConfigureAwait(false);
        await EditExportService.PublishCopySafeAsync(transformed, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token)
            .ConfigureAwait(false);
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
        EditExportService.FrameSliceSelection selection,
        IReadOnlyList<TimelineFrame> frames,
        string baseName,
        string formatExt)
    {
        // Grid indices identify occurrences in the edited timeline. A source frame can appear more than once.
        var items = new List<BatchFrameExportItem>(selection.Indices.Length);
        foreach (int index in selection.Indices)
        {
            if ((uint)index >= (uint)selection.Slices.Count)
                return [];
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
        if (doc.MediaKind == EditMediaKind.ImageSequence && doc.SequenceImagePaths.Count > 0)
            return doc.SequenceImagePaths;
        if (draft.ReplacedVideoPath != null)
            return [];
        if (doc.MediaKind == EditMediaKind.Photo && draft.UsesImageSequence(doc))
            return draft.VideoClips
                .Where(c => !string.IsNullOrWhiteSpace(c.AssetPath))
                .Select(c => c.AssetPath!)
                .ToArray();
        return [];
    }

    private static List<BatchFrameExportItem> BuildBatchExportItems(
        EditDocument doc,
        IReadOnlyList<TimelineFrame> allFrames,
        EditDraftState draft,
        EditExportService.BatchExportFrameScope scope,
        IReadOnlySet<int>? selectedFrameIndices,
        string baseName,
        string formatExt)
    {
        if (scope == EditExportService.BatchExportFrameScope.AllRawFrames &&
            OriginalFrameImages(doc, draft) is { Count: > 0 } images)
        {
            return images.Select((path, i) => new BatchFrameExportItem(
                BatchFrameExportItemKind.StaticImage,
                $"{baseName}_frame_{i + 1:D3}{formatExt}",
                null,
                path,
                0L,
                -1)).ToList();
        }

        if (scope == EditExportService.BatchExportFrameScope.ActiveEditedFrames &&
            (draft.HasModifiedTimelineClips(doc) ||
             draft.UsesImageSequence(doc) ||
             (doc.MediaKind == EditMediaKind.ImageSequence && draft.ReplacedVideoPath is null)))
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
                        $"{baseName}_frame_{seq:D3}{formatExt}",
                        null,
                        imagePath,
                        0L,
                        -1));
                    continue;
                }

                switch (vc.Kind)
                {
                    case TimelineClipKind.VideoSource:
                    {
                        var matched = allFrames.Where((f, i) => IntersectsFrame(
                            f.TimestampUs,
                            i + 1 < allFrames.Count ? allFrames[i + 1].TimestampUs : vc.SourceDurationUs,
                            vc.SourceStartUs,
                            vc.SourceEndUs));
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
                            catch
                            {
                            }

                            if (extPts != null)
                            {
                                bool anyAdded = false;
                                for (int i = 0; i < extPts.Length; i++)
                                {
                                    if (IntersectsFrame(
                                            extPts[i],
                                            i + 1 < extPts.Length ? extPts[i + 1] : vc.SourceDurationUs,
                                            vc.SourceStartUs,
                                            vc.SourceEndUs))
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

        IReadOnlyList<TimelineFrame> targetFrames = FilterFramesByExportScope(allFrames, scope, selectedFrameIndices);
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
        EditExportService.BatchExportFrameScope scope,
        IReadOnlySet<int>? selectedFrameIndices)
    {
        if (scope == EditExportService.BatchExportFrameScope.SelectedFramesOnly &&
            selectedFrameIndices is { Count: > 0 })
        {
            return allFrames.Where(f => selectedFrameIndices.Contains(f.FrameIndex)).ToList();
        }

        return allFrames;
    }
}
