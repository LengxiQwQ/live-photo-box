using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services.Protocols;

namespace LivePhotoBox.Services;

/// <summary>
/// Single source of truth for resolving target <see cref="OutputProfile"/> and protocol-specific
/// <see cref="StructuredMergeOptions"/> across both <see cref="EditSavePipeline"/> and
/// <see cref="CoverChangeService"/>, preserving source container and codec characteristics
/// (including Huawei / Honor HEIC+HEVC).
/// </summary>
public static class OutputProfileResolver
{
    /// <summary>
    /// Open target protocols exposed to the editor and UI (Fusion stays reserved/hidden).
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
    /// Returns all supported output media formats for <paramref name="protocol"/> in canonical UI order.
    /// </summary>
    public static IReadOnlyList<OutputMediaFormat> GetSupportedFormatsForProtocol(TargetProtocol protocol)
    {
        return OrderedFormats
            .Where(fmt => OutputProfile.IsSupported(protocol, fmt))
            .ToArray();
    }

    /// <summary>
    /// Resolves the target <see cref="OutputProfile"/> for the given source media facts and user overrides.
    /// </summary>
    public static OutputProfile Resolve(
        SourceProtocol sourceProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        TargetProtocol? requestedProtocol,
        OutputMediaFormat? requestedFormat,
        VideoCodec sourceVidCodec = VideoCodec.Unknown)
    {
        return ResolveWithOptions(
            sourceProtocol, sourceImg, sourceVid, requestedProtocol, requestedFormat, sourceVidCodec).Profile;
    }

    /// <summary>
    /// Resolves the effective <see cref="OutputProfile"/> for an open <see cref="EditDocument"/>
    /// and its <see cref="EditDraftState"/> (including replaced cover/video and default protocol rules).
    /// </summary>
    public static OutputProfile ResolveEffective(EditDocument document, EditDraftState draft)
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

        VideoCodec vidCodec = !string.IsNullOrWhiteSpace(draft.ReplacedVideoPath) || isImageSequence || isSourceVideo
            ? VideoCodec.Unknown
            : document.VideoCodec;

        TargetProtocol? requestedProtocol = draft.TargetProtocol;
        if (!document.IsLivePhoto && requestedProtocol is null)
            requestedProtocol = TargetProtocol.GoogleMotionPhotoV2;

        return Resolve(
            document.SourceProtocol,
            img,
            vid,
            requestedProtocol,
            draft.TargetMediaFormat,
            vidCodec);
    }

    /// <summary>
    /// Returns the recommended primary image file extension for <paramref name="profile"/>.
    /// </summary>
    public static string GetRecommendedOutputExtension(OutputProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.MediaRequirement.ImageContainer == ImageContainer.Heic ? ".heic" : ".jpg";
    }

    internal static (OutputProfile Profile, StructuredMergeOptions Options) ResolveWithOptions(
        SourceProtocol sourceProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        TargetProtocol? requestedProtocol,
        OutputMediaFormat? requestedFormat,
        VideoCodec sourceVidCodec = VideoCodec.Unknown)
    {
        if (requestedProtocol is null)
        {
            var mapped = MapKeepOriginal(sourceProtocol, sourceImg, sourceVid, sourceVidCodec);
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

        OutputMediaFormat targetFormat = requestedFormat.HasValue && OutputProfile.IsSupported(targetProtocol, requestedFormat.Value)
            ? requestedFormat.Value
            : PickPreferredFormat(targetProtocol, sourceImg, sourceVid, sourceVidCodec, supported);

        var options = new StructuredMergeOptions
        {
            SamsungVariant = SamsungTargetVariant.Mpv3,
            HuaweiVariant = sourceProtocol == SourceProtocol.HonorMovingPhoto
                ? HuaweiTargetVariant.HonorV2
                : HuaweiTargetVariant.HuaweiV6
        };

        return (OutputProfile.Create(targetProtocol, targetFormat), options);
    }

    internal static (OutputProfile Profile, StructuredMergeOptions Options)? TryMapKeepOriginal(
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

    internal static ImageContainer InferImageContainerFromPath(string? path)
    {
        string ext = Path.GetExtension(path ?? string.Empty);
        return ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)
            ? ImageContainer.Heic
            : ImageContainer.Jpeg;
    }

    internal static VideoContainer InferVideoContainerFromPath(string? path)
    {
        string ext = Path.GetExtension(path ?? string.Empty);
        return ext.Equals(".mov", StringComparison.OrdinalIgnoreCase)
            ? VideoContainer.Mov
            : VideoContainer.Mp4;
    }

    private static (OutputProfile Profile, StructuredMergeOptions Options) MapKeepOriginal(
        SourceProtocol sourceProtocol,
        ImageContainer img,
        VideoContainer vid,
        VideoCodec vidCodec)
    {
        return TryMapKeepOriginal(sourceProtocol, img, vid, vidCodec) ?? (
            OutputProfile.Create(
                TargetProtocol.GoogleMotionPhotoV2,
                img == ImageContainer.Heic ? OutputMediaFormat.HeicMov : OutputMediaFormat.JpegMp4),
            new StructuredMergeOptions());
    }

    private static OutputMediaFormat PickPreferredFormat(
        TargetProtocol targetProtocol,
        ImageContainer sourceImg,
        VideoContainer sourceVid,
        VideoCodec sourceVidCodec,
        IReadOnlyList<OutputMediaFormat> supported)
    {
        bool preferHeic = sourceImg == ImageContainer.Heic;
        bool preferMov = sourceVid == VideoContainer.Mov;

        if (preferHeic)
        {
            if (sourceVidCodec == VideoCodec.Hevc &&
                !preferMov &&
                supported.Contains(OutputMediaFormat.HeicMp4Hevc))
            {
                return OutputMediaFormat.HeicMp4Hevc;
            }

            foreach (var f in supported)
            {
                var req = OutputProfile.Create(targetProtocol, f).MediaRequirement;
                if (req.ImageContainer == ImageContainer.Heic &&
                    req.VideoContainer == (preferMov ? VideoContainer.Mov : VideoContainer.Mp4))
                {
                    return f;
                }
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
}
