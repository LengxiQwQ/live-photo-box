using System;
using System.Buffers.Binary;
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

    internal enum SniffedImageKind
    {
        Unknown = 0,
        Jpeg = 1,
        Heic = 2,
        Other = 3
    }

    internal enum SniffedVideoKind
    {
        Unknown = 0,
        IsoBmff = 1,
        NonIsoBmff = 2
    }

    private const int MagicSniffHeaderBytes = 64;

    private static int TryReadFileHeader(string path, Span<byte> buffer)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int total = 0;
            while (total < buffer.Length)
            {
                int read = fs.Read(buffer[total..]);
                if (read <= 0)
                    break;
                total += read;
            }
            return total;
        }
        catch
        {
            return -1;
        }
    }

    private static bool IsFourCc(ReadOnlySpan<byte> span, char a, char b, char c, char d) =>
        span.Length >= 4 &&
        span[0] == (byte)a &&
        span[1] == (byte)b &&
        span[2] == (byte)c &&
        span[3] == (byte)d;

    private static bool IsHeicSpecificBrand(ReadOnlySpan<byte> brand) =>
        IsFourCc(brand, 'h', 'e', 'i', 'c') ||
        IsFourCc(brand, 'h', 'e', 'i', 'x') ||
        IsFourCc(brand, 'h', 'e', 'v', 'c') ||
        IsFourCc(brand, 'h', 'e', 'v', 'x') ||
        IsFourCc(brand, 'h', 'e', 'i', 'm') ||
        IsFourCc(brand, 'h', 'e', 'i', 's');

    private static bool IsHeifGenericBrand(ReadOnlySpan<byte> brand) =>
        IsFourCc(brand, 'm', 'i', 'f', '1') ||
        IsFourCc(brand, 'm', 's', 'f', '1');

    internal static SniffedImageKind SniffImageContainer(ReadOnlySpan<byte> header)
    {
        if (header.Length < 2)
            return SniffedImageKind.Unknown;

        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return SniffedImageKind.Jpeg;

        if (header.Length >= 12 && IsFourCc(header.Slice(4, 4), 'f', 't', 'y', 'p'))
        {
            uint boxSize = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            if (boxSize == 0 || (boxSize >= 12 && boxSize <= 1024 * 1024))
            {
                ReadOnlySpan<byte> majorBrand = header.Slice(8, 4);
                if (IsHeicSpecificBrand(majorBrand) || IsHeifGenericBrand(majorBrand))
                    return SniffedImageKind.Heic;

                bool isAvifMajor = IsFourCc(majorBrand, 'a', 'v', 'i', 'f') ||
                                   IsFourCc(majorBrand, 'a', 'v', 'i', 's');
                int scanLimit = boxSize == 0
                    ? header.Length
                    : (int)Math.Min((uint)header.Length, boxSize);
                for (int offset = 16; offset + 4 <= scanLimit; offset += 4)
                {
                    ReadOnlySpan<byte> compat = header.Slice(offset, 4);
                    if (IsHeicSpecificBrand(compat) || (!isAvifMajor && IsHeifGenericBrand(compat)))
                        return SniffedImageKind.Heic;
                }
            }
        }

        if (header.Length >= 4 || (header[0] == (byte)'B' && header[1] == (byte)'M'))
            return SniffedImageKind.Other;

        return SniffedImageKind.Unknown;
    }

    internal static SniffedImageKind SniffImageContainer(string path)
    {
        Span<byte> header = stackalloc byte[MagicSniffHeaderBytes];
        int read = TryReadFileHeader(path, header);
        return read <= 0 ? SniffedImageKind.Unknown : SniffImageContainer(header[..read]);
    }

    internal static SniffedVideoKind SniffVideoContainer(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4)
            return SniffedVideoKind.Unknown;

        if (header.Length >= 8)
        {
            uint boxSize = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            ReadOnlySpan<byte> boxType = header.Slice(4, 4);

            if (IsFourCc(boxType, 'f', 't', 'y', 'p'))
            {
                if (header.Length >= 12 && (boxSize == 0 || (boxSize >= 12 && boxSize <= 1024 * 1024)))
                    return SniffedVideoKind.IsoBmff;
            }
            else if (IsFourCc(boxType, 'm', 'o', 'o', 'v') ||
                     IsFourCc(boxType, 'm', 'd', 'a', 't') ||
                     IsFourCc(boxType, 'w', 'i', 'd', 'e') ||
                     IsFourCc(boxType, 'f', 'r', 'e', 'e') ||
                     IsFourCc(boxType, 's', 'k', 'i', 'p') ||
                     IsFourCc(boxType, 'p', 'd', 'i', 'n'))
            {
                bool validSize = boxSize == 0 ||
                                 boxSize >= 8 ||
                                 (boxSize == 1 && header.Length >= 16 &&
                                  BinaryPrimitives.ReadUInt64BigEndian(header.Slice(8, 8)) >= 16);
                if (validSize)
                    return SniffedVideoKind.IsoBmff;
            }
        }

        return SniffedVideoKind.NonIsoBmff;
    }

    internal static SniffedVideoKind SniffVideoContainer(string path)
    {
        Span<byte> header = stackalloc byte[MagicSniffHeaderBytes];
        int read = TryReadFileHeader(path, header);
        return read <= 0 ? SniffedVideoKind.Unknown : SniffVideoContainer(header[..read]);
    }

    private static ImageContainer InferImageContainerByContentOrPath(string path) =>
        SniffImageContainer(path) switch
        {
            SniffedImageKind.Jpeg => ImageContainer.Jpeg,
            SniffedImageKind.Heic => ImageContainer.Heic,
            SniffedImageKind.Other => ImageContainer.Jpeg,
            _ => OutputProfileResolver.InferImageContainerFromPath(path)
        };

    private static VideoContainer InferVideoContainerByContentOrPath(string path)
    {
        Span<byte> header = stackalloc byte[MagicSniffHeaderBytes];
        int read = TryReadFileHeader(path, header);
        if (read >= 12 &&
            IsFourCc(header.Slice(4, 4), 'f', 't', 'y', 'p') &&
            IsFourCc(header.Slice(8, 4), 'q', 't', ' ', ' '))
        {
            return VideoContainer.Mov;
        }
        return OutputProfileResolver.InferVideoContainerFromPath(path);
    }

    internal static MediaFormatRequirement BuildLiveSourcePrepRequirement(
        MediaFormatRequirement baseRequirement,
        bool keepVideoStabilizationEdges,
        bool preferHardwareAcceleration,
        bool discardSourceCoverImage)
    {
        ArgumentNullException.ThrowIfNull(baseRequirement);
        return baseRequirement with
        {
            ImageContainer = discardSourceCoverImage ? ImageContainer.Unknown : baseRequirement.ImageContainer,
            KeepVideoStabilizationEdges = keepVideoStabilizationEdges,
            UnspecifiedImageOrientationHandling = UnspecifiedImageOrientationHandling.UseStoredPixels,
            PreferHardwareAcceleration = preferHardwareAcceleration
        };
    }

    internal static long? ResolveUnmodifiedSourceCoverTimestampUs(
        NeutralTimingSemantics? neutralTiming,
        TimingFacts? sourceTiming)
    {
        if (neutralTiming?.CoverTimestampUs is long verifiedCoverUs && verifiedCoverUs >= 0)
            return verifiedCoverUs;

        if (sourceTiming is null || sourceTiming.CoverTimestampUs < 0)
            return null;

        if (neutralTiming?.DurationUs is long knownDurationUs && knownDurationUs > 0 &&
            sourceTiming.CoverTimestampUs >= knownDurationUs)
        {
            return null;
        }

        if (sourceTiming.CoverTimestampUs > 0)
            return sourceTiming.CoverTimestampUs;

        // CoverTimestampUs == 0: distinguish a valid frame-0 cover from zero-initialized / absent TimingFacts.
        return (sourceTiming.CoverFrameIndex >= 0 && sourceTiming.TotalFrames > 0) ||
               sourceTiming.HasPrimaryTimestamp
            ? 0L
            : null;
    }

    internal static long? ResolveFinalKeyPhotoTimestampUs(
        EditDraftState draft,
        EditCoverSelection effectiveCover,
        long? keyPhotoTimestampUs,
        bool coverExtractedFromCleanVideo,
        bool videoTimelineEdited,
        long? imageCoverUs,
        bool hasReplacedCover,
        long? finalEditedVideoDurationUs)
    {
        // When the cover image was extracted from a specific frame on an unmodified timeline and
        // still follows that frame, keep Native's AV_ROUND_UP SelectedPtsUs authoritative instead
        // of overwriting it with a potentially stale/cached LinkedTimelineUs from D3D11 preview.
        bool preferExtractedCoverPts = coverExtractedFromCleanVideo &&
                                       keyPhotoTimestampUs.HasValue &&
                                       !videoTimelineEdited &&
                                       effectiveCover.FollowsClip &&
                                       draft.Position is not { FollowsFrame: false };

        if (!preferExtractedCoverPts)
        {
            // The still can be an independent photo, or even a frame that has
            // since been removed. Never reinterpret its source time as output time.
            if (draft.Position is { } position)
            {
                keyPhotoTimestampUs = position.TimelineUs;
            }
            else if (draft.CoverSelection is { } coverSel &&
                     (coverSel.LinkedTimelineUs.HasValue || !coverSel.FollowsClip))
            {
                keyPhotoTimestampUs = coverSel.LinkedTimelineUs;
            }
            else if (imageCoverUs.HasValue && !hasReplacedCover)
            {
                keyPhotoTimestampUs = imageCoverUs;
            }
        }

        // Always clamp the final cover timestamp within the actual edited motion duration.
        if (keyPhotoTimestampUs is long finalCoverUs)
        {
            finalCoverUs = Math.Max(0L, finalCoverUs);
            if (finalEditedVideoDurationUs is > 0L)
                finalCoverUs = Math.Min(finalCoverUs, Math.Max(0L, finalEditedVideoDurationUs.Value - 1L));
            keyPhotoTimestampUs = finalCoverUs;
        }

        return keyPhotoTimestampUs;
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
        SniffedImageKind sourceImageKind = (!isSourceVideo && !isImageSequence)
            ? SniffImageContainer(fullSourceImage)
            : SniffedImageKind.Unknown;
        bool ordinaryImage = !isSourceVideo && !isImageSequence &&
                             sourceImageKind == SniffedImageKind.Other;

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
            ? InferImageContainerByContentOrPath(fullReplacedCover)
            : (isSourceVideo
                ? ImageContainer.Jpeg
                : (isImageSequence
                    ? InferImageContainerByContentOrPath(fullSourceImage)
                    : facts?.PrimaryImage.Container ?? InferImageContainerByContentOrPath(fullSourceImage)));

        VideoContainer sourceVideoContainer = fullReplacedVideo is not null
            ? InferVideoContainerByContentOrPath(fullReplacedVideo)
            : (isImageSequence
                ? VideoContainer.Mp4
                : (isSourceVideo
                    ? InferVideoContainerByContentOrPath(fullSourceImage)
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

        bool preferHardware = HardwareService.ShouldPreferHardwareAcceleration();
        var prepRequirement = BuildLiveSourcePrepRequirement(
            profile.MediaRequirement,
            structuredOptions.KeepVideoStabilizationEdges,
            preferHardware,
            discardSourceCoverImage: false);

        string primaryImageInputPath;
        string cleanVideoPath;
        long? keyPhotoTimestampUs = null;
        bool coverExtractedFromCleanVideo = false;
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
                    var retainedPrepRequirement = BuildLiveSourcePrepRequirement(
                        profile.MediaRequirement,
                        structuredOptions.KeepVideoStabilizationEdges,
                        preferHardware,
                        discardSourceCoverImage: true);
                    var original = await new NeutralMediaService().TryCreateNeutralBundleAsync(
                        fullSourceImage, fullSourceVideo, workspace, retainedPrepRequirement,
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
            bool discardSourceCoverImage =
                fullReplacedCover is not null ||
                imageCover is not null ||
                (evaluation.HasCoverChange &&
                 (coverFrameIndex.HasValue || coverSourceUs.HasValue || !string.IsNullOrWhiteSpace(externalCoverVideoPath)));

            if (fullReplacedCover is not null && fullReplacedVideo is not null)
            {
                // Both cover and motion video are replaced; no neutral media from the original source is consumed.
                cleanVideoPath = fullReplacedVideo;
                primaryImageInputPath = fullReplacedCover;
                keyPhotoTimestampUs = null;
            }
            else
            {
                var livePrepRequirement = BuildLiveSourcePrepRequirement(
                    profile.MediaRequirement,
                    structuredOptions.KeepVideoStabilizationEdges,
                    preferHardware,
                    discardSourceCoverImage);

                var prepAttempt = await new NeutralMediaService().TryCreateNeutralBundleAsync(
                    fullSourceImage,
                    fullSourceVideo,
                    workspace,
                    livePrepRequirement,
                    PreservationPolicy.BestEffort,
                    token).ConfigureAwait(false);

                if (!prepAttempt.Succeeded || prepAttempt.Bundle is not { } bundle)
                {
                    throw prepAttempt.Failure ?? new InvalidDataException(
                        "Failed to prepare clean neutral media bundle from source live photo.");
                }

                if (bundle.PreparationExecution is { } prepExec)
                {
                    if ((!discardSourceCoverImage && prepExec.Image?.Truth.HdrGainMap == ConversionComponentOutcome.Degraded) ||
                        (fullReplacedVideo is null && prepExec.Videos.Any(v => v.Truth.HdrGainMap == ConversionComponentOutcome.Degraded)))
                    {
                        preTranscodeHdrDegraded = true;
                    }
                    if (fullReplacedVideo is null && prepExec.Videos.Any(v => v.HardwareFallbackOccurred))
                    {
                        preTranscodeHwFallback = true;
                        string? rawReason = prepExec.Videos
                            .Where(v => v.HardwareFallbackOccurred)
                            .Select(v => v.HardwareFallbackReason)
                            .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
                        preTranscodeFallbackReason = LocalInsights.NormalizeFallbackKey(rawReason);
                    }
                    var reencodedVid = fullReplacedVideo is null
                        ? prepExec.Videos.LastOrDefault(v => !v.RemuxUsed && !v.StreamCopied)
                        : null;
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
                    coverExtractedFromCleanVideo = !externalCoverClip && keyPhotoTimestampUs.HasValue;
                }
                else
                {
                    primaryImageInputPath = cleanImagePath;

                    if (fullReplacedVideo is null)
                        keyPhotoTimestampUs = ResolveUnmodifiedSourceCoverTimestampUs(bundle.Semantics.Timing, facts?.Timing);
                }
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
                coverExtractedFromCleanVideo = !externalCoverClip && keyPhotoTimestampUs.HasValue;
            }
            else
            {
                primaryImageInputPath = fullSourceImage;
                keyPhotoTimestampUs = null;
            }
        }

        bool needsVideoContainerNormalization = !videoAlreadyEncodedBySequence &&
            !string.IsNullOrEmpty(cleanVideoPath) &&
            SniffVideoContainer(cleanVideoPath) == SniffedVideoKind.NonIsoBmff;

        if (!videoAlreadyEncodedBySequence && !string.IsNullOrEmpty(cleanVideoPath) &&
            (evaluation.HasTrimChange || evaluation.HasTransformChange || evaluation.HasAudioChange ||
             evaluation.HasFrameEdits || hasCanvasFitChange || needsVideoContainerNormalization))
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

        bool videoTimelineEdited = videoAlreadyEncodedBySequence ||
                                   evaluation.HasTrimChange ||
                                   evaluation.HasFrameEdits ||
                                   request.Draft.HasModifiedTimelineClips(request.Document);

        keyPhotoTimestampUs = ResolveFinalKeyPhotoTimestampUs(
            request.Draft,
            effectiveCover,
            keyPhotoTimestampUs,
            coverExtractedFromCleanVideo,
            videoTimelineEdited,
            imageCoverUs,
            fullReplacedCover != null,
            finalEditedVideoDurationUs);

        // Ensure non-JPEG/HEIC cover images (e.g. PNG/WebP/BMP from ImageSequence or manual replacement,
        // including files disguised with a .jpg/.heic extension) are converted to a valid Live Photo
        // primary container (JPEG/HEIC) before metadata/merge stages.
        SniffedImageKind coverKind = SniffImageContainer(primaryImageInputPath);
        string coverExtLower = Path.GetExtension(primaryImageInputPath).ToLowerInvariant();
        if (coverKind is not (SniffedImageKind.Jpeg or SniffedImageKind.Heic))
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
        else if ((coverKind == SniffedImageKind.Jpeg && coverExtLower is not (".jpg" or ".jpeg")) ||
                 (coverKind == SniffedImageKind.Heic && coverExtLower is not (".heic" or ".heif")))
        {
            string alignedExt = coverKind == SniffedImageKind.Heic ? ".heic" : ".jpg";
            string alignedCover = workspace.AllocateFilePath("cover-container-aligned", alignedExt);
            File.Copy(primaryImageInputPath, alignedCover, overwrite: false);
            primaryImageInputPath = alignedCover;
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
