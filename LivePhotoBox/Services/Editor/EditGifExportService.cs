using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Services.Editor;

/// <summary>
/// Optional extension implemented by single-file-aware progress notifiers to receive the exact saved output file path.
/// </summary>
internal interface IEditSingleFileExportProgressNotifier : IEditExportProgressNotifier
{
    void NotifyComplete(string completionText, string? outputDir, string? outputFilePath);
}

/// <summary>
/// Editor GIF animation sampling and encoding service.
/// </summary>
public sealed class EditGifExportService
{
    private const long BatchTimestampToleranceUs = 25_000L;

    private readonly IEditorDialogService _dialogs;
    private readonly ExportCancellationCoordinator _cancellation;

    public EditGifExportService(IEditorDialogService? dialogs = null)
        : this(dialogs ?? AvaloniaEditorDialogService.Instance, new ExportCancellationCoordinator())
    {
    }

    internal EditGifExportService(IEditorDialogService dialogs, ExportCancellationCoordinator cancellation)
    {
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
    }

    private readonly record struct GifSampleStep(
        string? StaticImagePath,
        string? VideoPath,
        long PtsUs,
        int FrameIdx,
        long DurationUs);

    public async Task ExportGifAsync(
        EditDocument? doc,
        EditDraftState draft,
        IReadOnlyList<TimelineFrame> frames,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        EditExportService.GifExportOptions? explicitOptions = null,
        CancellationToken cancellationToken = default)
    {
        bool isImageOnly = doc != null && IsImageOnlyForGif(doc, draft);
        string? effectiveVideoPath = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath)
            ? draft.ReplacedVideoPath
            : (!string.IsNullOrWhiteSpace(playableVideoPath)
                ? playableVideoPath
                : draft.ExternalVideoSource);

        if (doc == null || (!isImageOnly && (string.IsNullOrWhiteSpace(effectiveVideoPath) || !File.Exists(effectiveVideoPath))))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
            return;
        }

        EditExportService.GifExportOptions? options = explicitOptions;
        if (options == null)
        {
            int frameCount = draft.VideoClips.Count > 0 ? draft.VideoClips.Count : doc.SequenceImagePaths.Count;
            long durationUs = draft.VideoClips.Count > 0 ? draft.VideoClips.Sum(c => c.DurationUs) : doc.DurationUs;
            bool supportsPreserve = isImageOnly || draft.VideoClips.Any(c => c.HasCustomTime || c.IsStatic);
            EditorGifExportOptions? dialogOptions = await _dialogs.ShowExportGifDialogAsync(
                isImageOnly,
                frameCount,
                durationUs,
                cancellationToken,
                supportsPreserveFrameDurations: supportsPreserve);
            if (dialogOptions == null)
                return;

            options = new EditExportService.GifExportOptions(
                dialogOptions.MaxDimension,
                dialogOptions.PreserveFrameDurations,
                dialogOptions.TargetFps,
                dialogOptions.LoopForever,
                dialogOptions.Dither);
        }

        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "animation");
        string? targetPath = explicitTargetPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            targetPath = await FilePickerService.Instance.SaveFileAsync(
                baseName + ".gif",
                ResourceService.GetString("EditPage_ExportGif.Text"),
                [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterGif")) { Patterns = ["*.gif"] }]);
        }

        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        if (EditExportService.HasConflictingSourcePath(targetPath, doc, draft, effectiveVideoPath) ||
            (!string.Equals(playableVideoPath, effectiveVideoPath, StringComparison.OrdinalIgnoreCase) &&
             EditExportService.HasConflictingSourcePath(targetPath, doc, draft, playableVideoPath)))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardSourceOverwrite"));
            return;
        }

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportGif");
        if (lease == null)
            return;

        using var activeScope = _cancellation.BeginScope(cancellationToken, work.Token);
        CancellationToken token = activeScope.Token;

        using var insights = LocalInsights.Begin("ExportGif", selection: "Explicit");
        var sw = Stopwatch.StartNew();
        string source = doc.SourceProtocol.ToString();
        string? camera = EditExportService.ResolveExportCamera(doc, draft);
        progress.NotifyBegin(ResourceService.GetString("EditPage_ExportGifInProgress"));
        string? outputDir = Path.GetDirectoryName(targetPath);

        try
        {
            draft.ValidateAssets(doc);
            using var workspace = EditExportService.CreateExportWorkspace(token);

            int safeFps = Math.Clamp(options.TargetFps, 1, 30);
            long uniformStepUs = Math.Max(33_333L, (long)Math.Round(1_000_000.0 / safeFps));
            uint extractMaxDim = options.MaxDimension > 0 ? options.MaxDimension : 1920u;

            var gifInputs = new List<NativeMediaService.GifFrameInput>();

            if (isImageOnly)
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

                if (gifInputs.Count == 0)
                    throw new InvalidDataException("No valid frames found for GIF export.");

                gifInputs = ApplyGifTiming(gifInputs);
            }
            else
            {
                IReadOnlyList<TimelineVideoClip> clips;
                long probedTotalUs = 0L;
                if (draft.VideoClips.Count > 0)
                {
                    clips = draft.VideoClips;
                }
                else
                {
                    var sourceInfo = await NativeMediaService.TryProbeVideoAsync(effectiveVideoPath!, token).ConfigureAwait(false);
                    probedTotalUs = sourceInfo.Facts is { DurationSeconds: > 0 } facts
                        ? (long)Math.Round(facts.DurationSeconds * 1_000_000.0)
                        : frames.Count > 0 ? frames[^1].TimestampUs + 33_333L : Math.Max(1L, doc.DurationUs);
                    clips = [TimelineVideoClip.CreateSource(0L, probedTotalUs, probedTotalUs)];
                }

                List<GifSampleStep> rawPlan = options.PreserveFrameDurations
                    ? BuildPreservedDurationPlan(doc, clips, frames, effectiveVideoPath!, probedTotalUs, safeFps)
                    : BuildUniformFpsPlan(clips, frames, effectiveVideoPath!, uniformStepUs);

                if (rawPlan.Count == 0)
                    throw new InvalidDataException("No frames available to export as GIF.");

                // Quantize GIF timing to 10 ms boundaries before decoding so dropped high-FPS frames are not extracted.
                var samplePlan = new List<GifSampleStep>(rawPlan.Count);
                foreach (var (index, delayUs) in TimelineProjection.GifTiming(rawPlan.Select(s => s.DurationUs)))
                    samplePlan.Add(rawPlan[index] with { DurationUs = delayUs });

                // Dense selections from the main source can use one identical JPEG decode pass,
                // validated strictly by FrameIndex and timestamp alignment before use.
                var selected = samplePlan
                    .Where(s => s.VideoPath == effectiveVideoPath && s.FrameIdx >= 0)
                    .Select(s => s.FrameIdx)
                    .ToHashSet();

                Dictionary<int, NativeMediaService.TimelineFrameMetadata>? batchByFrameIndex = null;
                if (selected.Count >= 4 && selected.Max() < Math.Min(300, 2L * selected.Count))
                {
                    var attempt = await NativeMediaService.TryExtractVideoTimelineFramesAsync(
                        effectiveVideoPath!,
                        workspace.RootDirectory,
                        extractMaxDim,
                        (uint)selected.Max() + 1,
                        quality: 92,
                        token: token).ConfigureAwait(false);

                    if (attempt.Result == NativeResult.Cancelled)
                        throw attempt.Failure ?? new OperationCanceledException(token);

                    if (attempt.Succeeded && attempt.Frames.Count > 0)
                    {
                        batchByFrameIndex = new Dictionary<int, NativeMediaService.TimelineFrameMetadata>(attempt.Frames.Count);
                        foreach (var entry in attempt.Frames)
                            batchByFrameIndex.TryAdd(entry.FrameIndex, entry);
                    }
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
                    else if (step.VideoPath == effectiveVideoPath &&
                             TryResolveAlignedBatchFramePath(batchByFrameIndex, step.FrameIdx, step.PtsUs, out string? batchPath))
                    {
                        gifInputs.Add(new NativeMediaService.GifFrameInput(batchPath!, step.DurationUs));
                    }
                    else
                    {
                        string stagedFrame = workspace.AllocateFilePath($"gif-frame-{i:D4}", ".jpg");
                        var extAttempt = await EditExportService.ExtractVideoFrameAsync(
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

            await EditExportService.PublishCopySafeAsync(
                stagedGif, targetPath, MediaArtifactKind.PrimaryImage, overwrite: true, token).ConfigureAwait(false);

            sw.Stop();
            LocalInsights.RecordItem(new("ExportGif", null, "Gif", 0, 0, 0,
                Source: source, Images: 1, Camera: camera,
                ActualFormat: LocalInsights.ActualFormat([targetPath]),
                DurationMs: sw.ElapsedMilliseconds));
            LogService.FileOp($"ExportGif -> '{targetPath}' ({gifInputs.Count} frames)", LogLevel.Info);
            string completeText = ResourceService.GetString("EditPage_ExportGifComplete");
            if (progress is IEditSingleFileExportProgressNotifier singleFileProgress)
                singleFileProgress.NotifyComplete(completeText, outputDir, targetPath);
            else
                progress.NotifyComplete(completeText, outputDir);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            LocalInsights.RecordItem(new("ExportGif", null, "Gif", 0, 0, 1,
                Source: source, Camera: camera, DurationMs: sw.ElapsedMilliseconds));
            progress.NotifyFailure(
                ResourceService.GetString("EditPage_ExportGifFailed"),
                ResourceService.GetString("EditPage_ExportCancelled"),
                outputDir);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EditExportService.RecordExportFailure("ExportGif", ex, source, camera, sw.ElapsedMilliseconds);
            LogService.FileOp($"ExportGif failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportGifFailed"), ex.Message, outputDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    private static bool IsImageOnlyForGif(EditDocument doc, EditDraftState draft)
    {
        return draft.VideoClips.Count == 0
            ? doc.MediaKind == EditMediaKind.ImageSequence && draft.ReplacedVideoPath is null
            : draft.VideoClips.All(c => c.DisplayImagePath is { Length: > 0 });
    }

    private static List<NativeMediaService.GifFrameInput> ApplyGifTiming(List<NativeMediaService.GifFrameInput> inputs)
    {
        var adjusted = new List<NativeMediaService.GifFrameInput>(inputs.Count);
        foreach (var (index, delayUs) in TimelineProjection.GifTiming(inputs.Select(g => g.DurationUs)))
            adjusted.Add(inputs[index] with { DurationUs = delayUs });
        return adjusted;
    }

    private static List<GifSampleStep> BuildPreservedDurationPlan(
        EditDocument doc,
        IReadOnlyList<TimelineVideoClip> clips,
        IReadOnlyList<TimelineFrame> frames,
        string playableVideoPath,
        long probedTotalUs,
        int fallbackFps)
    {
        var enrichedClips = EnrichExternalVideoFrameStarts(clips);
        long[] sourceFrameStartUs = frames.Count > 0
            ? frames.Select(f => f.TimestampUs).ToArray()
            : Array.Empty<long>();

        long sourceTotalDurationUs = probedTotalUs > 0L
            ? probedTotalUs
            : (doc.DurationUs > 0L
                ? doc.DurationUs
                : (clips.FirstOrDefault(c => c.Kind == TimelineClipKind.VideoSource)?.SourceDurationUs ??
                   (frames.Count > 0 ? frames[^1].TimestampUs + 33_333L : 0L)));

        double effectiveFps = doc.FrameRate > 1.0 ? doc.FrameRate : fallbackFps;
        var projection = TimelineProjection.Build(enrichedClips, Array.Empty<TimelineAudioClip>());
        var slices = projection.ComputeEffectiveFrameSlices(sourceFrameStartUs, sourceTotalDurationUs, effectiveFps);

        var plan = new List<GifSampleStep>(slices.Count);
        foreach (var slice in slices)
        {
            long durUs = slice.TimelineEndUs - slice.TimelineStartUs;
            if (durUs <= 0L)
                continue;

            var projected = projection.VideoClips[slice.ClipIndex];
            var vc = projected.Clip;

            if (vc.DisplayImagePath is { Length: > 0 } staticPath && File.Exists(staticPath))
            {
                AddOrMergeStep(plan, new GifSampleStep(Path.GetFullPath(staticPath), null, 0L, -1, durUs));
                continue;
            }

            if (vc.Kind == TimelineClipKind.FreezeFrame)
            {
                if (vc.Original is { Kind: TimelineClipKind.ExternalVideo } extOrig &&
                    !string.IsNullOrWhiteSpace(vc.AssetPath) && File.Exists(vc.AssetPath))
                {
                    AddOrMergeStep(plan, new GifSampleStep(null, vc.AssetPath, extOrig.Start, -1, durUs));
                }
                else if (vc.FreezeSourceFrameIndex >= 0)
                {
                    long freezePts = FindFrameByIndex(frames, vc.FreezeSourceFrameIndex)?.TimestampUs ?? 0L;
                    AddOrMergeStep(plan, new GifSampleStep(null, playableVideoPath, freezePts, vc.FreezeSourceFrameIndex, durUs));
                }
                continue;
            }

            if (vc.Kind == TimelineClipKind.ExternalVideo)
            {
                if (string.IsNullOrWhiteSpace(vc.AssetPath) || !File.Exists(vc.AssetPath))
                    throw new FileNotFoundException("Missing video", vc.AssetPath);

                long sourceUs = vc.SourceStartUs + (slice.TimelineStartUs - projected.TimelineStartUs);
                int extFrameIdx = -1;
                if (!vc.ExternalFrameStartUs.IsDefaultOrEmpty)
                {
                    var pts = vc.ExternalFrameStartUs.AsSpan();
                    int match = pts.BinarySearch(sourceUs);
                    extFrameIdx = match >= 0 ? match : Math.Max(0, ~match - 1);
                    sourceUs = pts[extFrameIdx];
                }

                AddOrMergeStep(plan, new GifSampleStep(null, vc.AssetPath, sourceUs, extFrameIdx, durUs));
                continue;
            }

            // VideoSource slice
            if (slice.SourceFrameIndex >= 0 && slice.SourceFrameIndex < frames.Count)
            {
                TimelineFrame tf = frames[slice.SourceFrameIndex];
                AddOrMergeStep(plan, new GifSampleStep(null, playableVideoPath, tf.TimestampUs, tf.FrameIndex, durUs));
            }
            else
            {
                long sourceUs = vc.SourceStartUs + (slice.TimelineStartUs - projected.TimelineStartUs);
                AddOrMergeStep(plan, new GifSampleStep(null, playableVideoPath, sourceUs, -1, durUs));
            }
        }

        return plan;
    }

    private static List<GifSampleStep> BuildUniformFpsPlan(
        IReadOnlyList<TimelineVideoClip> clips,
        IReadOnlyList<TimelineFrame> frames,
        string playableVideoPath,
        long uniformStepUs)
    {
        var plan = new List<GifSampleStep>();
        foreach (var vc in clips)
        {
            if (vc.DurationUs <= 0L)
                continue;

            if (vc.DisplayImagePath is { Length: > 0 } staticPath && File.Exists(staticPath))
            {
                AddOrMergeStep(plan, new GifSampleStep(Path.GetFullPath(staticPath), null, 0L, -1, vc.DurationUs));
                continue;
            }

            if (vc.Kind == TimelineClipKind.FreezeFrame)
            {
                if (vc.Original is { Kind: TimelineClipKind.ExternalVideo } extOrig &&
                    !string.IsNullOrWhiteSpace(vc.AssetPath) && File.Exists(vc.AssetPath))
                {
                    AddOrMergeStep(plan, new GifSampleStep(null, vc.AssetPath, extOrig.Start, -1, vc.DurationUs));
                }
                else if (vc.FreezeSourceFrameIndex >= 0)
                {
                    long freezePts = FindFrameByIndex(frames, vc.FreezeSourceFrameIndex)?.TimestampUs ?? 0L;
                    AddOrMergeStep(plan, new GifSampleStep(null, playableVideoPath, freezePts, vc.FreezeSourceFrameIndex, vc.DurationUs));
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
                long samplePtsUs = t;

                if (vc.Kind == TimelineClipKind.VideoSource && frames.Count > 0)
                {
                    TimelineFrame? matched = FindNearestFrame(frames, t);
                    if (matched != null)
                    {
                        matchedIdx = matched.FrameIndex;
                        samplePtsUs = matched.TimestampUs;
                    }
                }

                AddOrMergeStep(plan, new GifSampleStep(null, videoSrc, samplePtsUs, matchedIdx, durUs));
            }
        }

        return plan;
    }

    private static IReadOnlyList<TimelineVideoClip> EnrichExternalVideoFrameStarts(IReadOnlyList<TimelineVideoClip> clips)
    {
        List<TimelineVideoClip>? updated = null;
        Dictionary<string, ImmutableArray<long>>? probeCache = null;

        for (int i = 0; i < clips.Count; i++)
        {
            var vc = clips[i];
            if (vc.Kind != TimelineClipKind.ExternalVideo ||
                !vc.ExternalFrameStartUs.IsDefaultOrEmpty ||
                string.IsNullOrWhiteSpace(vc.AssetPath) ||
                !File.Exists(vc.AssetPath))
            {
                continue;
            }

            probeCache ??= new Dictionary<string, ImmutableArray<long>>(StringComparer.OrdinalIgnoreCase);
            if (!probeCache.TryGetValue(vc.AssetPath, out var ptsArray))
            {
                ptsArray = ImmutableArray<long>.Empty;
                try
                {
                    using var extSession = NativeVideoFrameSession.TryOpen(vc.AssetPath);
                    if (extSession?.Probe.FramePtsUs is { Length: > 0 } rawPts)
                        ptsArray = ImmutableArray.Create(rawPts);
                }
                catch
                {
                }
                probeCache[vc.AssetPath] = ptsArray;
            }

            if (!ptsArray.IsEmpty)
            {
                updated ??= new List<TimelineVideoClip>(clips);
                updated[i] = vc with { ExternalFrameStartUs = ptsArray };
            }
        }

        return updated ?? clips;
    }

    private static void AddOrMergeStep(List<GifSampleStep> plan, GifSampleStep next)
    {
        if (plan.Count > 0)
        {
            var prev = plan[^1];
            bool sameStatic = prev.StaticImagePath != null &&
                              string.Equals(prev.StaticImagePath, next.StaticImagePath, StringComparison.OrdinalIgnoreCase);
            bool sameVideoFrame = prev.StaticImagePath == null &&
                                  next.StaticImagePath == null &&
                                  prev.FrameIdx >= 0 &&
                                  prev.FrameIdx == next.FrameIdx &&
                                  string.Equals(prev.VideoPath, next.VideoPath, StringComparison.OrdinalIgnoreCase);
            if (sameStatic || sameVideoFrame)
            {
                plan[^1] = prev with { DurationUs = prev.DurationUs + next.DurationUs };
                return;
            }
        }

        plan.Add(next);
    }

    private static bool TryResolveAlignedBatchFramePath(
        Dictionary<int, NativeMediaService.TimelineFrameMetadata>? batchByFrameIndex,
        int targetFrameIdx,
        long targetPtsUs,
        out string? filePath)
    {
        filePath = null;
        if (batchByFrameIndex == null || targetFrameIdx < 0)
            return false;

        if (!batchByFrameIndex.TryGetValue(targetFrameIdx, out var candidate))
            return false;

        if (string.IsNullOrWhiteSpace(candidate.FilePath) || !File.Exists(candidate.FilePath))
            return false;

        if (targetPtsUs >= 0L && Math.Abs(candidate.PtsUs - targetPtsUs) > BatchTimestampToleranceUs)
            return false;

        filePath = candidate.FilePath;
        return true;
    }

    private static TimelineFrame? FindFrameByIndex(IReadOnlyList<TimelineFrame> frames, int frameIndex)
    {
        if (frameIndex < 0 || frames.Count == 0)
            return null;

        if (frameIndex < frames.Count && frames[frameIndex].FrameIndex == frameIndex)
            return frames[frameIndex];

        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].FrameIndex == frameIndex)
                return frames[i];
        }

        return null;
    }

    private static TimelineFrame? FindNearestFrame(IReadOnlyList<TimelineFrame> frames, long ptsUs)
    {
        TimelineFrame? best = null;
        long bestDiff = long.MaxValue;
        for (int i = 0; i < frames.Count; i++)
        {
            long diff = Math.Abs(frames[i].TimestampUs - ptsUs);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = frames[i];
            }
        }

        return best;
    }
}
