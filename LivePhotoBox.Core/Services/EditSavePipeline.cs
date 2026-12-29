using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services.Protocols;

namespace LivePhotoBox.Services;

/// <summary>
/// 编辑页统一保存副本管线请求。
/// </summary>
public sealed class EditSaveRequest
{
    public required EditDocument Document { get; init; }
    public required EditDraftState Draft { get; init; }
    public required string OutputImagePath { get; init; }
    public bool OverwriteExisting { get; init; }
    public bool? KeepVideoStabilizationEdges { get; init; }
}

/// <summary>
/// 编辑页统一保存副本管线结果。
/// </summary>
public sealed class EditSaveResult
{
    public required string OutputImagePath { get; init; }
    public string? OutputVideoPath { get; init; }
    public required OutputProfile AppliedProfile { get; init; }
    public long? AppliedKeyPhotoTimestampUs { get; init; }
    public bool VideoReencoded { get; init; }
    public string? Details { get; init; }
    internal ProductOperationOutcome? Outcome { get; init; }
    internal string? PreTranscodeEncoder { get; init; }
    internal bool PreTranscodeHardwareFallback { get; init; }
    internal string? PreTranscodeFallbackReason { get; init; }
    internal bool PreTranscodeHdrDegraded { get; init; }
}

/// <summary>
/// 编辑页非破坏性草稿的唯一落盘总闸门（Source → Neutral → Target，绝不覆写原文件）。
/// </summary>
public static class EditSavePipeline
{
    /// <summary>
    /// 面向 UI 与编辑器的开放目标协议有序列表（Fusion 维持隐藏占位）。
    /// </summary>
    public static IReadOnlyList<TargetProtocol> SupportedTargetProtocols =>
        OutputProfileResolver.SupportedTargetProtocols;

    /// <summary>
    /// 查询指定目标协议受支持的封装格式列表（单一权威来源于 <see cref="OutputProfileResolver"/>）。
    /// </summary>
    public static IReadOnlyList<OutputMediaFormat> GetSupportedFormatsForProtocol(TargetProtocol protocol) =>
        OutputProfileResolver.GetSupportedFormatsForProtocol(protocol);

    /// <summary>
    /// 根据来源协议与用户草稿选择，解析最终目标 OutputProfile。
    /// </summary>
    public static OutputProfile ResolveOutputProfile(
        SourceProtocol sourceProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        TargetProtocol? requestedProtocol,
        OutputMediaFormat? requestedFormat) =>
        OutputProfileResolver.Resolve(sourceProtocol, sourceImg, sourceVid, requestedProtocol, requestedFormat);

    /// <summary>
    /// 根据当前打开文档与草稿（含制作模式下替换的封面/视频与默认协议规则），解析最终目标 OutputProfile。
    /// </summary>
    public static OutputProfile ResolveEffectiveOutputProfile(EditDocument document, EditDraftState draft) =>
        OutputProfileResolver.ResolveEffective(document, draft);

    /// <summary>
    /// 获取目标配置文件推荐的输出主图扩展名。
    /// </summary>
    public static string GetRecommendedOutputExtension(OutputProfile profile) =>
        OutputProfileResolver.GetRecommendedOutputExtension(profile);

    internal static (OutputProfile Profile, StructuredMergeOptions Options) ResolveOutputProfileWithOptions(
        SourceProtocol sourceProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        TargetProtocol? requestedProtocol,
        OutputMediaFormat? requestedFormat,
        VideoCodec sourceVidCodec = VideoCodec.Unknown) =>
        OutputProfileResolver.ResolveWithOptions(
            sourceProtocol, sourceImg, sourceVid, requestedProtocol, requestedFormat, sourceVidCodec);

    internal static (OutputProfile Profile, StructuredMergeOptions Options)? TryMapKeepOriginalProfile(
        SourceProtocol sourceProtocol,
        ImageContainer img,
        VideoContainer vid,
        VideoCodec vidCodec = VideoCodec.Unknown) =>
        OutputProfileResolver.TryMapKeepOriginal(sourceProtocol, img, vid, vidCodec);

    internal static List<NativeMediaService.EditVideoFrameOp> BuildFrameEditOps(EditDraftState draft) =>
        TimelineEdlCompiler.BuildFrameEditOps(draft);

    /// <summary>
    /// 基于当前文档与非破坏性草稿统一导出实况照片副本。
    /// 绝不覆写任何源文件或替换素材文件。
    /// </summary>
    public static async Task<EditSaveResult> SaveCopyAsync(
        EditSaveRequest request,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Document);
        ArgumentNullException.ThrowIfNull(request.Draft);
        token.ThrowIfCancellationRequested();

        string primaryPath = request.Document.PrimaryPath;
        if (request.Document.MediaKind == EditMediaKind.ImageSequence && !File.Exists(primaryPath) &&
            request.Draft.VideoClips.FirstOrDefault(c => c.DisplayImagePath != null)?.DisplayImagePath is { } firstImage)
            primaryPath = firstImage;
        if (string.IsNullOrWhiteSpace(primaryPath) || !File.Exists(primaryPath))
            throw new FileNotFoundException("Source primary file not found.", primaryPath);
        if (!string.IsNullOrWhiteSpace(request.Document.MotionPath) && !File.Exists(request.Document.MotionPath))
            throw new FileNotFoundException("Source motion video file not found.", request.Document.MotionPath);
        if (string.IsNullOrWhiteSpace(request.OutputImagePath))
            throw new ArgumentException("OutputImagePath is required.", nameof(request));

        EditCoverSelection effectiveCover = request.Draft.ResolveEffectiveCoverSelection();

        string fullSourceImage = Path.GetFullPath(primaryPath);
        string? fullSourceVideo = string.IsNullOrWhiteSpace(request.Document.MotionPath)
            ? null
            : Path.GetFullPath(request.Document.MotionPath);
        string? rawReplacedCover = !string.IsNullOrWhiteSpace(request.Draft.ReplacedCoverPath)
            ? request.Draft.ReplacedCoverPath
            : (effectiveCover is { Kind: EditCoverSourceKind.ExternalImage, ImagePath.Length: > 0 }
                ? effectiveCover.ImagePath
                : null);
        string? fullReplacedCover = string.IsNullOrWhiteSpace(rawReplacedCover)
            ? null
            : Path.GetFullPath(rawReplacedCover);
        string? fullReplacedVideo = string.IsNullOrWhiteSpace(request.Draft.ReplacedVideoPath)
            ? null
            : Path.GetFullPath(request.Draft.ReplacedVideoPath);

        if (fullReplacedCover is not null && !File.Exists(fullReplacedCover))
            throw new FileNotFoundException("Replaced cover image not found.", fullReplacedCover);
        if (fullReplacedVideo is not null && !File.Exists(fullReplacedVideo))
            throw new FileNotFoundException("Replaced motion video not found.", fullReplacedVideo);

        string fullOutputImage = Path.GetFullPath(request.OutputImagePath);
        SourceFileOverwriteGuard.EnsureNotSourceOverwrite(fullOutputImage, request.Document, request.Draft);

        if (!request.OverwriteExisting && File.Exists(fullOutputImage))
            throw new IOException($"Output file already exists: '{fullOutputImage}'.");

        bool isSourceVideo = request.Document.MediaKind == EditMediaKind.Video;
        bool isImageSequence = request.Document.MediaKind == EditMediaKind.ImageSequence;
        request.Draft.ValidateAssets(request.Document);
        bool encodeMotionFromImageSequence = request.Draft.UsesImageSequence(request.Document);
        bool ordinaryImage = Path.GetExtension(fullSourceImage).ToLowerInvariant() is ".bmp" or ".png" or ".webp";

        Guid? selectedCoverClipId = effectiveCover.ClipId ?? request.Draft.SelectedCoverClipId;
        TimelineVideoClip? selectedImage = selectedCoverClipId is Guid coverCid
            ? request.Draft.VideoClips.FirstOrDefault(c => c.ClipId == coverCid)
            : (effectiveCover.OccurrenceId is Guid coverOcc
                ? request.Draft.VideoClips.FirstOrDefault(c => c.OccurrenceId == coverOcc)
                : null);

        string? imageCover = selectedImage?.DisplayImagePath
            ?? (effectiveCover is { Kind: EditCoverSourceKind.TimelineFrame, ImagePath.Length: > 0 }
                ? effectiveCover.ImagePath
                : null);
        long? imageCoverUs = selectedImage is not null && selectedImage.DisplayImagePath != null
            ? request.Draft.VideoClips.TakeWhile(c => c != selectedImage).Sum(c => c.DurationUs)
            : null;

        string? externalCoverVideoPath =
            (selectedImage is { Kind: TimelineClipKind.ExternalVideo, AssetPath.Length: > 0 }
                ? selectedImage.AssetPath
                : null)
            ?? (!string.IsNullOrWhiteSpace(effectiveCover.ExternalVideoPath)
                ? effectiveCover.ExternalVideoPath
                : null);

        int? coverFrameIndex = effectiveCover.SourceFrameIndex ?? request.Draft.SelectedCoverFrameIndex;
        long? coverSourceUs = effectiveCover.SourceUs ?? request.Draft.SelectedCoverTimestampUs;

        SourceMediaFacts? facts = null;
        SourceProtocol sourceProtocol = SourceProtocol.NonLive;
        bool sourceIsLive = false;

        if (isImageSequence)
        {
            if (request.Draft.VideoClips.Count == 0 && request.Document.SequenceImagePaths.Count == 0)
            {
                throw new InvalidDataException("Image sequence document contains no frames.");
            }
        }
        else if (isSourceVideo)
        {
            bool hasSelectedFrameCover = coverFrameIndex.HasValue ||
                                         coverSourceUs.HasValue ||
                                         effectiveCover.Kind == EditCoverSourceKind.TimelineFrame;
            if (fullReplacedCover is null &&
                imageCover is null &&
                !hasSelectedFrameCover)
            {
                throw new InvalidDataException(
                    $"Standalone video '{fullSourceImage}' requires a cover photo or a selected video frame.");
            }
        }
        else if (!ordinaryImage)
        {
            bool canRescueOrphanStill = fullSourceVideo is null &&
                (fullReplacedVideo is not null || encodeMotionFromImageSequence || request.Draft.ExternalVideoSource is not null);
            try
            {
                facts = await new SourceInspector()
                    .InspectAsync(fullSourceImage, fullSourceVideo, token)
                    .ConfigureAwait(false);
            }
            catch (SourceInspectionException ex) when (
                canRescueOrphanStill &&
                ex.Category == SourceInspectionFailureCategory.Ambiguous &&
                ex.Stage == SourceInspectionStage.Pairing)
            {
                var independent = await NativeMediaService.TryInspectComponentWithPlanAsync(
                    1, fullSourceImage, null, token).ConfigureAwait(false);
                if (!independent.Succeeded || independent.Source is null)
                    throw;
                using var independentPlan = independent.Source;
                facts = independentPlan.Facts with { Protocol = SourceProtocol.NonLive, MotionVideo = null };
            }

            sourceProtocol = facts.Protocol;
            sourceIsLive = sourceProtocol is not (SourceProtocol.Unknown or SourceProtocol.NonLive) &&
                           facts.PrimaryImage is { IsPresent: true } &&
                           facts.MotionVideo is { IsPresent: true };

            if (!sourceIsLive && fullReplacedVideo is null && !encodeMotionFromImageSequence && request.Draft.ExternalVideoSource is null)
            {
                throw new InvalidDataException(
                    $"Source '{fullSourceImage}' is not a complete live photo and no replacement motion video was provided.");
            }
        }

        TargetProtocol? effectiveRequestedProtocol = request.Draft.TargetProtocol;
        if (!sourceIsLive && effectiveRequestedProtocol is null)
            effectiveRequestedProtocol = TargetProtocol.GoogleMotionPhotoV2;

        ImageContainer sourceImageContainer = fullReplacedCover is not null
            ? OutputProfileResolver.InferImageContainerFromPath(fullReplacedCover)
            : (isSourceVideo
                ? ImageContainer.Jpeg
                : (isImageSequence
                    ? OutputProfileResolver.InferImageContainerFromPath(fullSourceImage)
                    : facts?.PrimaryImage.Container ?? ImageContainer.Jpeg));

        VideoContainer sourceVideoContainer = fullReplacedVideo is not null
            ? OutputProfileResolver.InferVideoContainerFromPath(fullReplacedVideo)
            : (isImageSequence
                ? VideoContainer.Mp4
                : (isSourceVideo
                    ? OutputProfileResolver.InferVideoContainerFromPath(fullSourceImage)
                    : (facts?.MotionVideo?.Container ?? VideoContainer.Unknown)));

        VideoCodec sourceVideoCodec = fullReplacedVideo is not null || isImageSequence || isSourceVideo
            ? VideoCodec.Unknown
            : (facts?.MotionVideo?.Codec ?? VideoCodec.Unknown);

        (OutputProfile profile, StructuredMergeOptions structuredOptions) = OutputProfileResolver.ResolveWithOptions(
            sourceProtocol,
            sourceImageContainer,
            sourceVideoContainer,
            effectiveRequestedProtocol,
            request.Draft.TargetMediaFormat,
            sourceVideoCodec);

        if (profile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile)
        {
            string fullOutputVideo = Path.ChangeExtension(
                fullOutputImage,
                profile.TargetProtocol == TargetProtocol.AppleLivePhoto ? ".MOV" : ".MP4");
            SourceFileOverwriteGuard.EnsureNotSourceOverwrite(fullOutputVideo, request.Document, request.Draft);
        }

        var evaluation = request.Draft.Evaluate(request.Document);
        bool hasCanvasFitChange = request.Draft.CanvasFitMode != SequenceCanvasFitMode.ContainLetterbox;

        var workspaceAttempt = MediaWorkspace.TryCreate(token);
        if (workspaceAttempt.Failure is { } workspaceFailure)
            throw workspaceFailure;

        using var workspace = workspaceAttempt.Workspace!;

        bool keepEdges = request.KeepVideoStabilizationEdges
                         ?? AppSettingsService.GetValue("KeepVideoStabilizationEdges", false);
        bool metadataOnly = sourceIsLive && evaluation.HasMetadataChange && !evaluation.HasCoverChange &&
            !evaluation.HasVideoAssetChange && !evaluation.HasTransformChange && !evaluation.HasTrimChange &&
            !evaluation.HasAudioChange && !evaluation.HasFrameEdits && !evaluation.HasProtocolOrFormatChange &&
            !hasCanvasFitChange;
        structuredOptions = structuredOptions with
        {
            KeepVideoStabilizationEdges = structuredOptions.KeepVideoStabilizationEdges || keepEdges || metadataOnly
        };

        var prepRequirement = profile.MediaRequirement with
        {
            KeepVideoStabilizationEdges = structuredOptions.KeepVideoStabilizationEdges,
            UnspecifiedImageOrientationHandling = UnspecifiedImageOrientationHandling.UseStoredPixels,
            PreferHardwareAcceleration = HardwareService.ShouldPreferHardwareAcceleration()
        };

        string primaryImageInputPath;
        string cleanVideoPath;
        long? keyPhotoTimestampUs = null;
        long? finalEditedVideoDurationUs = null;
        bool videoAlreadyEncodedBySequence = false;
        bool preTranscodeReencoded = false;
        string? preTranscodeEncoder = null;
        bool preTranscodeHwFallback = false;
        string? preTranscodeFallbackReason = null;
        bool preTranscodeHdrDegraded = false;

        async Task<(string Path, long? Time)> ExtractCoverAsync(string source, string? metadata)
        {
            ImageContainer container = profile.MediaRequirement.ImageContainer;
            string path = workspace.AllocateFilePath("draft_cover_frame", container == ImageContainer.Heic ? ".heic" : ".jpg");
            var attempt = await NativeMediaService.TryExtractVideoFrameAsync(source, path, container,
                coverSourceUs ?? 0L, coverFrameIndex ?? -1,
                metadataSourceImagePath: metadata, maxDimension: 0, quality: 95, token: token).ConfigureAwait(false);
            if (!attempt.Succeeded)
                throw attempt.Failure ?? new InvalidOperationException(attempt.Diagnostic ?? "Native video frame extraction failed.");
            return (path, attempt.Info?.SelectedPtsUs);
        }

        if (encodeMotionFromImageSequence)
        {
            var seqItems = new List<NativeMediaService.ImageSequenceFrameItem>();
            IReadOnlyList<TimelineVideoClip> effectiveClips;
            if (request.Draft.VideoClips.Count > 0)
            {
                effectiveClips = request.Draft.VideoClips;
            }
            else
            {
                long defaultDurUs = request.Document.ImageFrameDurationUs;
                effectiveClips = request.Document.SequenceImagePaths
                    .Select(p => TimelineVideoClip.CreateExternalImage(p, defaultDurUs))
                    .ToArray();
            }

            foreach (var clip in effectiveClips)
            {
                string? imgPath = clip.DisplayImagePath;
                if (string.IsNullOrWhiteSpace(imgPath) || !File.Exists(imgPath))
                    throw new FileNotFoundException("Image sequence frame not found.", imgPath ?? string.Empty);
                seqItems.Add(new NativeMediaService.ImageSequenceFrameItem(
                    Path.GetFullPath(imgPath),
                    Math.Max(TimelineVideoClip.MinPictureUs, clip.DurationUs)));
            }

            if (seqItems.Count == 0)
                throw new InvalidDataException("Image sequence contains no valid frames.");

            VideoContainer targetVideoContainer = profile.MediaRequirement.VideoContainer == VideoContainer.Mov
                ? VideoContainer.Mov
                : VideoContainer.Mp4;
            string seqVideoExt = targetVideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
            string seqVideoPath = Path.Combine(workspace.RootDirectory, "sequence_motion" + seqVideoExt);
            var seqOptions = new NativeMediaService.EncodeImageSequenceOptions(
                TargetContainer: targetVideoContainer,
                TargetCodec: profile.MediaRequirement.VideoCodec == VideoCodec.Copy
                    ? VideoCodec.H264
                    : profile.MediaRequirement.VideoCodec,
                Crf: 20,
                OutputWidth: 0,
                OutputHeight: 0,
                FitMode: (uint)request.Draft.CanvasFitMode,
                RotationDegrees: request.Draft.RotationDegrees,
                FlipHorizontal: request.Draft.FlipHorizontal,
                PreferHardware: !profile.MediaRequirement.RequireAllIntra && HardwareService.ShouldPreferHardwareAcceleration());

            var seqAttempt = await NativeMediaService.TryEncodeImageSequenceAsync(
                seqVideoPath, seqOptions, seqItems, token).ConfigureAwait(false);
            if (!seqAttempt.Succeeded)
            {
                throw seqAttempt.Failure ?? new InvalidOperationException(
                    seqAttempt.Diagnostic ?? "Native image sequence encoding failed.");
            }

            cleanVideoPath = seqVideoPath;
            videoAlreadyEncodedBySequence = true;
            preTranscodeReencoded = true;
            if (seqAttempt.Output is { DurationUs: > 0 } seqInfo)
                finalEditedVideoDurationUs = (long)seqInfo.DurationUs;
            if (!string.IsNullOrWhiteSpace(seqAttempt.Output?.EncoderName))
            {
                string norm = LocalInsights.NormalizeEncoder(seqAttempt.Output.EncoderName);
                if (!string.IsNullOrEmpty(norm)) preTranscodeEncoder = norm;
            }

            if (fullReplacedCover is not null)
            {
                primaryImageInputPath = fullReplacedCover;
                keyPhotoTimestampUs = 0L;
            }
            else if ((request.Draft.Position is { FollowsFrame: false } || !effectiveCover.FollowsClip) &&
                     (coverFrameIndex.HasValue || !string.IsNullOrWhiteSpace(externalCoverVideoPath)))
            {
                // The last source or external video clip can be deleted while inserted pictures remain.
                // Extract the retained cover from its original video source (ExternalVideoPath if present).
                string? source = !string.IsNullOrWhiteSpace(externalCoverVideoPath)
                    ? externalCoverVideoPath
                    : (fullReplacedVideo ?? (isSourceVideo ? fullSourceImage : fullSourceVideo));
                string? metadata = null;
                if (string.IsNullOrWhiteSpace(externalCoverVideoPath) && sourceIsLive && fullReplacedVideo == null)
                {
                    var original = await new NeutralMediaService().TryCreateNeutralBundleAsync(
                        fullSourceImage, fullSourceVideo, workspace, prepRequirement,
                        PreservationPolicy.BestEffort, token).ConfigureAwait(false);
                    if (!original.Succeeded || original.Bundle == null)
                        throw original.Failure ?? new InvalidDataException("Cannot load retained cover source.");
                    source = original.Bundle.MotionVideo?.Path;
                    metadata = original.Bundle.PrimaryImage?.Path;
                }
                (primaryImageInputPath, _) = await ExtractCoverAsync(
                    source ?? throw new InvalidDataException("Retained cover source unavailable."), metadata).ConfigureAwait(false);
            }
            else if (!sourceIsLive && !isImageSequence && !isSourceVideo &&
                     selectedCoverClipId is null && !coverFrameIndex.HasValue)
            {
                primaryImageInputPath = fullSourceImage;
                keyPhotoTimestampUs = 0L;
            }
            else if (sourceIsLive && selectedCoverClipId is null && !coverFrameIndex.HasValue)
            {
                var prepAttempt = await new NeutralMediaService().TryCreateNeutralBundleAsync(
                    fullSourceImage, fullSourceVideo, workspace, prepRequirement,
                    PreservationPolicy.BestEffort, token).ConfigureAwait(false);
                primaryImageInputPath = prepAttempt.Succeeded &&
                                        prepAttempt.Bundle?.PrimaryImage is { Path: { Length: > 0 } p } &&
                                        File.Exists(p)
                    ? p
                    : fullSourceImage;
                keyPhotoTimestampUs = 0L;
            }
            else
            {
                var proj = TimelineProjection.Build(effectiveClips, Array.Empty<TimelineAudioClip>());
                ProjectedVideoClip? coverClip = null;
                if (selectedCoverClipId is Guid coverClipId)
                    coverClip = proj.FindVideoClip(coverClipId);
                if (coverClip is null && coverFrameIndex is int coverIdx &&
                    coverIdx >= 0 && coverIdx < proj.VideoClips.Count)
                    coverClip = proj.VideoClips[coverIdx];
                if (coverClip is null && request.Draft.VideoClips.Count == 0 &&
                    coverSourceUs is long coverTime)
                    coverClip = proj.VideoClips.FirstOrDefault(c => c.TimelineStartUs <= coverTime && coverTime < c.TimelineEndUs);
                if (coverClip?.Clip is null) coverClip = proj.VideoClips.FirstOrDefault();

                primaryImageInputPath = coverClip?.Clip.DisplayImagePath ?? seqItems[0].ImagePath;
                keyPhotoTimestampUs = coverClip?.TimelineStartUs ?? 0L;
            }
        }
        else if (sourceIsLive)
        {
            var prepAttempt = await new NeutralMediaService().TryCreateNeutralBundleAsync(
                fullSourceImage,
                fullSourceVideo,
                workspace,
                prepRequirement,
                PreservationPolicy.BestEffort,
                token).ConfigureAwait(false);

            if (!prepAttempt.Succeeded || prepAttempt.Bundle is not { } bundle)
            {
                throw prepAttempt.Failure ?? new InvalidDataException(
                    "Failed to prepare clean neutral media bundle from source live photo.");
            }

            if (bundle.PreparationExecution is { } prepExec)
            {
                if (prepExec.Image?.Truth.HdrGainMap == ConversionComponentOutcome.Degraded ||
                    prepExec.Videos.Any(v => v.Truth.HdrGainMap == ConversionComponentOutcome.Degraded))
                {
                    preTranscodeHdrDegraded = true;
                }
                if (prepExec.Videos.Any(v => v.HardwareFallbackOccurred))
                {
                    preTranscodeHwFallback = true;
                    string? rawReason = prepExec.Videos
                        .Where(v => v.HardwareFallbackOccurred)
                        .Select(v => v.HardwareFallbackReason)
                        .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
                    preTranscodeFallbackReason = LocalInsights.NormalizeFallbackKey(rawReason);
                }
                var reencodedVid = prepExec.Videos.LastOrDefault(v => !v.RemuxUsed && !v.StreamCopied);
                if (reencodedVid != null)
                {
                    preTranscodeReencoded = true;
                    string norm = LocalInsights.NormalizeEncoder(reencodedVid.SelectedEncoder);
                    if (!string.IsNullOrEmpty(norm)) preTranscodeEncoder = norm;
                }
            }

            if (fullReplacedVideo is not null)
            {
                cleanVideoPath = fullReplacedVideo;
            }
            else if (bundle.MotionVideo is { Path: { Length: > 0 } bundleVideoPath } && File.Exists(bundleVideoPath))
            {
                cleanVideoPath = bundleVideoPath;
            }
            else
            {
                throw new InvalidDataException("Prepared neutral bundle did not produce a valid motion video.");
            }

            string cleanImagePath = bundle.PrimaryImage is { Path: { Length: > 0 } bundleImagePath } &&
                                    File.Exists(bundleImagePath)
                ? bundleImagePath
                : fullSourceImage;

            if (fullReplacedCover is not null)
            {
                primaryImageInputPath = fullReplacedCover;
                keyPhotoTimestampUs = null;
            }
            else if (imageCover != null)
            {
                primaryImageInputPath = imageCover;
            }
            else if (evaluation.HasCoverChange &&
                     (coverFrameIndex.HasValue || coverSourceUs.HasValue || !string.IsNullOrWhiteSpace(externalCoverVideoPath)))
            {
                bool externalCoverClip = !string.IsNullOrWhiteSpace(externalCoverVideoPath);
                string coverSourceVideo = externalCoverClip ? externalCoverVideoPath! : cleanVideoPath;
                string? coverMetadata = externalCoverClip ? null : cleanImagePath;
                (primaryImageInputPath, keyPhotoTimestampUs) = await ExtractCoverAsync(coverSourceVideo, coverMetadata).ConfigureAwait(false);
            }
            else
            {
                primaryImageInputPath = cleanImagePath;

                if (fullReplacedVideo is null && facts?.Timing.CoverTimestampUs > 0)
                    keyPhotoTimestampUs = facts.Timing.CoverTimestampUs;
            }
        }
        else
        {
            cleanVideoPath = fullReplacedVideo ?? (isSourceVideo
                ? fullSourceImage
                : request.Draft.ExternalVideoSource ?? throw new InvalidDataException($"No motion video was provided for '{fullSourceImage}'."));

            if (fullReplacedCover is not null)
            {
                primaryImageInputPath = fullReplacedCover;
                keyPhotoTimestampUs = null;
            }
            else if (imageCover != null)
            {
                primaryImageInputPath = imageCover;
            }
            else if (coverFrameIndex.HasValue || coverSourceUs.HasValue || !string.IsNullOrWhiteSpace(externalCoverVideoPath))
            {
                bool externalCoverClip = !string.IsNullOrWhiteSpace(externalCoverVideoPath);
                string coverSourceVideo = externalCoverClip ? externalCoverVideoPath! : cleanVideoPath;
                string? coverMetadata = externalCoverClip || isSourceVideo || ordinaryImage || isImageSequence ? null : fullSourceImage;
                (primaryImageInputPath, keyPhotoTimestampUs) = await ExtractCoverAsync(coverSourceVideo, coverMetadata).ConfigureAwait(false);
            }
            else
            {
                primaryImageInputPath = fullSourceImage;
                keyPhotoTimestampUs = null;
            }
        }

        if (!videoAlreadyEncodedBySequence && !string.IsNullOrEmpty(cleanVideoPath) &&
            (evaluation.HasTrimChange || evaluation.HasTransformChange || evaluation.HasAudioChange ||
             evaluation.HasFrameEdits || hasCanvasFitChange))
        {
            VideoContainer targetVideoContainer = profile.MediaRequirement.VideoContainer == VideoContainer.Mov
                ? VideoContainer.Mov
                : VideoContainer.Mp4;
            string editedVideoExt = targetVideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
            string editedVideoPath = Path.Combine(workspace.RootDirectory, "draft_edited_video" + editedVideoExt);

            bool includeFrameOps = evaluation.HasFrameEdits || evaluation.HasTrimChange ||
                                   request.Draft.HasModifiedTimelineClips(request.Document);
            var editPlan = TimelineEdlCompiler.Compile(
                request.Draft,
                targetVideoContainer,
                profile.MediaRequirement.VideoCodec,
                preferHardware: HardwareService.ShouldPreferHardwareAcceleration(),
                includeFrameOps: includeFrameOps);

            var videoEditAttempt = editPlan.UsesFrameOps
                ? await NativeMediaService.TryEditVideoFramesAsync(
                    cleanVideoPath,
                    editedVideoPath,
                    editPlan.VideoOptions,
                    editPlan.FrameOps,
                    token).ConfigureAwait(false)
                : await NativeMediaService.TryEditVideoAsync(
                    cleanVideoPath,
                    editedVideoPath,
                    editPlan.VideoOptions,
                    token).ConfigureAwait(false);

            if (!videoEditAttempt.Succeeded)
            {
                throw videoEditAttempt.Failure ?? new InvalidOperationException(
                    videoEditAttempt.Diagnostic ?? "Native video edit failed.");
            }

            cleanVideoPath = editedVideoPath;
            preTranscodeReencoded = true;
            if (videoEditAttempt.Output is { DurationUs: > 0 } editedInfo)
                finalEditedVideoDurationUs = (long)editedInfo.DurationUs;
            if (!string.IsNullOrWhiteSpace(videoEditAttempt.Output?.EncoderName))
            {
                string norm = LocalInsights.NormalizeEncoder(videoEditAttempt.Output.EncoderName);
                if (!string.IsNullOrEmpty(norm)) preTranscodeEncoder = norm;
            }

            bool hasExplicitAnchor = request.Draft.Position.HasValue ||
                                     request.Draft.CoverSelection is { LinkedTimelineUs: not null } or { FollowsClip: false };
            if (!hasExplicitAnchor && keyPhotoTimestampUs.HasValue)
            {
                long shiftedUs = keyPhotoTimestampUs.Value;
                if (request.Draft.HasModifiedTimelineClips(request.Document))
                {
                    var proj = TimelineProjection.Build(request.Draft.VideoClips, request.Draft.AudioClips);
                    bool selectedIsExternalVideo = !string.IsNullOrWhiteSpace(externalCoverVideoPath);
                    bool remapped = false;
                    var held = proj.VideoClips.FirstOrDefault(p =>
                        p.Clip.Original is { Kind: TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo } original &&
                        (p.Clip.ClipId == selectedCoverClipId ||
                         (!selectedIsExternalVideo && selectedCoverClipId == null &&
                          original.Kind == TimelineClipKind.VideoSource && shiftedUs >= original.Start && shiftedUs < original.End)));
                    if (held.Clip != null)
                    {
                        shiftedUs = held.TimelineStartUs;
                        remapped = true;
                    }
                    else if (selectedCoverClipId is Guid preferredCoverClipId &&
                        proj.FindVideoClip(preferredCoverClipId) is { } prefClip &&
                        prefClip.Clip.Kind is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo &&
                        shiftedUs >= prefClip.Clip.SourceStartUs && shiftedUs <= prefClip.Clip.SourceEndUs)
                    {
                        shiftedUs = prefClip.TimelineStartUs + (shiftedUs - prefClip.Clip.SourceStartUs);
                        remapped = true;
                    }
                    if (!remapped && !selectedIsExternalVideo)
                    {
                        for (int ci = 0; ci < proj.VideoClips.Count; ci++)
                        {
                            var pc = proj.VideoClips[ci];
                            if (pc.Clip.Kind == TimelineClipKind.VideoSource &&
                                shiftedUs >= pc.Clip.SourceStartUs && shiftedUs <= pc.Clip.SourceEndUs)
                            {
                                shiftedUs = pc.TimelineStartUs + (shiftedUs - pc.Clip.SourceStartUs);
                                remapped = true;
                                break;
                            }
                        }
                    }
                    if (!remapped)
                        shiftedUs = 0L;
                }

                keyPhotoTimestampUs = shiftedUs;
            }
        }

        // The still can be an independent photo, or even a frame that has
        // since been removed. Never reinterpret its source time as output time.
        if (request.Draft.Position is { } position)
        {
            keyPhotoTimestampUs = position.TimelineUs;
        }
        else if (request.Draft.CoverSelection is { } coverSel &&
                 (coverSel.LinkedTimelineUs.HasValue || !coverSel.FollowsClip))
        {
            keyPhotoTimestampUs = coverSel.LinkedTimelineUs;
        }
        else if (imageCoverUs.HasValue && fullReplacedCover == null)
        {
            keyPhotoTimestampUs = imageCoverUs;
        }

        // Always clamp the final cover timestamp within the actual edited motion duration.
        if (keyPhotoTimestampUs is long finalCoverUs)
        {
            finalCoverUs = Math.Max(0L, finalCoverUs);
            if (finalEditedVideoDurationUs is > 0L)
                finalCoverUs = Math.Min(finalCoverUs, Math.Max(0L, finalEditedVideoDurationUs.Value - 1L));
            keyPhotoTimestampUs = finalCoverUs;
        }

        // Ensure non-JPEG/HEIC cover images (e.g. PNG/WebP/BMP from ImageSequence or manual replacement)
        // are converted to a valid Live Photo primary container (JPEG/HEIC) before metadata/merge stages.
        string coverExtLower = Path.GetExtension(primaryImageInputPath).ToLowerInvariant();
        if (coverExtLower is not (".jpg" or ".jpeg" or ".heic" or ".heif"))
        {
            string targetCoverExt = profile.MediaRequirement.ImageContainer == ImageContainer.Heic ? ".heic" : ".jpg";
            string normalizedCover = workspace.AllocateFilePath("sequence-cover-normalized", targetCoverExt);
            var convertAttempt = await NativeMediaService.TryEditImageAsync(
                primaryImageInputPath,
                normalizedCover,
                new NativeMediaService.EditImageOptions
                {
                    RotationDegrees = 0,
                    FlipHorizontal = false,
                    Quality = 95
                },
                token).ConfigureAwait(false);
            if (!convertAttempt.Succeeded)
            {
                throw convertAttempt.Failure ?? new InvalidOperationException(
                    convertAttempt.Diagnostic ?? "Failed to normalize cover image format.");
            }
            primaryImageInputPath = normalizedCover;
        }

        primaryImageInputPath = await EditPhotoMetadataService.ApplyAsync(
            primaryImageInputPath, request.Document, request.Draft, workspace, token).ConfigureAwait(false);
        var motionMetadata = await EditPhotoMetadataService.ApplyMotionAsync(
            cleanVideoPath, primaryImageInputPath, request.Document, request.Draft, workspace, token).ConfigureAwait(false);
        cleanVideoPath = motionMetadata.Path;

        string outputDirectory = Path.GetDirectoryName(fullOutputImage)!;
        string baseName = Path.GetFileNameWithoutExtension(fullOutputImage);

        var mergeOptions = new LivePhotoMergeRunOptions
        {
            OutputDirectory = outputDirectory,
            OutputFilePath = fullOutputImage,
            OutputProfile = profile,
            StructuredOptions = structuredOptions with { PreservationPolicy = PreservationPolicy.BestEffort },
            OverwriteExisting = request.OverwriteExisting,
            ValidateEditedPhoto = EditPhotoMetadataService.CreateValidator(request.Document, request.Draft),
            ValidateEditedMotion = motionMetadata.GetValidator(),
            KeyPhotoTimestampUs = keyPhotoTimestampUs
        };

        ProductOperationOutcome outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            primaryImageInputPath,
            cleanVideoPath,
            baseName,
            taskIndex: 0,
            mergeOptions,
            token).ConfigureAwait(false);

        if (outcome.Status == ProductOperationStatus.Cancelled)
            throw new OperationCanceledException(token);
        if (!outcome.HasUsableOutputs)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(outcome.Details)
                ? "Edit save re-encapsulation failed."
                : outcome.Details);
        }

        string? committedImage = outcome.CommittedOutputs
            .FirstOrDefault(x => string.Equals(x.Role, "TargetLivePhoto", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(x.Role, "PrimaryImage", StringComparison.OrdinalIgnoreCase))?.Path
            ?? (File.Exists(fullOutputImage) ? fullOutputImage : null);

        if (string.IsNullOrWhiteSpace(committedImage))
            throw new InvalidOperationException("Edit save finished without a committed image output.");

        string? committedVideo = outcome.CommittedOutputs
            .FirstOrDefault(x => string.Equals(x.Role, "MotionVideo", StringComparison.OrdinalIgnoreCase))?.Path;

        return new EditSaveResult
        {
            OutputImagePath = committedImage,
            OutputVideoPath = committedVideo,
            AppliedProfile = profile,
            AppliedKeyPhotoTimestampUs = keyPhotoTimestampUs,
            VideoReencoded = evaluation.RequiresVideoReencode || videoAlreadyEncodedBySequence || preTranscodeReencoded,
            Details = outcome.Details,
            Outcome = outcome,
            PreTranscodeEncoder = preTranscodeEncoder,
            PreTranscodeHardwareFallback = preTranscodeHwFallback,
            PreTranscodeFallbackReason = preTranscodeFallbackReason,
            PreTranscodeHdrDegraded = preTranscodeHdrDegraded
        };
    }
}
