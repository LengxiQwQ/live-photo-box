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
    public static IReadOnlyList<TargetProtocol> SupportedTargetProtocols { get; } =
    [
        TargetProtocol.GoogleMotionPhotoV2,
        TargetProtocol.OppoLivePhoto,
        TargetProtocol.SamsungMotionPhoto,
        TargetProtocol.HuaweiMovingPhoto,
        TargetProtocol.VivoLivePhoto,
        TargetProtocol.AppleLivePhoto,
        TargetProtocol.VivoLegacyDualFile,
        TargetProtocol.GoogleMicroVideoV1
    ];

    private static readonly OutputMediaFormat[] OrderedFormats =
    [
        OutputMediaFormat.JpegMp4,
        OutputMediaFormat.JpegMov,
        OutputMediaFormat.HeicMp4,
        OutputMediaFormat.HeicMov,
        OutputMediaFormat.HeicMp4Hevc
    ];

    /// <summary>
    /// 查询指定目标协议受支持的封装格式列表（单一权威来源于 OutputProfile）。
    /// </summary>
    public static IReadOnlyList<OutputMediaFormat> GetSupportedFormatsForProtocol(TargetProtocol protocol)
    {
        return OrderedFormats
            .Where(fmt => OutputProfile.IsSupported(protocol, fmt))
            .ToArray();
    }

    /// <summary>
    /// 根据来源协议与用户草稿选择，解析最终目标 OutputProfile。
    /// </summary>
    public static OutputProfile ResolveOutputProfile(
        SourceProtocol sourceProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        TargetProtocol? requestedProtocol,
        OutputMediaFormat? requestedFormat)
    {
        return ResolveOutputProfileWithOptions(
            sourceProtocol, sourceImg, sourceVid, requestedProtocol, requestedFormat).Profile;
    }

    /// <summary>
    /// 根据当前打开文档与草稿（含制作模式下替换的封面/视频与默认协议规则），解析最终目标 OutputProfile。
    /// </summary>
    public static OutputProfile ResolveEffectiveOutputProfile(EditDocument document, EditDraftState draft)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(draft);

        bool isSourceVideo = document.MediaKind == EditMediaKind.Video;
        bool isImageSequence = document.MediaKind == EditMediaKind.ImageSequence;
        ImageContainer img = !string.IsNullOrWhiteSpace(draft.ReplacedCoverPath)
            ? InferImageContainerFromPath(draft.ReplacedCoverPath)
            : (isSourceVideo || isImageSequence || document.ImageContainer == ImageContainer.Unknown
                ? (isImageSequence ? InferImageContainerFromPath(document.PrimaryPath) : ImageContainer.Jpeg)
                : document.ImageContainer);

        VideoContainer vid = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath)
            ? InferVideoContainerFromPath(draft.ReplacedVideoPath)
            : (isImageSequence
                ? VideoContainer.Mp4
                : (document.VideoContainer != VideoContainer.Unknown
                    ? document.VideoContainer
                    : (isSourceVideo ? InferVideoContainerFromPath(document.PrimaryPath) : VideoContainer.Unknown)));

        TargetProtocol? requestedProtocol = draft.TargetProtocol;
        if (!document.IsLivePhoto && requestedProtocol is null)
            requestedProtocol = TargetProtocol.GoogleMotionPhotoV2;

        return ResolveOutputProfile(
            document.SourceProtocol,
            img,
            vid,
            requestedProtocol,
            draft.TargetMediaFormat);
    }

    private static ImageContainer InferImageContainerFromPath(string? path)
    {
        string ext = Path.GetExtension(path ?? string.Empty);
        return ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)
            ? ImageContainer.Heic
            : ImageContainer.Jpeg;
    }

    private static VideoContainer InferVideoContainerFromPath(string? path)
    {
        string ext = Path.GetExtension(path ?? string.Empty);
        return ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            ? VideoContainer.Mov
            : VideoContainer.Mp4;
    }

    /// <summary>
    /// 获取目标配置文件推荐的输出主图扩展名。
    /// </summary>
    public static string GetRecommendedOutputExtension(OutputProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.MediaRequirement.ImageContainer == ImageContainer.Heic ? ".heic" : ".jpg";
    }

    internal static (OutputProfile Profile, StructuredMergeOptions Options) ResolveOutputProfileWithOptions(
        SourceProtocol sourceProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        TargetProtocol? requestedProtocol,
        OutputMediaFormat? requestedFormat,
        VideoCodec sourceVidCodec = VideoCodec.Unknown)
    {
        if (requestedProtocol is null)
        {
            var mapped = MapKeepOriginalProfile(sourceProtocol, sourceImg, sourceVid, sourceVidCodec);
            if (requestedFormat.HasValue && OutputProfile.IsSupported(mapped.Profile.TargetProtocol, requestedFormat.Value))
            {
                return (OutputProfile.Create(mapped.Profile.TargetProtocol, requestedFormat.Value), mapped.Options);
            }
            return mapped;
        }

        TargetProtocol targetProtocol = requestedProtocol.Value;
        IReadOnlyList<OutputMediaFormat> supported = GetSupportedFormatsForProtocol(targetProtocol);
        if (supported.Count == 0)
            throw new NotSupportedException($"Target protocol '{targetProtocol}' has no supported media formats.");

        OutputMediaFormat targetFormat;
        if (requestedFormat.HasValue && OutputProfile.IsSupported(targetProtocol, requestedFormat.Value))
        {
            targetFormat = requestedFormat.Value;
        }
        else
        {
            targetFormat = PickPreferredFormat(targetProtocol, sourceImg, sourceVid, supported);
        }

        var options = new StructuredMergeOptions
        {
            SamsungVariant = SamsungTargetVariant.Mpv3,
            HuaweiVariant = sourceProtocol == SourceProtocol.HonorMovingPhoto
                ? HuaweiTargetVariant.HonorV2
                : HuaweiTargetVariant.HuaweiV6
        };

        return (OutputProfile.Create(targetProtocol, targetFormat), options);
    }

    private static OutputMediaFormat PickPreferredFormat(
        TargetProtocol targetProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        IReadOnlyList<OutputMediaFormat> supported)
    {
        bool preferHeic = sourceImg == ImageContainer.Heic;
        bool preferMov = sourceVid == VideoContainer.Mov;

        if (preferHeic)
        {
            var heicExact = supported.FirstOrDefault(f =>
                OutputProfile.Create(targetProtocol, f).MediaRequirement.ImageContainer == ImageContainer.Heic &&
                OutputProfile.Create(targetProtocol, f).MediaRequirement.VideoContainer == (preferMov ? VideoContainer.Mov : VideoContainer.Mp4));
            if (OutputProfile.IsSupported(targetProtocol, heicExact) &&
                OutputProfile.Create(targetProtocol, heicExact).MediaRequirement.ImageContainer == ImageContainer.Heic)
            {
                return heicExact;
            }

            foreach (var f in supported)
            {
                if (OutputProfile.Create(targetProtocol, f).MediaRequirement.ImageContainer == ImageContainer.Heic)
                    return f;
            }
        }
        else
        {
            foreach (var f in supported)
            {
                var req = OutputProfile.Create(targetProtocol, f).MediaRequirement;
                if (req.ImageContainer == ImageContainer.Jpeg &&
                    req.VideoContainer == (preferMov ? VideoContainer.Mov : VideoContainer.Mp4))
                {
                    return f;
                }
            }
            foreach (var f in supported)
            {
                if (OutputProfile.Create(targetProtocol, f).MediaRequirement.ImageContainer == ImageContainer.Jpeg)
                    return f;
            }
        }

        return supported[0];
    }

    internal static (OutputProfile Profile, StructuredMergeOptions Options)? TryMapKeepOriginalProfile(
        SourceProtocol sourceProtocol,
        ImageContainer img,
        VideoContainer vid,
        VideoCodec vidCodec = VideoCodec.Unknown)
    {
        return sourceProtocol switch
        {
            SourceProtocol.GoogleMicroVideoV1 => (
                OutputProfile.Create(
                    TargetProtocol.GoogleMicroVideoV1,
                    vid == VideoContainer.Mov ? OutputMediaFormat.JpegMov : OutputMediaFormat.JpegMp4),
                new StructuredMergeOptions()),

            SourceProtocol.GoogleMotionPhotoV2 => (
                OutputProfile.Create(
                    TargetProtocol.GoogleMotionPhotoV2,
                    img == ImageContainer.Heic
                        ? OutputMediaFormat.HeicMov
                        : (vid == VideoContainer.Mov ? OutputMediaFormat.JpegMov : OutputMediaFormat.JpegMp4)),
                new StructuredMergeOptions()),

            SourceProtocol.OppoLivePhoto => (
                OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4),
                new StructuredMergeOptions()),

            SourceProtocol.VivoLivePhoto => (
                OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4),
                new StructuredMergeOptions()),

            SourceProtocol.VivoLegacyDualFile => (
                OutputProfile.Create(TargetProtocol.VivoLegacyDualFile, OutputMediaFormat.JpegMp4),
                new StructuredMergeOptions()),

            SourceProtocol.SamsungMotionPhotoJpeg => (
                OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4),
                new StructuredMergeOptions { SamsungVariant = SamsungTargetVariant.Mpv3 }),

            SourceProtocol.SamsungMotionPhotoHeic => (
                OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4),
                new StructuredMergeOptions { SamsungVariant = SamsungTargetVariant.Mpv3 }),

            SourceProtocol.HuaweiMovingPhoto => (
                OutputProfile.Create(
                    TargetProtocol.HuaweiMovingPhoto,
                    img == ImageContainer.Heic
                        ? (vidCodec == VideoCodec.Hevc ? OutputMediaFormat.HeicMp4Hevc : OutputMediaFormat.HeicMp4)
                        : OutputMediaFormat.JpegMp4),
                new StructuredMergeOptions { HuaweiVariant = HuaweiTargetVariant.HuaweiV6 }),

            SourceProtocol.HonorMovingPhoto => (
                OutputProfile.Create(
                    TargetProtocol.HuaweiMovingPhoto,
                    img == ImageContainer.Heic
                        ? (vidCodec == VideoCodec.Hevc ? OutputMediaFormat.HeicMp4Hevc : OutputMediaFormat.HeicMp4)
                        : OutputMediaFormat.JpegMp4),
                new StructuredMergeOptions { HuaweiVariant = HuaweiTargetVariant.HonorV2 }),

            SourceProtocol.AppleLivePhoto => (
                OutputProfile.Create(
                    TargetProtocol.AppleLivePhoto,
                    img == ImageContainer.Heic ? OutputMediaFormat.HeicMov : OutputMediaFormat.JpegMov),
                new StructuredMergeOptions()),

            _ => null
        };
    }

    private static (OutputProfile Profile, StructuredMergeOptions Options) MapKeepOriginalProfile(
        SourceProtocol sourceProtocol,
        ImageContainer img,
        VideoContainer vid,
        VideoCodec vidCodec = VideoCodec.Unknown)
    {
        return TryMapKeepOriginalProfile(sourceProtocol, img, vid, vidCodec) ?? (
            OutputProfile.Create(
                TargetProtocol.GoogleMotionPhotoV2,
                img == ImageContainer.Heic ? OutputMediaFormat.HeicMov : OutputMediaFormat.JpegMp4),
            new StructuredMergeOptions());
    }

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

        string fullSourceImage = Path.GetFullPath(primaryPath);
        string? fullSourceVideo = string.IsNullOrWhiteSpace(request.Document.MotionPath)
            ? null
            : Path.GetFullPath(request.Document.MotionPath);
        string? fullReplacedCover = string.IsNullOrWhiteSpace(request.Draft.ReplacedCoverPath)
            ? null
            : Path.GetFullPath(request.Draft.ReplacedCoverPath);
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
        var selectedImage = request.Draft.VideoClips.FirstOrDefault(c => c.ClipId == request.Draft.SelectedCoverClipId);
        string? imageCover = selectedImage?.DisplayImagePath;
        long? imageCoverUs = imageCover == null ? null :
            request.Draft.VideoClips.TakeWhile(c => c != selectedImage).Sum(c => c.DurationUs);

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
            bool hasSelectedFrameCover = request.Draft.SelectedCoverFrameIndex.HasValue ||
                                         request.Draft.SelectedCoverTimestampUs.HasValue;
            if (fullReplacedCover is null && !hasSelectedFrameCover)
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
                // User is explicitly composing an orphan still image (e.g., vivo legacy JPEG or
                // MPF+Apple-CID JPEG without its original companion) with a motion video.
                // Inspect the image component independently so downstream UserComposition cleans
                // the orphan pairing marker while preserving GainMap / MPF carriers.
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
            ? InferImageContainerFromPath(fullReplacedCover)
            : (isSourceVideo
                ? ImageContainer.Jpeg
                : (isImageSequence
                    ? InferImageContainerFromPath(fullSourceImage)
                    : facts?.PrimaryImage.Container ?? ImageContainer.Jpeg));

        VideoContainer sourceVideoContainer = fullReplacedVideo is not null
            ? InferVideoContainerFromPath(fullReplacedVideo)
            : (isImageSequence
                ? VideoContainer.Mp4
                : (isSourceVideo
                    ? InferVideoContainerFromPath(fullSourceImage)
                    : (facts?.MotionVideo?.Container ?? VideoContainer.Unknown)));

        VideoCodec sourceVideoCodec = fullReplacedVideo is not null || isImageSequence || isSourceVideo
            ? VideoCodec.Unknown
            : (facts?.MotionVideo?.Codec ?? VideoCodec.Unknown);

        (OutputProfile profile, StructuredMergeOptions structuredOptions) = ResolveOutputProfileWithOptions(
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

        var workspaceAttempt = MediaWorkspace.TryCreate(token);
        if (workspaceAttempt.Failure is { } workspaceFailure)
            throw workspaceFailure;

        using var workspace = workspaceAttempt.Workspace!;

        bool keepEdges = request.KeepVideoStabilizationEdges
                         ?? AppSettingsService.GetValue("KeepVideoStabilizationEdges", false);
        bool metadataOnly = sourceIsLive && evaluation.HasMetadataChange && !evaluation.HasCoverChange &&
            !evaluation.HasVideoAssetChange && !evaluation.HasTransformChange && !evaluation.HasTrimChange &&
            !evaluation.HasAudioChange && !evaluation.HasFrameEdits && !evaluation.HasProtocolOrFormatChange;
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
                request.Draft.SelectedCoverTimestampUs ?? 0L, request.Draft.SelectedCoverFrameIndex ?? -1,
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
                PreferHardware: HardwareService.ShouldPreferHardwareAcceleration());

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
            else if (request.Draft.Position is { FollowsFrame: false } && request.Draft.SelectedCoverFrameIndex.HasValue)
            {
                // The last source clip can be deleted while inserted pictures remain.
                // The retained photo still comes from the original motion track.
                string? source = fullReplacedVideo ?? (isSourceVideo ? fullSourceImage : fullSourceVideo);
                string? metadata = null;
                if (sourceIsLive && fullReplacedVideo == null)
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
                     request.Draft.SelectedCoverClipId is null && !request.Draft.SelectedCoverFrameIndex.HasValue)
            {
                primaryImageInputPath = fullSourceImage;
                keyPhotoTimestampUs = 0L;
            }
            else if (sourceIsLive && request.Draft.SelectedCoverClipId is null && !request.Draft.SelectedCoverFrameIndex.HasValue)
            {
                // Original live photo cover preserved when only replacing motion track with images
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
                if (request.Draft.SelectedCoverClipId is Guid coverClipId)
                    coverClip = proj.FindVideoClip(coverClipId);
                if (coverClip is null && request.Draft.SelectedCoverFrameIndex is int coverIdx &&
                    coverIdx >= 0 && coverIdx < proj.VideoClips.Count)
                    coverClip = proj.VideoClips[coverIdx];
                if (coverClip is null && request.Draft.VideoClips.Count == 0 &&
                    request.Draft.SelectedCoverTimestampUs is long coverTime)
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
                     (request.Draft.SelectedCoverFrameIndex.HasValue || request.Draft.SelectedCoverTimestampUs.HasValue))
            {
                bool externalCoverClip = selectedImage is { Kind: TimelineClipKind.ExternalVideo, AssetPath.Length: > 0 };
                string coverSourceVideo = externalCoverClip ? selectedImage!.AssetPath! : cleanVideoPath;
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
            else if (request.Draft.SelectedCoverFrameIndex.HasValue || request.Draft.SelectedCoverTimestampUs.HasValue)
            {
                bool externalCoverClip = selectedImage is { Kind: TimelineClipKind.ExternalVideo, AssetPath.Length: > 0 };
                string coverSourceVideo = externalCoverClip ? selectedImage!.AssetPath! : cleanVideoPath;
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
            (evaluation.HasTrimChange || evaluation.HasTransformChange || evaluation.HasAudioChange || evaluation.HasFrameEdits))
        {
            VideoContainer targetVideoContainer = profile.MediaRequirement.VideoContainer == VideoContainer.Mov
                ? VideoContainer.Mov
                : VideoContainer.Mp4;
            string editedVideoExt = targetVideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
            string editedVideoPath = Path.Combine(workspace.RootDirectory, "draft_edited_video" + editedVideoExt);
            var editOptions = new NativeMediaService.EditVideoOptions
            {
                TargetContainer = targetVideoContainer,
                TargetCodec = profile.MediaRequirement.VideoCodec == VideoCodec.Copy
                    ? VideoCodec.Unknown
                    : profile.MediaRequirement.VideoCodec,
                RotationDegrees = request.Draft.RotationDegrees,
                FlipHorizontal = request.Draft.FlipHorizontal,
                RemoveAudio = request.Draft.RemoveAudioTrack,
                VolumePercent = request.Draft.VolumePercent,
                PreferHardware = HardwareService.ShouldPreferHardwareAcceleration(),
                TrimStartUs = request.Draft.TrimStartUs ?? 0L,
                TrimEndUs = request.Draft.TrimEndUs ?? 0L
            };

            List<NativeMediaService.EditVideoFrameOp>? frameOps =
                (evaluation.HasFrameEdits || (!request.Draft.RemoveAudioTrack && request.Draft.MutedAudioRanges.Count > 0))
                    ? BuildFrameEditOps(request.Draft)
                    : null;

            var videoEditAttempt = frameOps is { Count: > 0 }
                ? await NativeMediaService.TryEditVideoFramesAsync(
                    cleanVideoPath,
                    editedVideoPath,
                    editOptions,
                    frameOps,
                    token).ConfigureAwait(false)
                : await NativeMediaService.TryEditVideoAsync(
                    cleanVideoPath,
                    editedVideoPath,
                    editOptions,
                    token).ConfigureAwait(false);

            if (!videoEditAttempt.Succeeded)
            {
                throw videoEditAttempt.Failure ?? new InvalidOperationException(
                    videoEditAttempt.Diagnostic ?? "Native video edit failed.");
            }

            cleanVideoPath = editedVideoPath;
            preTranscodeReencoded = true;
            if (!string.IsNullOrWhiteSpace(videoEditAttempt.Output?.EncoderName))
            {
                string norm = LocalInsights.NormalizeEncoder(videoEditAttempt.Output.EncoderName);
                if (!string.IsNullOrEmpty(norm)) preTranscodeEncoder = norm;
            }
            if (request.Draft.Position == null && keyPhotoTimestampUs.HasValue)
            {
                long shiftedUs = keyPhotoTimestampUs.Value;
                if (request.Draft.HasModifiedTimelineClips(request.Document))
                {
                    var proj = TimelineProjection.Build(request.Draft.VideoClips, request.Draft.AudioClips);
                    bool selectedIsExternalVideo = selectedImage is { Kind: TimelineClipKind.ExternalVideo };
                    // 在有序片段中优先按 SelectedCoverClipId 定位封面源时间对应的新有效时间轴位置
                    bool remapped = false;
                    var held = proj.VideoClips.FirstOrDefault(p =>
                        p.Clip.Original is { Kind: TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo } original &&
                        (p.Clip.ClipId == request.Draft.SelectedCoverClipId ||
                         (!selectedIsExternalVideo && request.Draft.SelectedCoverClipId == null &&
                          original.Kind == TimelineClipKind.VideoSource && shiftedUs >= original.Start && shiftedUs < original.End)));
                    if (held.Clip != null)
                    {
                        shiftedUs = held.TimelineStartUs;
                        remapped = true;
                    }
                    else if (request.Draft.SelectedCoverClipId is Guid preferredCoverClipId &&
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
                else if (request.Draft.TrimStartUs is long trimStartUs && trimStartUs > 0)
                {
                    shiftedUs = Math.Max(0L, shiftedUs - trimStartUs);
                }

                if (videoEditAttempt.Output is { DurationUs: > 0 } editedInfo)
                    shiftedUs = Math.Min(shiftedUs, Math.Max(0L, (long)editedInfo.DurationUs - 1L));
                keyPhotoTimestampUs = shiftedUs;
            }
        }

        // The still can be an independent photo, or even a frame that has
        // since been removed. Never reinterpret its source time as output time.
        if (request.Draft.Position is { } position)
        {
            keyPhotoTimestampUs = position.TimelineUs;
            if (keyPhotoTimestampUs is long time && evaluation.HasTrimChange && !request.Draft.HasModifiedTimelineClips(request.Document))
            {
                long start = request.Draft.TrimStartUs ?? 0;
                keyPhotoTimestampUs = time < start || time >= (request.Draft.TrimEndUs ?? long.MaxValue)
                    ? null : time - start;
            }
        }
        else if (imageCoverUs.HasValue && fullReplacedCover == null)
            keyPhotoTimestampUs = imageCoverUs;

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

    internal static List<NativeMediaService.EditVideoFrameOp> BuildFrameEditOps(EditDraftState draft)
    {
        var ops = new List<NativeMediaService.EditVideoFrameOp>();

        // 优先走新版片段式波纹时间轴 EDL 指令（支持分割、真波纹删除、无损拖边、换序、定格、外图、独立音频段）
        if (draft.VideoClips.Count > 0)
        {
            foreach (var vc in draft.VideoClips)
            {
                if (vc.DurationUs <= 0L) continue;
                if (vc.DisplayImagePath is { Length: > 0 } imagePath)
                {
                    ops.Add(new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineImageClip,
                        FrameIndex: 0,
                        DurationUs: vc.DurationUs,
                        ImagePath: imagePath));
                }
                else if (vc.Kind == TimelineClipKind.VideoSource)
                {
                    ops.Add(new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineVideoSegment,
                        FrameIndex: 0,
                        DurationUs: vc.DurationUs,
                        StartUs: vc.SourceStartUs));
                }
                else if (vc.Kind == TimelineClipKind.FreezeFrame && vc.FreezeSourceFrameIndex >= 0)
                {
                    ops.Add(new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineFreezeClip,
                        FrameIndex: vc.FreezeSourceFrameIndex,
                        DurationUs: vc.DurationUs));
                }
                else if (vc.Kind == TimelineClipKind.ExternalVideo && !string.IsNullOrWhiteSpace(vc.AssetPath))
                {
                    ops.Add(new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineExternalVideoClip,
                        FrameIndex: 0,
                        DurationUs: vc.DurationUs,
                        ImagePath: vc.AssetPath,
                        StartUs: vc.SourceStartUs));
                }
            }

            if (!draft.RemoveAudioTrack)
            {
                NativeMediaService.EditVideoFrameOp? pendingAudio = null;
                long cursor = 0;
                var audioProjection = TimelineProjection.Build(draft.VideoClips, draft.AudioClips);
                if (audioProjection.HasConflictingAudioPlacement())
                    throw new InvalidOperationException("Timeline audio overlaps. Resolve the audio placement before exporting.");
                foreach (var audio in audioProjection.AudioClips.OrderBy(clip => clip.TimelineStartUs))
                {
                    if (audio.TimelineStartUs >= audioProjection.EffectiveVideoDurationUs) break;
                    var ac = audio.Clip;
                    long remaining = audioProjection.EffectiveVideoDurationUs - audio.TimelineStartUs;
                    if (ac.DurationUs > remaining) ac = ac with { SourceEndUs = ac.SourceStartUs + remaining };
                    if (ac.DurationUs <= 0L || ac.IsSilenceSpacer) continue;
                    if (audio.TimelineStartUs > cursor)
                    {
                        if (pendingAudio is { } beforeGap)
                            ops.Add(beforeGap);
                        ops.Add(new NativeMediaService.EditVideoFrameOp(
                            NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment, FrameIndex: 0,
                            DurationUs: audio.TimelineStartUs - cursor, IsSilenceOrMuted: true));
                        pendingAudio = null;
                    }
                    cursor = Math.Min(audio.TimelineEndUs, audioProjection.EffectiveVideoDurationUs);
                    bool isSilent = ac.IsMuted || ac.IsSilenceSpacer;
                    string? assetPath = !isSilent && !string.IsNullOrWhiteSpace(ac.AssetPath) ? ac.AssetPath : null;
                    if (pendingAudio is { } previous && previous.IsSilenceOrMuted == isSilent &&
                        (isSilent || (previous.VolumePercent == ac.VolumePercent &&
                          string.Equals(previous.ImagePath, assetPath, StringComparison.OrdinalIgnoreCase) &&
                          previous.StartUs + previous.DurationUs == ac.SourceStartUs)))
                    {
                        // Video-only frame edits may change the audio links without changing the sound.
                        // A single native span avoids micro-fades at each incidental boundary.
                        pendingAudio = previous with { DurationUs = previous.DurationUs + ac.DurationUs };
                        continue;
                    }
                    if (pendingAudio is { } completed)
                        ops.Add(completed);
                    pendingAudio = new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment,
                        FrameIndex: 0,
                        DurationUs: ac.DurationUs,
                        ImagePath: assetPath,
                        StartUs: ac.SourceStartUs,
                        VolumePercent: ac.VolumePercent,
                        IsSilenceOrMuted: isSilent);
                }
                if (pendingAudio is { } trailing)
                    ops.Add(trailing);
                if (audioProjection.EffectiveVideoDurationUs > cursor)
                    ops.Add(new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment, FrameIndex: 0,
                        DurationUs: audioProjection.EffectiveVideoDurationUs - cursor, IsSilenceOrMuted: true));
            }

            foreach (var kv in draft.ExternallyEditedFrames)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;
                ops.Add(new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.ReplaceImage,
                    kv.Key,
                    ImagePath: kv.Value));
            }

            return ops;
        }

        foreach (int deletedIdx in draft.DeletedFrameIndices)
        {
            ops.Add(new NativeMediaService.EditVideoFrameOp(
                NativeMediaService.EditVideoFrameOpKind.Delete,
                deletedIdx));
        }

        foreach (var kv in draft.ExternallyEditedFrames)
        {
            if (draft.DeletedFrameIndices.Contains(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                continue;
            ops.Add(new NativeMediaService.EditVideoFrameOp(
                NativeMediaService.EditVideoFrameOpKind.ReplaceImage,
                kv.Key,
                ImagePath: kv.Value));
        }

        foreach (var ins in draft.InsertedFrames)
        {
            if (ins.IsFreezeCopy && ins.AfterFrameIndex >= 0)
            {
                ops.Add(new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.FreezeCopy,
                    ins.AfterFrameIndex,
                    DurationUs: ins.DurationUs));
            }
            else if (!string.IsNullOrWhiteSpace(ins.ImagePath))
            {
                ops.Add(new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.InsertImage,
                    ins.AfterFrameIndex,
                    DurationUs: ins.DurationUs,
                    ImagePath: ins.ImagePath));
            }
        }

        if (!draft.RemoveAudioTrack && draft.MutedAudioRanges.Count > 0)
        {
            foreach (var mr in draft.MutedAudioRanges)
            {
                if (!mr.IsEmpty)
                {
                    ops.Add(new NativeMediaService.EditVideoFrameOp(
                        NativeMediaService.EditVideoFrameOpKind.MuteAudioRange,
                        FrameIndex: 0,
                        DurationUs: mr.DurationUs,
                        StartUs: mr.StartUs));
                }
            }
        }

        return ops;
    }
}
