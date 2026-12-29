using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.ViewModels;

namespace LivePhotoBox.Services.Editor;

/// <summary>
/// Standalone MP4 / MOV video export service for the editor, maintaining full parity
/// with <see cref="EditSavePipeline"/> for timeline EDL compilation, CanvasFitMode,
/// audio/mixed timelines, CRF quality, and motion video privacy/time metadata.
/// </summary>
public sealed class EditVideoExportService
{
    private const int DefaultExportCrf = 20;

    private readonly ExportCancellationCoordinator _cancellation;

    public EditVideoExportService()
        : this(new ExportCancellationCoordinator())
    {
    }

    internal EditVideoExportService(ExportCancellationCoordinator cancellation)
    {
        _cancellation = cancellation ?? throw new ArgumentNullException(nameof(cancellation));
    }

    internal sealed record VideoExportExecutionInfo(
        VideoContainer TargetContainer,
        bool RemuxUsed,
        bool Reencoded,
        bool HdrDegraded,
        string? SelectedEncoder,
        bool HardwareFallback,
        string? FallbackReason);

    public async Task ExportVideoAsync(
        EditDocument? doc,
        EditDraftState draft,
        string? playableVideoPath,
        IEditExportProgressNotifier progress,
        string? explicitTargetPath = null,
        CancellationToken cancellationToken = default)
    {
        bool isPureImageSeq = doc != null && draft.UsesImageSequence(doc);
        string? resolvedVideoPath = ResolveVideoSourcePath(draft, playableVideoPath);
        if (doc == null || (!isPureImageSeq && (string.IsNullOrWhiteSpace(resolvedVideoPath) || !File.Exists(resolvedVideoPath))))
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
                    new FilePickerFileType(ResourceService.GetString("EditPage_ExportVideoMp4.Text")) { Patterns = ["*.mp4"] },
                    new FilePickerFileType(ResourceService.GetString("EditPage_ExportVideoMov.Text")) { Patterns = ["*.mov"] }
                ]);
        }

        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        if (EditExportService.HasConflictingSourcePath(targetPath, doc, draft, resolvedVideoPath) ||
            (!string.Equals(playableVideoPath, resolvedVideoPath, StringComparison.OrdinalIgnoreCase) &&
             EditExportService.HasConflictingSourcePath(targetPath, doc, draft, playableVideoPath)))
        {
            progress.NotifyGuardError(ResourceService.GetString("EditPage_GuardSourceOverwrite"));
            return;
        }

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("ExportVideo");
        if (lease == null)
            return;

        using var activeScope = _cancellation.BeginScope(cancellationToken, work.Token);
        CancellationToken token = activeScope.Token;

        using var insights = LocalInsights.Begin("ExportVideo", selection: "Explicit");
        var sw = Stopwatch.StartNew();
        string source = doc.SourceProtocol.ToString();
        string? camera = EditExportService.ResolveExportCamera(doc, draft);
        progress.NotifyBegin(ResourceService.GetString("EditPage_ExportVideoInProgress"));
        string? outputDir = Path.GetDirectoryName(targetPath);

        try
        {
            VideoExportExecutionInfo execInfo = await ExportVideoFileAsync(doc, draft, playableVideoPath, targetPath, token)
                .ConfigureAwait(false);

            sw.Stop();
            LocalInsights.RecordItem(new("ExportVideo", null, execInfo.TargetContainer.ToString(), 0, 0, 0,
                Source: source, Videos: 1, Camera: camera,
                ActualFormat: LocalInsights.ActualFormat([targetPath]),
                DurationMs: sw.ElapsedMilliseconds,
                RemuxUsed: execInfo.RemuxUsed,
                Reencoded: execInfo.Reencoded,
                HdrDegraded: execInfo.HdrDegraded,
                HardwareFallback: execInfo.HardwareFallback,
                SelectedEncoder: execInfo.SelectedEncoder,
                FallbackReason: execInfo.FallbackReason));
            LogService.FileOp($"ExportVideo -> '{targetPath}'", LogLevel.Info);
            progress.NotifyComplete(ResourceService.GetString("EditPage_ExportVideoComplete"), outputDir);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            LocalInsights.RecordItem(new("ExportVideo", null, null, 0, 0, 1,
                Source: source, Camera: camera, DurationMs: sw.ElapsedMilliseconds));
            progress.NotifyFailure(
                ResourceService.GetString("EditPage_ExportVideoFailed"),
                ResourceService.GetString("EditPage_ExportCancelled"),
                outputDir);
        }
        catch (Exception ex)
        {
            sw.Stop();
            EditExportService.RecordExportFailure("ExportVideo", ex, source, camera, sw.ElapsedMilliseconds);
            LogService.FileOp($"ExportVideo failed: {ex.Message}", LogLevel.Error, ex);
            progress.NotifyFailure(ResourceService.GetString("EditPage_ExportVideoFailed"), ex.Message, outputDir);
        }
        finally
        {
            progress.NotifyFinalize();
        }
    }

    internal async Task<VideoExportExecutionInfo> ExportVideoFileAsync(
        EditDocument doc,
        EditDraftState draft,
        string? playableVideoPath,
        string targetPath,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(draft);
        token.ThrowIfCancellationRequested();

        bool isPureImageSeq = draft.UsesImageSequence(doc);
        string? resolvedVideoPath = ResolveVideoSourcePath(draft, playableVideoPath);
        if (!isPureImageSeq && (string.IsNullOrWhiteSpace(resolvedVideoPath) || !File.Exists(resolvedVideoPath)))
            throw new FileNotFoundException("Playable motion video source was not found.", resolvedVideoPath);

        if (EditExportService.HasConflictingSourcePath(targetPath, doc, draft, resolvedVideoPath) ||
            (!string.Equals(playableVideoPath, resolvedVideoPath, StringComparison.OrdinalIgnoreCase) &&
             EditExportService.HasConflictingSourcePath(targetPath, doc, draft, playableVideoPath)))
        {
            throw new InvalidOperationException(ResourceService.GetString("EditPage_GuardSourceOverwrite"));
        }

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
        using var conversionWorkspace = EditExportService.CreateExportWorkspace(token);

        var eval = draft.Evaluate(doc);
        bool hasCanvasFitChange = draft.CanvasFitMode != SequenceCanvasFitMode.ContainLetterbox;
        string stagedVideoPath;

        if (isPureImageSeq)
        {
            IReadOnlyList<TimelineVideoClip> seqClips = draft.VideoClips.Count > 0
                ? draft.VideoClips
                : doc.SequenceImagePaths
                    .Select(p => TimelineVideoClip.CreateExternalImage(p, doc.ImageFrameDurationUs))
                    .ToArray();
            var seqItems = seqClips
                .Where(c => !string.IsNullOrWhiteSpace(c.DisplayImagePath) && File.Exists(c.DisplayImagePath))
                .Select(c => new NativeMediaService.ImageSequenceFrameItem(
                    Path.GetFullPath(c.DisplayImagePath!),
                    Math.Max(TimelineVideoClip.MinPictureUs, c.DurationUs)))
                .ToList();
            if (seqItems.Count == 0)
                throw new InvalidDataException("Image sequence contains no valid frames.");

            stagedVideoPath = conversionWorkspace.AllocateFilePath("sequence-video-export", isMp4 ? ".mp4" : ".mov");
            var seqOpts = new NativeMediaService.EncodeImageSequenceOptions(
                TargetContainer: targetContainer,
                TargetCodec: targetCodec,
                Crf: DefaultExportCrf,
                OutputWidth: 0,
                OutputHeight: 0,
                FitMode: (uint)draft.CanvasFitMode,
                RotationDegrees: draft.RotationDegrees,
                FlipHorizontal: draft.FlipHorizontal,
                PreferHardware: HardwareService.ShouldPreferHardwareAcceleration());
            var seqAttempt = await NativeMediaService.TryEncodeImageSequenceAsync(
                stagedVideoPath, seqOpts, seqItems, token).ConfigureAwait(false);
            if (!seqAttempt.Succeeded)
                throw seqAttempt.Failure ?? new InvalidOperationException(seqAttempt.Diagnostic ?? "Native image sequence video export failed.");

            reencoded = true;
            selectedEncoder = !string.IsNullOrWhiteSpace(seqAttempt.Output?.EncoderName)
                ? LocalInsights.NormalizeEncoder(seqAttempt.Output.EncoderName)
                : null;
            if (string.IsNullOrEmpty(selectedEncoder))
                selectedEncoder = null;
        }
        else if (eval.HasTrimChange || eval.HasTransformChange || eval.HasAudioChange || eval.HasFrameEdits || hasCanvasFitChange)
        {
            stagedVideoPath = conversionWorkspace.AllocateFilePath("edited-video-export", isMp4 ? ".mp4" : ".mov");
            bool includeFrameOps = eval.HasFrameEdits || eval.HasTrimChange || draft.HasModifiedTimelineClips(doc);
            var editPlan = TimelineEdlCompiler.Compile(
                draft,
                targetContainer,
                targetCodec,
                preferHardware: HardwareService.ShouldPreferHardwareAcceleration(),
                includeFrameOps: includeFrameOps,
                crf: DefaultExportCrf);

            var editAttempt = editPlan.UsesFrameOps
                ? await NativeMediaService.TryEditVideoFramesAsync(
                    resolvedVideoPath!, stagedVideoPath, editPlan.VideoOptions, editPlan.FrameOps, token).ConfigureAwait(false)
                : await NativeMediaService.TryEditVideoAsync(
                    resolvedVideoPath!, stagedVideoPath, editPlan.VideoOptions, token).ConfigureAwait(false);

            if (!editAttempt.Succeeded)
                throw editAttempt.Failure ?? new InvalidOperationException(editAttempt.Diagnostic ?? "Native video edit export failed.");

            reencoded = true;
            selectedEncoder = !string.IsNullOrWhiteSpace(editAttempt.Output?.EncoderName)
                ? LocalInsights.NormalizeEncoder(editAttempt.Output.EncoderName)
                : null;
            if (string.IsNullOrEmpty(selectedEncoder))
                selectedEncoder = null;
        }
        else
        {
            var probe = await NativeMediaService.TryProbeVideoAsync(resolvedVideoPath!, token).ConfigureAwait(false);
            if (!probe.Succeeded || probe.Facts is not { } facts)
                throw new InvalidDataException(probe.Diagnostic ?? "Video inspection failed.");

            long sourceLen = new FileInfo(resolvedVideoPath!).Length;
            var converter = new VideoConverter();
            var result = await converter.TryConvertAsync(new VideoConversionRequest
            {
                SourceArtifact = new MediaArtifact
                {
                    Path = resolvedVideoPath!,
                    Kind = MediaArtifactKind.MotionVideo,
                    MimeType = facts.Container == VideoContainer.Mov ? "video/quicktime" : "video/mp4",
                    VideoContainer = facts.Container,
                    VideoCodec = facts.Codec,
                    ByteLength = sourceLen
                },
                TargetContainer = targetContainer,
                TargetCodec = targetCodec,
                TargetDirectory = conversionWorkspace.RootDirectory,
                Crf = DefaultExportCrf,
                KeepVideoStabilizationEdges = AppSettingsService.GetValue("KeepVideoStabilizationEdges", false),
                PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration()
            }, token).ConfigureAwait(false);

            if (!result.Success || result.OutputArtifact == null)
                throw new InvalidOperationException(result.ErrorMessage ?? "Native video conversion failed.");

            var exec = result.ExecutionRecord;
            remuxUsed = exec.RemuxUsed || exec.StreamCopied;
            reencoded = !remuxUsed;
            hdrDegraded = exec.Truth.HdrGainMap == ConversionComponentOutcome.Degraded;
            selectedEncoder = !string.IsNullOrWhiteSpace(exec.SelectedEncoder)
                ? LocalInsights.NormalizeEncoder(exec.SelectedEncoder)
                : null;
            if (string.IsNullOrEmpty(selectedEncoder))
                selectedEncoder = null;
            hwFallback = exec.HardwareFallbackOccurred;
            fallbackReason = hwFallback ? LocalInsights.NormalizeFallbackKey(exec.HardwareFallbackReason) : null;
            stagedVideoPath = result.OutputArtifact.Path;
        }

        // Apply privacy stripping (GPS, Apple Keys:Make/Model/Software) and mvhd capture time sync
        // identically to EditSavePipeline.SaveCopyAsync before publishing the final video artifact.
        string metadataPhotoPath = ResolveMetadataPhotoPath(doc, draft);
        var motionMetadata = await EditPhotoMetadataService.ApplyMotionAsync(
            stagedVideoPath, metadataPhotoPath, doc, draft, conversionWorkspace, token).ConfigureAwait(false);
        stagedVideoPath = motionMetadata.Path;

        await EditExportService.PublishCopySafeAsync(
            stagedVideoPath, targetPath, MediaArtifactKind.MotionVideo, overwrite: true, token).ConfigureAwait(false);

        if (!File.Exists(targetPath) || new FileInfo(targetPath).Length == 0)
            throw new IOException($"Exported video file was not created: '{Path.GetFileName(targetPath)}'.");

        return new VideoExportExecutionInfo(
            targetContainer,
            remuxUsed,
            reencoded,
            hdrDegraded,
            selectedEncoder,
            hwFallback,
            fallbackReason);
    }

    private static string? ResolveVideoSourcePath(EditDraftState draft, string? playableVideoPath)
    {
        if (!string.IsNullOrWhiteSpace(draft.ReplacedVideoPath))
            return draft.ReplacedVideoPath;
        if (!string.IsNullOrWhiteSpace(playableVideoPath))
            return playableVideoPath;
        if (!string.IsNullOrWhiteSpace(draft.ExternalVideoSource))
            return draft.ExternalVideoSource;

        return draft.AudioClips
            .FirstOrDefault(a => !a.IsSilenceSpacer && !a.IsMuted && !string.IsNullOrWhiteSpace(a.AssetPath) && File.Exists(a.AssetPath))
            ?.AssetPath;
    }

    private static string ResolveMetadataPhotoPath(EditDocument doc, EditDraftState draft)
    {
        return !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath) && File.Exists(draft.ReplacedCoverPath)
            ? draft.ReplacedCoverPath
            : doc.PrimaryPath;
    }
}
