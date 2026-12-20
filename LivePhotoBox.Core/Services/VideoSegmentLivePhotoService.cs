using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Services;

public sealed record VideoSegmentLivePhotoRequest
{
    public required string SourceVideoPath { get; init; }
    public required string OutputDirectory { get; init; }
    public required OutputProfile OutputProfile { get; init; }
    public required IReadOnlyList<VideoSegmentSpec> Segments { get; init; }
}

public sealed record CommittedVideoSegmentLivePhoto(
    int SegmentIndex,
    string SegmentDirectory,
    string ImagePath,
    string? VideoPath,
    long KeyPhotoTimestampUs);

public sealed record VideoSegmentLivePhotoResult(
    bool IsSuccess,
    IReadOnlyList<CommittedVideoSegmentLivePhoto> CompletedSegments,
    int FailedSegmentIndex,
    string? ErrorMessage);

public enum VideoSegmentProgressKind
{
    SegmentStarted,
    SegmentCompleted,
    SegmentFailed
}

public sealed record VideoSegmentProgress(
    int SegmentIndex,
    VideoSegmentProgressKind Kind,
    CommittedVideoSegmentLivePhoto? Result,
    string? ErrorMessage);

public static class VideoSegmentLivePhotoService
{
    public static async Task<VideoSegmentLivePhotoResult> GenerateAsync(
        VideoSegmentLivePhotoRequest request,
        IProgress<VideoSegmentProgress>? progress = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.OutputProfile);
        token.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.SourceVideoPath))
            throw new ArgumentException("Source video path must not be blank.", nameof(request));
        string fullSource = Path.GetFullPath(request.SourceVideoPath);
        if (!File.Exists(fullSource))
            throw new FileNotFoundException("Source video was not found.", fullSource);

        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
            throw new ArgumentException("Output directory must not be blank.", nameof(request));
        string fullOutput = Path.GetFullPath(request.OutputDirectory);

        var probe = await NativeMediaService.TryProbeVideoAsync(fullSource, token).ConfigureAwait(false);
        if (token.IsCancellationRequested)
            throw new OperationCanceledException(token);
        if (!probe.Succeeded || probe.Facts is null || probe.Facts.Width == 0 || probe.Facts.Height == 0)
            throw new InvalidDataException(probe.Diagnostic ?? "Cannot probe source video.");

        long sourceDurationUs = (long)Math.Round(probe.Facts.DurationSeconds * 1_000_000d, MidpointRounding.AwayFromZero);
        var issues = VideoSegmentRules.Validate(request.Segments, sourceDurationUs);
        if (issues.Count > 0)
        {
            throw new ArgumentException(
                "Invalid video segment selection: " + string.Join(", ", issues.Select(i => $"{i.SegmentIndex}:{i.Code}")));
        }

        var completed = new List<CommittedVideoSegmentLivePhoto>(request.Segments.Count);
        for (int i = 0; i < request.Segments.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report(new VideoSegmentProgress(i, VideoSegmentProgressKind.SegmentStarted, null, null));
            VideoSegmentSpec segment = request.Segments[i];

            try
            {
                var workspaceAttempt = MediaWorkspace.TryCreate(token);
                if (workspaceAttempt.Failure is { } failure)
                    throw new InvalidOperationException(failure.Message, failure);
                using var workspace = workspaceAttempt.Workspace!;

                string trimmed = Path.Combine(workspace.RootDirectory, "segment_trimmed.mov");
                var edit = await NativeMediaService.TryEditVideoAsync(
                    fullSource,
                    trimmed,
                    new NativeMediaService.EditVideoOptions
                    {
                        TargetContainer = VideoContainer.Mov,
                        TargetCodec = VideoCodec.Unknown,
                        TrimStartUs = segment.StartUs,
                        TrimEndUs = segment.EndUs,
                        PreferHardware = HardwareService.ShouldPreferHardwareAcceleration()
                    },
                    token).ConfigureAwait(false);
                if (!edit.Succeeded)
                {
                    token.ThrowIfCancellationRequested();
                    throw edit.Failure ?? new InvalidOperationException(edit.Diagnostic ?? "Native video trim failed.");
                }

                string cover = Path.Combine(workspace.RootDirectory, "segment_cover.jpg");
                var extract = await NativeMediaService.TryExtractVideoFrameAsync(
                    fullSource,
                    cover,
                    ImageContainer.Jpeg,
                    segment.CoverUs,
                    targetFrameIndex: -1,
                    metadataSourceImagePath: null,
                    maxDimension: 0,
                    quality: 95,
                    token: token).ConfigureAwait(false);
                if (!extract.Succeeded)
                {
                    token.ThrowIfCancellationRequested();
                    throw extract.Failure ?? new InvalidOperationException(extract.Diagnostic ?? "Native cover frame extraction failed.");
                }

                long segmentDurationUs = segment.EndUs - segment.StartUs;
                // The cover is extracted from the source at CoverUs. The trimmed MOV is a
                // time-bounded re-encode starting at StartUs, so the same still maps to the
                // relative offset (SelectedPtsUs - StartUs) within the segment timeline.
                long relativeKeyUs = Math.Clamp(
                    extract.Info!.SelectedPtsUs - segment.StartUs,
                    0L,
                    Math.Max(0L, segmentDurationUs - 1L));

                string baseName = VideoSegmentOutputNaming.FormatSegmentBaseName(fullSource, i);
                string segmentDir = VideoSegmentOutputNaming.AllocateSegmentDirectory(fullOutput, baseName);
                var (expectedImage, expectedVideo) = VideoSegmentOutputNaming.BuildSegmentFilePaths(segmentDir, request.OutputProfile);

                var profile = request.OutputProfile;
                var options = new LivePhotoMergeRunOptions
                {
                    OutputDirectory = segmentDir,
                    OutputFilePath = expectedImage,
                    OutputProfile = profile,
                    StructuredOptions = new StructuredMergeOptions { PreservationPolicy = PreservationPolicy.BestEffort },
                    OverwriteExisting = false,
                    KeyPhotoTimestampUs = relativeKeyUs
                };
                ProductOperationOutcome? outcome = null;
                try
                {
                    outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                        cover,
                        trimmed,
                        Path.GetFileNameWithoutExtension(expectedImage),
                        taskIndex: 0,
                        options,
                        token).ConfigureAwait(false);
                    bool committed = outcome.HasUsableOutputs;
                    if (token.IsCancellationRequested || outcome.Status == ProductOperationStatus.Cancelled)
                        throw new OperationCanceledException(token);
                    if (!committed)
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(outcome.Details)
                            ? $"{profile.TargetProtocol} merge failed."
                            : outcome.Details);

                    string image = outcome.CommittedOutputs
                        .FirstOrDefault(o => string.Equals(o.Role, "TargetLivePhoto", StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(o.Role, "PrimaryImage", StringComparison.OrdinalIgnoreCase))
                        ?.Path ?? expectedImage;
                    string? video = expectedVideo is null
                        ? null
                        : outcome.CommittedOutputs
                            .FirstOrDefault(o => string.Equals(o.Role, "MotionVideo", StringComparison.OrdinalIgnoreCase))
                            ?.Path ?? expectedVideo;
                    if (!File.Exists(image) || (expectedVideo is not null && (video is null || !File.Exists(video))))
                        throw new InvalidOperationException($"{profile.TargetProtocol} merge completed without expected output files.");

                    var committedSegment = new CommittedVideoSegmentLivePhoto(i, segmentDir, image, video, relativeKeyUs);
                    completed.Add(committedSegment);
                    token.ThrowIfCancellationRequested();
                    progress?.Report(new VideoSegmentProgress(i, VideoSegmentProgressKind.SegmentCompleted, committedSegment, null));
                }
                finally
                {
                    // A failed/cancelled segment must leave no published folder. The merge runner may
                    // create the output directory before publication; delete it only when no usable
                    // outputs were committed (cancellation after a successful publish preserves files).
                    bool committed = outcome?.HasUsableOutputs == true;
                    if (!committed)
                        TryDeleteDirectory(segmentDir);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                    throw new OperationCanceledException(token);
                string message = ex.Message;
                progress?.Report(new VideoSegmentProgress(i, VideoSegmentProgressKind.SegmentFailed, null, message));
                return new VideoSegmentLivePhotoResult(false, completed, i, message);
            }
        }

        return new VideoSegmentLivePhotoResult(true, completed, -1, null);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for failed/cancelled segment output; original failure is preserved.
        }
    }
}
