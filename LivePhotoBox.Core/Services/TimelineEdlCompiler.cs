using System;
using System.Collections.Generic;
using System.Linq;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

/// <summary>
/// Compiled Native video edit request and EDL frame operation list produced by
/// <see cref="TimelineEdlCompiler"/>.
/// </summary>
internal sealed record CompiledTimelineEditPlan(
    NativeMediaService.EditVideoOptions VideoOptions,
    IReadOnlyList<NativeMediaService.EditVideoFrameOp> FrameOps)
{
    internal bool UsesFrameOps => FrameOps.Count > 0;
}

/// <summary>
/// Single source of truth for compiling <see cref="EditDraftState"/> timeline clips, audio tracks,
/// frame edits, and canvas fit mode into Native <see cref="NativeMediaService.EditVideoOptions"/>
/// and <see cref="NativeMediaService.EditVideoFrameOp"/> EDL instructions.
/// </summary>
internal static class TimelineEdlCompiler
{
    /// <summary>
    /// Compiles <paramref name="draft"/> into Native video edit options and clip-based EDL frame ops.
    /// </summary>
    internal static CompiledTimelineEditPlan Compile(
        EditDraftState draft,
        VideoContainer targetVideoContainer,
        VideoCodec targetVideoCodec,
        bool preferHardware,
        bool includeFrameOps = true,
        bool forceKeepAudio = false,
        int crf = 18)
    {
        ArgumentNullException.ThrowIfNull(draft);

        bool removeAudio = !forceKeepAudio && draft.RemoveAudioTrack;

        var options = new NativeMediaService.EditVideoOptions
        {
            TargetContainer = targetVideoContainer,
            TargetCodec = targetVideoCodec == VideoCodec.Copy ? VideoCodec.Unknown : targetVideoCodec,
            Crf = crf,
            RotationDegrees = draft.RotationDegrees,
            FlipHorizontal = draft.FlipHorizontal,
            RemoveAudio = removeAudio,
            VolumePercent = draft.VolumePercent,
            PreferHardware = preferHardware,
            TrimStartUs = 0L,
            TrimEndUs = 0L,
            FitMode = (uint)draft.CanvasFitMode
        };

        List<NativeMediaService.EditVideoFrameOp> ops = includeFrameOps
            ? BuildFrameEditOps(forceKeepAudio && draft.RemoveAudioTrack ? draft with { RemoveAudioTrack = false } : draft)
            : [];

        return new CompiledTimelineEditPlan(options, ops);
    }

    /// <summary>
    /// Compiles clip-based ripple timeline EDL operations from <paramref name="draft"/>.
    /// </summary>
    internal static List<NativeMediaService.EditVideoFrameOp> BuildFrameEditOps(EditDraftState draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var ops = new List<NativeMediaService.EditVideoFrameOp>();

        if (draft.VideoClips.Count == 0)
            return ops;

        // Clip-based ripple timeline EDL (supports split, ripple delete, edge trim, reorder, freeze, external image/video, per-frame image override, audio clips)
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
            var audioProjection = TimelineProjection.Build(draft.VideoClips, draft.AudioClips);
            if (audioProjection.HasConflictingAudioPlacement())
                throw new InvalidOperationException("Timeline audio overlaps. Resolve the audio placement before exporting.");

            NativeMediaService.EditVideoFrameOp? pendingAudio = null;
            long cursor = 0;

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
                        NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment,
                        FrameIndex: 0,
                        DurationUs: audio.TimelineStartUs - cursor,
                        IsSilenceOrMuted: true));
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
                    // Merge contiguous audio spans so incidental video-only cuts avoid micro-fades.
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
            {
                ops.Add(new NativeMediaService.EditVideoFrameOp(
                    NativeMediaService.EditVideoFrameOpKind.TimelineAudioSegment,
                    FrameIndex: 0,
                    DurationUs: audioProjection.EffectiveVideoDurationUs - cursor,
                    IsSilenceOrMuted: true));
            }
        }

        return ops;
    }
}
