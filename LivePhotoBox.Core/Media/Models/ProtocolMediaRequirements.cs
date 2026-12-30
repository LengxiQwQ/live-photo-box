using System;
using System.Collections.Generic;
using LivePhotoBox.Services;

namespace LivePhotoBox.Media.Models;

/// <summary>
/// Strongly-typed media format requirement for an output format or operation.
/// Decouples generic media converters from vendor protocol internals.
/// </summary>
public sealed record MediaFormatRequirement
{
    public required ImageContainer ImageContainer { get; init; }
    public required VideoContainer VideoContainer { get; init; }
    public VideoCodec VideoCodec { get; init; } = VideoCodec.Copy;
    public int? TargetFps { get; init; }
    public bool KeepVideoStabilizationEdges { get; init; }
    public bool KeepSourceIfSame { get; init; } = true;
    /// <summary>Prepare present audio for targets that require AAC. A silent source stays silent.</summary>
    public bool RequireAacAudio { get; init; }
    /// <summary>Encode all video frames as independently decodable intra frames (for Apple Live Photos and keyframe-only targets).</summary>
    public bool RequireAllIntra { get; init; }
    /// <summary>Prefer GPU hardware-accelerated video encoding (NVENC / Media Foundation HW) with automatic CPU fallback.</summary>
    public bool PreferHardwareAcceleration { get; init; }
    /// <summary>Normalize Apple-only HEIC GainMap auxiliaries into standard ISO/IEC 21496-1 tmap HEIC for non-Apple HEIC targets.</summary>
    public bool RequireIsoGainMap { get; init; }
    public UnspecifiedImageOrientationHandling UnspecifiedImageOrientationHandling { get; init; }
}

/// <summary>
/// Maps protocol compatibility matrix indices to typed MediaFormatRequirements.
/// </summary>
public static class ProtocolMediaRequirements
{
    /// <summary>
    /// Gets the media requirement for a merge protocol index and format index.
    /// Format indices: 0=JPG_MP4, 1=JPG_MOV, 2=HEIC_MP4, 3=HEIC_MOV, 4=HEIC_MP4_H265.
    /// </summary>
    public static MediaFormatRequirement GetMergeRequirement(int protocolIndex, int formatIndex)
    {
        return ProductSelectionAdapter.Merge(protocolIndex, formatIndex).MediaRequirement;
    }

    /// <summary>
    /// Gets the media requirement for a split protocol and output format index.
    /// Split format indices: 0=keep, 1=jpg+mov, 2=heic+mov, 3=jpg+mp4.
    /// </summary>
    public static MediaFormatRequirement GetSplitRequirement(int splitProtocolIndex, int splitFormatIndex)
    {
        if (!ProtocolFormatMatrix.IsSplitAvailable(splitProtocolIndex, splitFormatIndex))
        {
            throw new ArgumentException(
                $"Split format index {splitFormatIndex} is not available for split protocol index {splitProtocolIndex}.");
        }

        return SplitMediaRequirements.Get(ProductSelectionAdapter.Split(splitProtocolIndex, splitFormatIndex));
    }
}
