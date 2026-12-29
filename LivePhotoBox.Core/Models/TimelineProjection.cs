using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace LivePhotoBox.Models;

/// <summary>
/// 纯函数式波纹时间轴投影与剪辑操作引擎（零 UI 依赖，100% 确定性可测）。
/// 负责：
///   1. 将有序 VideoClips / AudioClips 投影为连续波纹时间轴（0 .. EffectiveDurationUs）；
///   2. 双向映射 TimelineUs ↔ (Clip, SourceUs, SourceFrameIndex)；
///   3. 提供分割、波纹删除、边缘无损收放、拖拽换序、定格/插图、单帧波纹删、封面保护等商业级剪辑原语。
/// </summary>
public sealed partial class TimelineProjection
{
    /// <summary>默认最小片段时长（33.33ms ≈ 1 帧 @30fps）</summary>
    public const long DefaultMinClipDurationUs = TimelineVideoClip.MinClipDurationUs;

    public IReadOnlyList<ProjectedVideoClip> VideoClips { get; }
    public IReadOnlyList<ProjectedAudioClip> AudioClips { get; }
    public long EffectiveVideoDurationUs { get; }
    public long EffectiveAudioDurationUs { get; }
    public long EffectiveDurationUs { get; }

    private TimelineProjection(
        IReadOnlyList<ProjectedVideoClip> videoClips,
        IReadOnlyList<ProjectedAudioClip> audioClips,
        long effectiveVideoDurationUs,
        long effectiveAudioDurationUs)
    {
        VideoClips = videoClips;
        AudioClips = audioClips;
        EffectiveVideoDurationUs = effectiveVideoDurationUs;
        EffectiveAudioDurationUs = effectiveAudioDurationUs;
        EffectiveDurationUs = Math.Max(effectiveVideoDurationUs, effectiveAudioDurationUs);
    }

    public static TimelineProjection Empty { get; } = new(
        Array.Empty<ProjectedVideoClip>(),
        Array.Empty<ProjectedAudioClip>(),
        0L,
        0L);

    /// <summary>
    /// 为刚打开的文档构建默认单段视频 +（如有音频）联动单段音频。
    /// </summary>
    public static (ImmutableList<TimelineVideoClip> VideoClips, ImmutableList<TimelineAudioClip> AudioClips)
        CreateDefaultClips(long sourceDurationUs, bool hasAudio)
    {
        if (sourceDurationUs <= 0L)
            return (ImmutableList<TimelineVideoClip>.Empty, ImmutableList<TimelineAudioClip>.Empty);

        var videoClip = TimelineVideoClip.CreateSource(0L, sourceDurationUs, sourceDurationUs);
        var videoList = ImmutableList.Create(videoClip);
        if (!hasAudio)
            return (videoList, ImmutableList<TimelineAudioClip>.Empty);

        var audioClip = TimelineAudioClip.CreateSource(0L, sourceDurationUs, sourceDurationUs, linkedVideoClipId: videoClip.ClipId);
        return (videoList, ImmutableList.Create(audioClip));
    }

    /// <summary>
    /// 构建当前波纹时间轴投影。
    /// </summary>
    public static TimelineProjection Build(
        IReadOnlyList<TimelineVideoClip>? videoClips,
        IReadOnlyList<TimelineAudioClip>? audioClips)
    {
        var projVideos = new List<ProjectedVideoClip>(videoClips?.Count ?? 0);
        long vCursor = 0L;
        if (videoClips != null)
        {
            for (int i = 0; i < videoClips.Count; i++)
            {
                var c = videoClips[i];
                long dur = c.DurationUs;
                if (dur <= 0L) continue;
                projVideos.Add(new ProjectedVideoClip(projVideos.Count, c, vCursor, vCursor + dur));
                vCursor += dur;
            }
        }

        var projAudios = new List<ProjectedAudioClip>(audioClips?.Count ?? 0);
        var videoStarts = new Dictionary<Guid, long>(projVideos.Count);
        for (int i = 0; i < projVideos.Count; i++)
            videoStarts.TryAdd(projVideos[i].Clip.ClipId, projVideos[i].TimelineStartUs);
        long aCursor = 0L;
        if (audioClips != null)
        {
            for (int i = 0; i < audioClips.Count; i++)
            {
                var c = audioClips[i];
                long dur = c.DurationUs;
                if (dur <= 0L) continue;
                long start = c.LinkedOffsetUs is long offset && c.LinkedVideoClipId is Guid id &&
                    videoStarts.TryGetValue(id, out long videoStart)
                        ? videoStart + offset : c.FixedStartUs ?? aCursor;
                projAudios.Add(new ProjectedAudioClip(projAudios.Count, c, start, start + dur));
                aCursor = Math.Max(aCursor, start + dur);
            }
        }

        return new TimelineProjection(projVideos, projAudios, vCursor, aCursor);
    }

    /// <summary>
    /// 判断片段列表是否等价于“未做任何剪辑的原始单段视频与原声”（用于判定可走无损 Copy Remux）。
    /// </summary>
    public static bool IsUnmodifiedSingleSource(
        IReadOnlyList<TimelineVideoClip>? videoClips,
        IReadOnlyList<TimelineAudioClip>? audioClips,
        long sourceDurationUs,
        bool sourceHasAudio)
    {
        if (videoClips == null || videoClips.Count == 0)
            return true;

        if (videoClips.Count != 1)
            return false;

        var v = videoClips[0];
        if (v.Kind != TimelineClipKind.VideoSource ||
            !string.IsNullOrWhiteSpace(v.AssetPath) ||
            !string.IsNullOrWhiteSpace(v.FrameImagePath) ||
            v.SourceStartUs != 0L)
        {
            return false;
        }

        long expectedDur = sourceDurationUs > 0L ? sourceDurationUs : v.SourceDurationUs;
        if (expectedDur > 0L && Math.Abs(v.SourceEndUs - expectedDur) > 1_000L)
            return false;

        if (!sourceHasAudio)
            return audioClips == null || audioClips.Count == 0;

        if (audioClips == null || audioClips.Count == 0)
            return false; // 原本有音频但被清空了

        if (audioClips.Count != 1)
            return false;

        var a = audioClips[0];
        if (a.IsMuted || a.IsSilenceSpacer || a.VolumePercent != 100 ||
            !string.IsNullOrWhiteSpace(a.AssetPath) || a.SourceStartUs != 0L ||
            a.FixedStartUs.GetValueOrDefault() != 0L || a.LinkedOffsetUs.GetValueOrDefault() != 0L)
        {
            return false;
        }

        if (expectedDur > 0L && Math.Abs(a.SourceEndUs - expectedDur) > 1_000L)
            return false;

        return true;
    }

    /// <summary>
    /// 根据有效时间轴上的时间点查找视频片段及对应源时间、源帧索引。
    /// </summary>
    public TimelinePositionMapping? MapTimelineToSource(
        long timelineUs,
        IReadOnlyList<long> sourceFrameStartUs,
        long sourceTotalDurationUs)
    {
        if (VideoClips.Count == 0)
            return null;

        long clampedUs = Math.Clamp(timelineUs, 0L, Math.Max(0L, EffectiveVideoDurationUs));
        ProjectedVideoClip target = VideoClips[^1];
        for (int i = 0; i < VideoClips.Count; i++)
        {
            var p = VideoClips[i];
            if (clampedUs < p.TimelineEndUs || i == VideoClips.Count - 1)
            {
                target = p;
                break;
            }
        }

        long localOffsetUs = Math.Clamp(clampedUs - target.TimelineStartUs, 0L, target.DurationUs);
        if (target.Clip.Kind == TimelineClipKind.FreezeFrame)
        {
            if (target.Clip.Original is { Kind: TimelineClipKind.ExternalVideo } external)
                return new TimelinePositionMapping(target.Index, target.Clip, clampedUs, external.Start, -1, IsStaticClip: true);
            int idx = Math.Clamp(target.Clip.FreezeSourceFrameIndex, 0, Math.Max(0, sourceFrameStartUs.Count - 1));
            long srcUs = sourceFrameStartUs.Count > 0 ? sourceFrameStartUs[idx] : 0L;
            return new TimelinePositionMapping(target.Index, target.Clip, clampedUs, srcUs, idx, IsStaticClip: true);
        }

        if (target.Clip.Kind == TimelineClipKind.ExternalImage)
        {
            return new TimelinePositionMapping(target.Index, target.Clip, clampedUs, 0L, -1, IsStaticClip: true);
        }

        if (target.Clip.Kind == TimelineClipKind.ExternalVideo)
        {
            long extSourceUs = Math.Clamp(
                target.Clip.SourceStartUs + localOffsetUs,
                target.Clip.SourceStartUs,
                Math.Max(target.Clip.SourceStartUs, target.Clip.SourceEndUs - 1L));
            return new TimelinePositionMapping(target.Index, target.Clip, clampedUs, extSourceUs, -1, IsStaticClip: false);
        }

        long sourceUs = Math.Clamp(
            target.Clip.SourceStartUs + localOffsetUs,
            target.Clip.SourceStartUs,
            Math.Max(target.Clip.SourceStartUs, target.Clip.SourceEndUs - 1L));
        int frameIdx = sourceFrameStartUs.Count > 0
            ? FindNearestFrameIndexInClip(sourceFrameStartUs, sourceUs, target.Clip.SourceStartUs, target.Clip.SourceEndUs, sourceTotalDurationUs)
            : -1;

        return new TimelinePositionMapping(target.Index, target.Clip, clampedUs, sourceUs, frameIdx, IsStaticClip: false);
    }

    /// <summary>
    /// 查找指定有效时间轴位置的音频片段。
    /// </summary>
    public ProjectedAudioClip? FindAudioClipAt(long timelineUs)
    {
        if (AudioClips.Count == 0 || timelineUs < 0L || timelineUs > EffectiveAudioDurationUs)
            return null;

        ProjectedAudioClip? silence = null;
        foreach (var audio in AudioClips)
        {
            if (audio.TimelineStartUs > timelineUs || timelineUs >= audio.TimelineEndUs) continue;
            if (!audio.Clip.IsSilenceSpacer) return audio;
            silence ??= audio;
        }
        return silence;
    }

    /// <summary>
    /// 查找指定视频 ClipId 在投影中的位置。
    /// </summary>
    public ProjectedVideoClip? FindVideoClip(Guid clipId)
    {
        for (int i = 0; i < VideoClips.Count; i++)
        {
            if (VideoClips[i].Clip.ClipId == clipId)
                return VideoClips[i];
        }
        return null;
    }

    /// <summary>
    /// 查找指定音频 ClipId 在投影中的位置。
    /// </summary>
    public ProjectedAudioClip? FindAudioClip(Guid clipId)
    {
        for (int i = 0; i < AudioClips.Count; i++)
        {
            if (AudioClips[i].Clip.ClipId == clipId)
                return AudioClips[i];
        }
        return null;
    }

    /// <summary>
    /// 将某源帧（如实况封面帧）映射到当前有效时间轴；若该帧已被裁掉/删除则返回 null。
    /// </summary>
    public TimelineCoverMapping? MapSourceFrameToTimeline(
        int sourceFrameIndex,
        IReadOnlyList<long> sourceFrameStartUs,
        long sourceTotalDurationUs,
        Guid? preferredClipId = null)
    {
        if (VideoClips.Count == 0 || sourceFrameStartUs.Count == 0 ||
            sourceFrameIndex < 0 || sourceFrameIndex >= sourceFrameStartUs.Count)
        {
            return null;
        }

        long frameStart = sourceFrameStartUs[sourceFrameIndex];
        bool isLastFrame = sourceFrameIndex + 1 >= sourceFrameStartUs.Count;
        long frameEnd = !isLastFrame
            ? sourceFrameStartUs[sourceFrameIndex + 1]
            : Math.Max(frameStart + DefaultMinClipDurationUs, sourceTotalDurationUs);
        long frameMid = frameStart + (frameEnd - frameStart) / 2L;

        static bool ContainsFrameHalfOpen(TimelineVideoClip clip, long fStart, long fMid, bool lastFrame)
        {
            if (fMid >= clip.SourceStartUs && fMid < clip.SourceEndUs)
                return true;
            if (lastFrame && fStart >= clip.SourceStartUs && fStart < clip.SourceEndUs)
                return true;
            return false;
        }

        // 优先在指定的 ClipId 中查找（解决切分/复制后优先跟随原片段）
        if (preferredClipId.HasValue)
        {
            var pref = FindVideoClip(preferredClipId.Value);
            if (pref is { } held && held.Clip.Kind == TimelineClipKind.FreezeFrame && held.Clip.FreezeSourceFrameIndex == sourceFrameIndex)
                return new(held.Clip.ClipId, held.Index, sourceFrameIndex, held.TimelineStartUs, frameStart);
            if (pref.HasValue && pref.Value.Clip.Kind == TimelineClipKind.VideoSource &&
                ContainsFrameHalfOpen(pref.Value.Clip, frameStart, frameMid, isLastFrame))
            {
                long offset = Math.Clamp(frameStart - pref.Value.Clip.SourceStartUs, 0L, Math.Max(0L, pref.Value.DurationUs - 1L));
                return new TimelineCoverMapping(
                    pref.Value.Clip.ClipId, pref.Value.Index, sourceFrameIndex,
                    pref.Value.TimelineStartUs + offset, frameStart);
            }
        }

        for (int i = 0; i < VideoClips.Count; i++)
        {
            var p = VideoClips[i];
            if (p.Clip.Kind == TimelineClipKind.FreezeFrame && p.Clip.Original.HasValue && p.Clip.FreezeSourceFrameIndex == sourceFrameIndex)
                return new(p.Clip.ClipId, p.Index, sourceFrameIndex, p.TimelineStartUs, frameStart);
            if (p.Clip.Kind != TimelineClipKind.VideoSource)
                continue;
            if (ContainsFrameHalfOpen(p.Clip, frameStart, frameMid, isLastFrame))
            {
                long offset = Math.Clamp(frameStart - p.Clip.SourceStartUs, 0L, Math.Max(0L, p.DurationUs - 1L));
                return new TimelineCoverMapping(
                    p.Clip.ClipId, p.Index, sourceFrameIndex,
                    p.TimelineStartUs + offset, frameStart);
            }
        }

        return null;
    }

    internal TimelineCoverMapping? PictureAt(long time, IReadOnlyList<long> pts, long duration, double fps)
    {
        if (time < 0 || time >= EffectiveVideoDurationUs ||
            !TrySnapEffectiveUsToFrameSpan(time, pts, duration, fps, out var start, out _, out var index) ||
            MapTimelineToSource(start, pts, duration) is not { } mapped) return null;
        return new(mapped.Clip.ClipId, mapped.ClipIndex, index, start, mapped.SourceUs);
    }

    // A clip can be split, moved, held, shortened, or restored. Match the
    // occurrence and its source interval, never a nearby frame or another copy.
    internal TimelineCoverMapping? FollowPicture(ProjectedVideoClip old, TimelineCoverMapping picture,
        IReadOnlyList<long> pts, long duration, double fps)
    {
        long source = old.Clip.Original?.Start ??
            (old.Clip.SourceStartUs + picture.TimelineUs - old.TimelineStartUs);
        foreach (var current in VideoClips)
        {
            var clip = current.Clip;
            if (clip.OccurrenceId != old.Clip.OccurrenceId) continue;
            long offset = 0;
            if ((clip.Original?.Kind ?? clip.Kind) is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo)
            {
                long begin = clip.Original?.Start ?? clip.SourceStartUs;
                long end = clip.Original?.End ?? clip.SourceEndUs;
                bool inSpan = (source >= begin && source < end) ||
                              (duration > 0 && source == end && begin < end && source >= duration);
                if (!inSpan) continue;
                if (!clip.IsStatic)
                    offset = Math.Clamp(source - begin, 0L, Math.Max(0L, current.DurationUs - 1L));
            }
            return PictureAt(current.TimelineStartUs + offset, pts, duration, fps);
        }
        return null;
    }

    internal int? GetCoverFrameOrdinal(TimelineCoverMapping cover, IReadOnlyList<long> sourceFrameStartUs,
        long sourceTotalDurationUs, double fallbackFps)
    {
        if (cover.ClipIndex < 0 || cover.ClipIndex >= VideoClips.Count)
            return null;
        for (int i = 0; i <= cover.ClipIndex; i++)
        {
            var clip = VideoClips[i].Clip;
            if (clip.Kind == TimelineClipKind.VideoSource && sourceFrameStartUs.Count == 0) return null;
            if (clip.Kind == TimelineClipKind.ExternalVideo && clip.ExternalFrameStartUs.IsDefaultOrEmpty)
                return null;
        }
        var frames = ComputeEffectiveFrameSlices(sourceFrameStartUs, sourceTotalDurationUs, fallbackFps);
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            if (frame.ClipIndex == cover.ClipIndex && frame.SourceFrameIndex == cover.SourceFrameIndex &&
                frame.TimelineStartUs <= cover.TimelineUs && cover.TimelineUs < frame.TimelineEndUs)
                return i + 1;
        }
        return null;
    }

    /// <summary>
    /// 封面帧保护：当原封面所在片段被删除/裁掉时，在剩余有效时间轴上自动寻找最近的存活源帧。
    /// </summary>
    public TimelineCoverMapping? FindNearestSurvivingCoverFrame(
        long preferredTimelineUs,
        IReadOnlyList<long> sourceFrameStartUs,
        long sourceTotalDurationUs)
    {
        if (VideoClips.Count == 0 || sourceFrameStartUs.Count == 0)
            return null;

        long clampedUs = Math.Clamp(preferredTimelineUs, 0L, Math.Max(0L, EffectiveVideoDurationUs));
        var mapped = MapTimelineToSource(clampedUs, sourceFrameStartUs, sourceTotalDurationUs);
        if (mapped.HasValue && mapped.Value.SourceFrameIndex >= 0)
        {
            return new TimelineCoverMapping(
                mapped.Value.Clip.ClipId,
                mapped.Value.ClipIndex,
                mapped.Value.SourceFrameIndex,
                mapped.Value.TimelineUs,
                mapped.Value.SourceUs);
        }

        // 若目标点正好落在外部图片片段，找最近的源视频/定格帧片段
        for (int i = 0; i < VideoClips.Count; i++)
        {
            var p = VideoClips[i];
            if (p.Clip.Kind == TimelineClipKind.VideoSource)
            {
                int idx = FindNearestFrameIndexInClip(sourceFrameStartUs, p.Clip.SourceStartUs, p.Clip.SourceStartUs, p.Clip.SourceEndUs, sourceTotalDurationUs);
                if (idx >= 0)
                    return new TimelineCoverMapping(p.Clip.ClipId, p.Index, idx, p.TimelineStartUs, sourceFrameStartUs[idx]);
            }
            else if (p.Clip.Kind == TimelineClipKind.FreezeFrame && p.Clip.FreezeSourceFrameIndex >= 0)
            {
                int idx = Math.Clamp(p.Clip.FreezeSourceFrameIndex, 0, sourceFrameStartUs.Count - 1);
                return new TimelineCoverMapping(p.Clip.ClipId, p.Index, idx, p.TimelineStartUs, sourceFrameStartUs[idx]);
            }
        }

        return null;
    }

    /// <summary>
    /// 在有效时间轴收集所有关键吸附点（0、各视频/音频片段接缝、总时长）。
    /// </summary>
    public IReadOnlyList<long> CollectSnapPointsUs()
    {
        var pts = new SortedSet<long> { 0L };
        for (int i = 0; i < VideoClips.Count; i++)
        {
            pts.Add(VideoClips[i].TimelineStartUs);
            pts.Add(VideoClips[i].TimelineEndUs);
        }
        for (int i = 0; i < AudioClips.Count; i++)
        {
            pts.Add(AudioClips[i].TimelineStartUs);
            pts.Add(AudioClips[i].TimelineEndUs);
        }
        return pts.ToArray();
    }

    // ══════════════════════════════════════════════════════════════
    //  纯函数式 NLE 剪辑操作原语
    // ══════════════════════════════════════════════════════════════

    /// <summary>
    /// 检查当前播放头位置是否可以执行分割（避免切出零长/极短幽灵碎片）。
    /// </summary>
    public static bool CanSplitAt(
        IReadOnlyList<TimelineVideoClip> videoClips,
        IReadOnlyList<TimelineAudioClip> audioClips,
        long timelineUs,
        bool isAudioLinked,
        Guid? selectedAudioClipId = null,
        long minClipDurationUs = DefaultMinClipDurationUs)
    {
        var proj = Build(videoClips, audioClips);
        if (selectedAudioClipId.HasValue)
        {
            var audio = proj.FindAudioClip(selectedAudioClipId.Value);
            if (audio.HasValue && !audio.Value.Clip.LinkedVideoClipId.HasValue)
            {
                return timelineUs - audio.Value.TimelineStartUs >= minClipDurationUs &&
                       audio.Value.TimelineEndUs - timelineUs >= minClipDurationUs;
            }
        }

        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var p = proj.VideoClips[i];
            if (timelineUs > p.TimelineStartUs && timelineUs < p.TimelineEndUs)
                return HasRoomForVisibleSplit(proj, p, timelineUs, minClipDurationUs);
        }

        if (TryGetInternalGroupSeam(proj, timelineUs, out var internalSeam))
            return HasRoomForVisibleSplit(proj, internalSeam, timelineUs, minClipDurationUs);

        // 若播放头超出视频轨（如落在更长的解绑音频段尾部），自动允许分割该音频段
        var tailAudio = timelineUs >= proj.EffectiveVideoDurationUs ? proj.FindAudioClipAt(timelineUs) : null;
        if (tailAudio.HasValue && !tailAudio.Value.Clip.LinkedVideoClipId.HasValue)
        {
            return (timelineUs - tailAudio.Value.TimelineStartUs) >= minClipDurationUs &&
                   (tailAudio.Value.TimelineEndUs - timelineUs) >= minClipDurationUs;
        }

        return false;
    }

    /// <summary>
    /// 在指定有效时间点执行分割（Split）。默认音画联动时，同步切分对应音频段并保持绑定关系。
    /// </summary>
    public static TimelineEditResult SplitAt(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        long timelineUs,
        bool isAudioLinked,
        Guid? selectedAudioClipId = null,
        long minClipDurationUs = DefaultMinClipDurationUs, bool preserveGroup = false)
    {
        var proj = Build(videoClips, audioClips);

        // 独立选中未绑定的音频段（且未同时选中视频段）时，仅分割音频段
        if (selectedAudioClipId.HasValue)
        {
            var audioHit = proj.FindAudioClip(selectedAudioClipId.Value);
            if (audioHit.HasValue && !audioHit.Value.Clip.LinkedVideoClipId.HasValue)
            {
                if (timelineUs - audioHit.Value.TimelineStartUs < minClipDurationUs ||
                    audioHit.Value.TimelineEndUs - timelineUs < minClipDurationUs)
                {
                    return new TimelineEditResult(videoClips, audioClips, null, selectedAudioClipId, timelineUs, Changed: false);
                }

                long localUs = timelineUs - audioHit.Value.TimelineStartUs;
                var positioned = CaptureAudioPlacement(proj);
                var (leftA, rightA) = SplitAudioClip(positioned[audioHit.Value.Index], localUs, null, null);
                var nextAudios = positioned.RemoveAt(audioHit.Value.Index).InsertRange(audioHit.Value.Index,
                    new[] { leftA, rightA with { FixedStartUs = timelineUs } });
                return new TimelineEditResult(videoClips, nextAudios, null, rightA.ClipId, timelineUs, Changed: true);
            }
        }

        ProjectedVideoClip? hit = null;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var p = proj.VideoClips[i];
            if (timelineUs > p.TimelineStartUs && timelineUs < p.TimelineEndUs)
            {
                hit = p;
                break;
            }
        }

        if (!hit.HasValue && !preserveGroup && TryGetInternalGroupSeam(proj, timelineUs, out var seam))
        {
            if (!HasRoomForVisibleSplit(proj, seam, timelineUs, minClipDurationUs))
                return new TimelineEditResult(videoClips, audioClips, null, null, timelineUs, Changed: false);
            var reclassified = SplitLogicalGroupAt(videoClips, seam.Index, seam.Clip.LogicalClipId);
            return new TimelineEditResult(reclassified, audioClips, seam.Clip.ClipId, null, timelineUs, Changed: true);
        }

        if (!hit.HasValue)
        {
            // 播放头超出视频轨时，自动回退分割播放头处的解绑音频段
            var tailAudio = timelineUs >= proj.EffectiveVideoDurationUs ? proj.FindAudioClipAt(timelineUs) : null;
            if (tailAudio.HasValue && !tailAudio.Value.Clip.LinkedVideoClipId.HasValue &&
                timelineUs - tailAudio.Value.TimelineStartUs >= minClipDurationUs &&
                tailAudio.Value.TimelineEndUs - timelineUs >= minClipDurationUs)
            {
                long localUs = timelineUs - tailAudio.Value.TimelineStartUs;
                var positioned = CaptureAudioPlacement(proj);
                var (leftA, rightA) = SplitAudioClip(positioned[tailAudio.Value.Index], localUs, null, null);
                var nextAudios = positioned.RemoveAt(tailAudio.Value.Index).InsertRange(tailAudio.Value.Index,
                    new[] { leftA, rightA with { FixedStartUs = timelineUs } });
                return new TimelineEditResult(videoClips, nextAudios, null, rightA.ClipId, timelineUs, Changed: true);
            }
            return new TimelineEditResult(videoClips, audioClips, null, null, timelineUs, Changed: false);
        }

        bool canSplit = preserveGroup
            ? timelineUs - hit.Value.TimelineStartUs >= minClipDurationUs && hit.Value.TimelineEndUs - timelineUs >= minClipDurationUs
            : HasRoomForVisibleSplit(proj, hit.Value, timelineUs, minClipDurationUs);
        if (!canSplit)
        {
            return new TimelineEditResult(videoClips, audioClips, null, null, timelineUs, Changed: false);
        }

        long localOffsetUs = timelineUs - hit.Value.TimelineStartUs;
        var origV = hit.Value.Clip;
        bool isStaticOrRetimed = origV.IsStatic || origV.HasCustomTime;
        var leftV = origV with
        {
            ClipId = Guid.NewGuid(),
            EditGroupId = origV.LogicalClipId,
            Original = isStaticOrRetimed ? null : origV.Original,
            SourceStartUs = origV.IsStatic ? 0L : origV.SourceStartUs,
            SourceEndUs = origV.IsStatic ? localOffsetUs : origV.SourceStartUs + localOffsetUs
        };
        var rightV = origV with
        {
            ClipId = Guid.NewGuid(),
            EditGroupId = origV.LogicalClipId,
            OccurrenceId = isStaticOrRetimed ? Guid.NewGuid() : origV.OccurrenceId,
            Original = isStaticOrRetimed ? null : origV.Original,
            SourceStartUs = origV.IsStatic ? 0L : origV.SourceStartUs + localOffsetUs,
            SourceEndUs = origV.IsStatic ? (origV.DurationUs - localOffsetUs) : origV.SourceEndUs
        };

        var nextVideos = videoClips.RemoveAt(hit.Value.Index).InsertRange(hit.Value.Index, new[] { leftV, rightV });
        if (!preserveGroup)
            nextVideos = SplitLogicalGroupAt(nextVideos, hit.Value.Index + 1, origV.LogicalClipId);

        ImmutableList<TimelineAudioClip> nextAudioList;
        if (isAudioLinked)
        {
            nextAudioList = ReplaceOwnedAudio(proj, hit.Value, (leftV, 0L), (rightV, localOffsetUs));
        }
        else if (proj.AudioClips.Any(a => a.Clip.LinkedVideoClipId == origV.ClipId))
        {
            var positioned = CaptureAudioPlacement(proj);
            var builder = positioned.ToBuilder();
            for (int i = 0; i < builder.Count; i++)
            {
                if (builder[i].LinkedVideoClipId == origV.ClipId)
                {
                    builder[i] = builder[i] with
                    {
                        LinkedVideoClipId = null,
                        LinkedOffsetUs = null,
                        FixedStartUs = proj.AudioClips[i].TimelineStartUs
                    };
                }
            }
            nextAudioList = builder.ToImmutable();
        }
        else
        {
            nextAudioList = audioClips;
        }
        Guid? nextSelectedAudio = nextAudioList.FirstOrDefault(audio => audio.LinkedVideoClipId == rightV.ClipId)?.ClipId;
        return new TimelineEditResult(nextVideos, nextAudioList, rightV.ClipId, nextSelectedAudio, timelineUs, Changed: true);
    }

    /// <summary>
    /// 真波纹删除指定视频片段（后段自动前移；至少保留 1 段视频）。
    /// </summary>
    public static TimelineEditResult RippleDeleteVideoClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid clipId,
        bool isAudioLinked)
    {
        return RippleDeleteVideoClips(videoClips, audioClips, new HashSet<Guid> { clipId }, isAudioLinked);
    }

    /// <summary>
    /// 波纹删除指定音频片段（若该音频段已绑定视频段，则双方一体同步波纹删除；未绑定时允许单独清空音轨）。
    /// </summary>
    public static TimelineEditResult RippleDeleteAudioClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid audioClipId)
    {
        int idx = audioClips.FindIndex(c => c.ClipId == audioClipId);
        if (idx < 0)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        var targetAudio = audioClips[idx];
        if (targetAudio.LinkedVideoClipId.HasValue &&
            videoClips.Any(v => v.ClipId == targetAudio.LinkedVideoClipId.Value))
        {
            return RippleDeleteVideoClip(videoClips, audioClips, targetAudio.LinkedVideoClipId.Value, isAudioLinked: true);
        }

        var proj = Build(videoClips, audioClips);
        long startUs = proj.AudioClips[idx].TimelineStartUs;
        var nextAudios = CaptureAudioPlacement(proj).RemoveAt(idx);
        Guid? nextSel = nextAudios.Count > 0 ? nextAudios[Math.Clamp(idx, 0, nextAudios.Count - 1)].ClipId : null;
        return new TimelineEditResult(videoClips, nextAudios, null, nextSel, startUs, Changed: true);
    }

    /// <summary>
    /// 批量波纹删除多个选中的视频片段（至少保留 1 个视频段；音画联动时同步移除对应联动音频段）。
    /// </summary>
    public static TimelineEditResult RippleDeleteVideoClips(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        IReadOnlySet<Guid> clipIds,
        bool isAudioLinked)
    {
        if (clipIds == null || clipIds.Count == 0 || videoClips.Count <= 1)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        clipIds = ExpandLogicalClipIds(videoClips, clipIds);
        int removeCount = videoClips.Count(c => clipIds.Contains(c.ClipId));
        if (removeCount == 0 || videoClips.Count - removeCount < 1)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        var oldProj = Build(videoClips, audioClips);
        long firstRemovedStartUs = oldProj.VideoClips
            .Where(p => clipIds.Contains(p.Clip.ClipId))
            .Select(p => p.TimelineStartUs)
            .DefaultIfEmpty(0L)
            .Min();

        var nextVideos = videoClips.RemoveAll(c => clipIds.Contains(c.ClipId));
        var positioned = CaptureAudioPlacement(oldProj);
        ImmutableList<TimelineAudioClip> nextAudios;
        if (isAudioLinked)
        {
            nextAudios = positioned.RemoveAll(a => a.LinkedVideoClipId.HasValue && clipIds.Contains(a.LinkedVideoClipId.Value));
        }
        else
        {
            var audioBuilder = positioned.ToBuilder();
            for (int i = 0; i < audioBuilder.Count; i++)
            {
                if (audioBuilder[i].LinkedVideoClipId is Guid owner && clipIds.Contains(owner))
                {
                    audioBuilder[i] = audioBuilder[i] with
                    {
                        LinkedVideoClipId = null,
                        LinkedOffsetUs = null,
                        FixedStartUs = oldProj.AudioClips[i].TimelineStartUs
                    };
                }
            }
            nextAudios = audioBuilder.ToImmutable();
        }

        var nextProj = Build(nextVideos, nextAudios);
        long nextPlayhead = Math.Clamp(firstRemovedStartUs, 0L, Math.Max(0L, nextProj.EffectiveVideoDurationUs));
        Guid? nextSelId = nextVideos.Count > 0 ? nextVideos[0].ClipId : null;
        return new TimelineEditResult(nextVideos, nextAudios, nextSelId, null, nextPlayhead, Changed: true);
    }

    /// <summary>
    /// 批量波纹删除多个选中的音频片段（若其中包含已绑定视频段，则一并删除对应视频段并至少保留 1 个视频段）。
    /// </summary>
    public static TimelineEditResult RippleDeleteAudioClips(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        IReadOnlySet<Guid> audioClipIds)
    {
        if (audioClipIds == null || audioClipIds.Count == 0 || audioClips.Count == 0)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        var linkedVideoIds = new HashSet<Guid>();
        foreach (var a in audioClips)
        {
            if (audioClipIds.Contains(a.ClipId) && a.LinkedVideoClipId.HasValue)
                linkedVideoIds.Add(a.LinkedVideoClipId.Value);
        }

        linkedVideoIds = ExpandLogicalClipIds(videoClips, linkedVideoIds);
        if (linkedVideoIds.Count > 0)
        {
            int remainingVideos = videoClips.Count(v => !linkedVideoIds.Contains(v.ClipId));
            if (remainingVideos < 1)
                return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);
        }

        var oldProj = Build(videoClips, audioClips);
        long firstRemovedStartUs = oldProj.AudioClips
            .Where(p => audioClipIds.Contains(p.Clip.ClipId))
            .Select(p => p.TimelineStartUs)
            .DefaultIfEmpty(0L)
            .Min();

        var nextVideos = linkedVideoIds.Count > 0
            ? videoClips.RemoveAll(v => linkedVideoIds.Contains(v.ClipId))
            : videoClips;
        var positioned = CaptureAudioPlacement(oldProj);
        var nextAudios = positioned.RemoveAll(a =>
            audioClipIds.Contains(a.ClipId) ||
            (a.LinkedVideoClipId.HasValue && linkedVideoIds.Contains(a.LinkedVideoClipId.Value)));

        if (nextVideos.Count == videoClips.Count && nextAudios.Count == positioned.Count)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        var nextProj = Build(nextVideos, nextAudios);
        long nextPlayhead = Math.Clamp(firstRemovedStartUs, 0L, Math.Max(0L, nextProj.EffectiveVideoDurationUs));
        return new TimelineEditResult(nextVideos, nextAudios, null, null, nextPlayhead, Changed: true);
    }

    /// <summary>
    /// 切换指定音频片段的静音状态（不改变时长、不破坏音画同步）。
    /// </summary>
    public static ImmutableList<TimelineAudioClip> ToggleMuteAudioClip(
        ImmutableList<TimelineAudioClip> audioClips,
        Guid audioClipId)
    {
        int idx = audioClips.FindIndex(c => c.ClipId == audioClipId);
        if (idx < 0 || audioClips[idx].IsSilenceSpacer)
            return audioClips;
        var c = audioClips[idx];
        return audioClips.SetItem(idx, c with { IsMuted = !c.IsMuted });
    }

    /// <summary>
    /// 调整指定音频片段音量（0..200）。
    /// </summary>
    public static ImmutableList<TimelineAudioClip> SetAudioClipVolume(
        ImmutableList<TimelineAudioClip> audioClips,
        Guid audioClipId,
        int volumePercent)
    {
        int idx = audioClips.FindIndex(c => c.ClipId == audioClipId);
        if (idx < 0 || audioClips[idx].IsSilenceSpacer)
            return audioClips;
        int clamped = Math.Clamp(volumePercent, 0, 200);
        var c = audioClips[idx];
        bool mute = clamped == 0;
        if (c.VolumePercent == clamped && c.IsMuted == mute) return audioClips;
        return audioClips.SetItem(idx, c with { VolumePercent = clamped, IsMuted = mute });
    }

    /// <summary>
    /// 无损拖拽视频片段左/右边缘（向内裁短，向外可拉回源素材，自动波纹重排）。
    /// </summary>
    public static TimelineEditResult TrimVideoClipEdge(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid clipId,
        bool isStartEdge,
        long deltaUs,
        bool isAudioLinked,
        long minClipDurationUs = DefaultMinClipDurationUs,
        IReadOnlyList<long>? sourceFrameStartUs = null)
    {
        int idx = videoClips.FindIndex(c => c.ClipId == clipId);
        if (idx < 0 || deltaUs == 0L)
            return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);

        var group = GetLogicalClipMembers(videoClips, clipId);
        if (group.Count > 1 && (isStartEdge ? deltaUs > 0 : deltaUs < 0))
        {
            var layout = Build(videoClips, audioClips);
            var first = layout.FindVideoClip(group[0].ClipId)!.Value;
            var last = layout.FindVideoClip(group[^1].ClipId)!.Value;
            long trim = Math.Min(Math.Abs(deltaUs), Math.Max(0, last.TimelineEndUs - first.TimelineStartUs - minClipDurationUs));
            long start = isStartEdge ? first.TimelineStartUs : last.TimelineEndUs - trim;
            long end = isStartEdge ? first.TimelineStartUs + trim : last.TimelineEndUs;
            return RippleDeleteFrameSpans(videoClips, audioClips, [(start, end)], isAudioLinked);
        }

        var orig = videoClips[idx];
        minClipDurationUs = Math.Min(minClipDurationUs, orig.DurationUs);
        TimelineVideoClip updated;
        long appliedDeltaUs;

        bool replacement = orig.Kind == TimelineClipKind.VideoSource && orig.FrameImagePath != null &&
            sourceFrameStartUs is { Count: > 0 };
        if (orig.IsStatic || replacement)
        {
            minClipDurationUs = TimelineVideoClip.MinPictureUs;
            long newDur = Math.Clamp(
                orig.DurationUs + (isStartEdge ? -deltaUs : deltaUs),
                minClipDurationUs,
                TimelineVideoClip.MaxStaticClipDurationUs);
            appliedDeltaUs = isStartEdge ? (orig.DurationUs - newDur) : (newDur - orig.DurationUs);
            if (newDur == orig.DurationUs)
                return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);
            int index = replacement ? FindFrameIndexAtTimestampUs(sourceFrameStartUs!, orig.SourceStartUs)
                : orig.FreezeSourceFrameIndex;
            updated = WithPictureDuration(orig, newDur, index);
        }
        else if (isStartEdge)
        {
            long maxStart = Math.Max(0L, orig.SourceEndUs - minClipDurationUs);
            long nextStart = Math.Clamp(orig.SourceStartUs + deltaUs, 0L, maxStart);
            appliedDeltaUs = nextStart - orig.SourceStartUs;
            if (appliedDeltaUs == 0L)
                return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);
            updated = orig with { SourceStartUs = nextStart };
        }
        else
        {
            long minEnd = Math.Min(orig.SourceDurationUs, orig.SourceStartUs + minClipDurationUs);
            long nextEnd = Math.Clamp(orig.SourceEndUs + deltaUs, minEnd, orig.SourceDurationUs);
            appliedDeltaUs = nextEnd - orig.SourceEndUs;
            if (appliedDeltaUs == 0L)
                return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);
            updated = orig with { SourceEndUs = nextEnd };
        }

        var nextVideos = videoClips.SetItem(idx, updated);
        var nextAudios = audioClips;

        if (isAudioLinked)
        {
            var original = Build(videoClips, audioClips);
            var owner = original.FindVideoClip(clipId)!.Value;
            long oldOffset = isStartEdge ? appliedDeltaUs : 0;
            bool inward = isStartEdge ? appliedDeltaUs > 0 : appliedDeltaUs < 0;
            if (inward)
                nextAudios = ReplaceOwnedAudio(original, owner, (updated, oldOffset));
            else
            {
                var positioned = CaptureAudioPlacement(original);
                nextAudios = positioned.Select(audio =>
                {
                    if (audio.LinkedVideoClipId != clipId) return audio;
                    long offset = audio.LinkedOffsetUs ?? 0;
                    if (isStartEdge)
                    {
                        long sourceStart = audio.IsSilenceSpacer ? 0 : Math.Max(0, audio.SourceStartUs + Math.Min(0, oldOffset + offset));
                        long extend = audio.IsSilenceSpacer && offset == 0 ? -oldOffset : audio.SourceStartUs - sourceStart;
                        return audio with
                        {
                            LinkedOffsetUs = offset - oldOffset - extend,
                            SourceStartUs = sourceStart,
                            SourceEndUs = audio.IsSilenceSpacer ? audio.SourceEndUs + extend : audio.SourceEndUs
                        };
                    }
                    if (offset + audio.DurationUs == orig.DurationUs)
                        return audio with { SourceEndUs = Math.Min(audio.SourceDurationUs, audio.SourceEndUs + appliedDeltaUs) };
                    return audio;
                }).ToImmutableList();
            }
        }

        var nextProj = Build(nextVideos, nextAudios);
        var projClip = nextProj.FindVideoClip(clipId);
        long playhead = projClip.HasValue
            ? (isStartEdge ? projClip.Value.TimelineStartUs : Math.Max(projClip.Value.TimelineStartUs, projClip.Value.TimelineEndUs - 1L))
            : 0L;

        return new TimelineEditResult(nextVideos, nextAudios, clipId, null, playhead, Changed: true);
    }

    /// <summary>
    /// 拖拽音频片段左/右边缘无损收放（若已绑定视频段，则双向一体同步裁剪对应视频段）。
    /// </summary>
    public static TimelineEditResult TrimAudioClipEdge(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid audioClipId,
        bool isStartEdge,
        long deltaUs,
        long minClipDurationUs = DefaultMinClipDurationUs)
    {
        int idx = audioClips.FindIndex(c => c.ClipId == audioClipId);
        if (idx < 0 || deltaUs == 0L)
            return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);

        var orig = audioClips[idx];
        // 双向一体：已绑定的音频段被拖拽收边时，直接驱动对应视频+音频对同步裁剪
        if (orig.LinkedVideoClipId.HasValue &&
            videoClips.Any(v => v.ClipId == orig.LinkedVideoClipId.Value))
        {
            var linkedRes = TrimVideoClipEdge(
                videoClips, audioClips, orig.LinkedVideoClipId.Value,
                isStartEdge, deltaUs, isAudioLinked: true, minClipDurationUs);
            return linkedRes with { NextSelectedAudioClipId = audioClipId };
        }

        minClipDurationUs = Math.Min(minClipDurationUs, orig.DurationUs);
        TimelineAudioClip updated;
        if (orig.IsSilenceSpacer)
        {
            long newDur = Math.Clamp(orig.DurationUs + (isStartEdge ? -deltaUs : deltaUs), minClipDurationUs, TimelineVideoClip.MaxStaticClipDurationUs);
            if (newDur == orig.DurationUs)
                return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);
            updated = orig with { SourceStartUs = 0L, SourceEndUs = newDur };
        }
        else if (isStartEdge)
        {
            long nextStart = Math.Clamp(orig.SourceStartUs + deltaUs, 0L, Math.Max(0L, orig.SourceEndUs - minClipDurationUs));
            if (nextStart == orig.SourceStartUs)
                return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);
            updated = orig with { SourceStartUs = nextStart };
        }
        else
        {
            long nextEnd = Math.Clamp(orig.SourceEndUs + deltaUs, Math.Min(orig.SourceDurationUs, orig.SourceStartUs + minClipDurationUs), orig.SourceDurationUs);
            if (nextEnd == orig.SourceEndUs)
                return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);
            updated = orig with { SourceEndUs = nextEnd };
        }

        var detached = Build(videoClips, audioClips);
        var positioned = CaptureAudioPlacement(detached);
        var time = detached.FindAudioClip(audioClipId)!.Value;
        updated = updated with { FixedStartUs = Math.Max(0, time.TimelineStartUs +
            (isStartEdge ? orig.DurationUs - updated.DurationUs : 0)) };
        var nextAudios = positioned.SetItem(idx, updated);
        var nextProj = Build(videoClips, nextAudios);
        var projA = nextProj.FindAudioClip(audioClipId);
        long playhead = projA.HasValue
            ? (isStartEdge ? projA.Value.TimelineStartUs : Math.Max(projA.Value.TimelineStartUs, projA.Value.TimelineEndUs - 1L))
            : 0L;

        return new TimelineEditResult(videoClips, nextAudios, null, audioClipId, playhead, Changed: true);
    }

    /// <summary>
    /// 判断是否可将当前播放头所在片段的起点或终点一键裁至播放头位置（[ / I 掐头，] / O 去尾）。
    /// </summary>
    public static bool CanTrimClipToPlayhead(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        long playheadTimelineUs,
        bool trimStartToPlayhead,
        bool isAudioLinked,
        Guid? selectedAudioClipId = null,
        long minClipDurationUs = DefaultMinClipDurationUs)
    {
        var proj = Build(videoClips, audioClips);

        if (selectedAudioClipId.HasValue)
        {
            var hitA = proj.FindAudioClip(selectedAudioClipId.Value);
            if (hitA.HasValue && !hitA.Value.Clip.LinkedVideoClipId.HasValue)
            {
                if (trimStartToPlayhead)
                    return playheadTimelineUs > hitA.Value.TimelineStartUs &&
                           hitA.Value.TimelineEndUs - playheadTimelineUs >= minClipDurationUs;
                return playheadTimelineUs < hitA.Value.TimelineEndUs &&
                       playheadTimelineUs - hitA.Value.TimelineStartUs >= minClipDurationUs;
            }
        }

        var hitV = FindVideoClipContainingPlayhead(proj, playheadTimelineUs);
        if (!hitV.HasValue)
        {
            var tailA = proj.FindAudioClipAt(playheadTimelineUs);
            if (tailA.HasValue && !tailA.Value.Clip.LinkedVideoClipId.HasValue)
            {
                if (trimStartToPlayhead)
                    return playheadTimelineUs > tailA.Value.TimelineStartUs &&
                           tailA.Value.TimelineEndUs - playheadTimelineUs >= minClipDurationUs;
                return playheadTimelineUs < tailA.Value.TimelineEndUs &&
                       playheadTimelineUs - tailA.Value.TimelineStartUs >= minClipDurationUs;
            }
            return false;
        }

        var group = GetLogicalClipMembers(videoClips, hitV.Value.Clip.ClipId);
        long start = proj.FindVideoClip(group[0].ClipId)!.Value.TimelineStartUs;
        long end = proj.FindVideoClip(group[^1].ClipId)!.Value.TimelineEndUs;
        return trimStartToPlayhead
            ? playheadTimelineUs > start && end - playheadTimelineUs >= minClipDurationUs
            : playheadTimelineUs < end && playheadTimelineUs - start >= minClipDurationUs;
    }

    /// <summary>
    /// 一键将当前播放头所在片段的起点（[ / I）或终点（] / O）裁至播放头位置。
    /// </summary>
    public static TimelineEditResult TrimClipToPlayhead(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        long playheadTimelineUs,
        bool trimStartToPlayhead,
        bool isAudioLinked,
        Guid? selectedAudioClipId = null,
        long minClipDurationUs = DefaultMinClipDurationUs)
    {
        var proj = Build(videoClips, audioClips);

        if (selectedAudioClipId.HasValue)
        {
            var hitA = proj.FindAudioClip(selectedAudioClipId.Value);
            if (hitA.HasValue && !hitA.Value.Clip.LinkedVideoClipId.HasValue)
            {
                if (trimStartToPlayhead)
                {
                    if (playheadTimelineUs <= hitA.Value.TimelineStartUs ||
                        hitA.Value.TimelineEndUs - playheadTimelineUs < minClipDurationUs)
                        return new TimelineEditResult(videoClips, audioClips, null, selectedAudioClipId, playheadTimelineUs, Changed: false);
                    return TrimAudioClipEdge(
                        videoClips, audioClips, hitA.Value.Clip.ClipId,
                        isStartEdge: true,
                        deltaUs: playheadTimelineUs - hitA.Value.TimelineStartUs,
                        minClipDurationUs: minClipDurationUs);
                }
                else
                {
                    if (playheadTimelineUs >= hitA.Value.TimelineEndUs ||
                        playheadTimelineUs - hitA.Value.TimelineStartUs < minClipDurationUs)
                        return new TimelineEditResult(videoClips, audioClips, null, selectedAudioClipId, playheadTimelineUs, Changed: false);
                    return TrimAudioClipEdge(
                        videoClips, audioClips, hitA.Value.Clip.ClipId,
                        isStartEdge: false,
                        deltaUs: playheadTimelineUs - hitA.Value.TimelineEndUs,
                        minClipDurationUs: minClipDurationUs);
                }
            }
        }

        var hitV = FindVideoClipContainingPlayhead(proj, playheadTimelineUs);
        if (!hitV.HasValue)
        {
            var tailA = proj.FindAudioClipAt(playheadTimelineUs);
            if (tailA.HasValue && !tailA.Value.Clip.LinkedVideoClipId.HasValue)
            {
                if (trimStartToPlayhead)
                {
                    if (playheadTimelineUs <= tailA.Value.TimelineStartUs ||
                        tailA.Value.TimelineEndUs - playheadTimelineUs < minClipDurationUs)
                        return new TimelineEditResult(videoClips, audioClips, null, tailA.Value.Clip.ClipId, playheadTimelineUs, Changed: false);
                    return TrimAudioClipEdge(
                        videoClips, audioClips, tailA.Value.Clip.ClipId,
                        isStartEdge: true,
                        deltaUs: playheadTimelineUs - tailA.Value.TimelineStartUs,
                        minClipDurationUs: minClipDurationUs);
                }
                else
                {
                    if (playheadTimelineUs >= tailA.Value.TimelineEndUs ||
                        playheadTimelineUs - tailA.Value.TimelineStartUs < minClipDurationUs)
                        return new TimelineEditResult(videoClips, audioClips, null, tailA.Value.Clip.ClipId, playheadTimelineUs, Changed: false);
                    return TrimAudioClipEdge(
                        videoClips, audioClips, tailA.Value.Clip.ClipId,
                        isStartEdge: false,
                        deltaUs: playheadTimelineUs - tailA.Value.TimelineEndUs,
                        minClipDurationUs: minClipDurationUs);
                }
            }
            return new TimelineEditResult(videoClips, audioClips, null, null, playheadTimelineUs, Changed: false);
        }

        var group = GetLogicalClipMembers(videoClips, hitV.Value.Clip.ClipId);
        var edge = proj.FindVideoClip(trimStartToPlayhead ? group[0].ClipId : group[^1].ClipId)!.Value;
        long delta = playheadTimelineUs - (trimStartToPlayhead ? edge.TimelineStartUs : edge.TimelineEndUs);
        return TrimVideoClipEdge(videoClips, audioClips, edge.Clip.ClipId, trimStartToPlayhead, delta,
            isAudioLinked, minClipDurationUs);
    }

    private static ProjectedVideoClip? FindVideoClipContainingPlayhead(TimelineProjection proj, long playheadTimelineUs)
    {
        if (proj.VideoClips.Count == 0)
            return null;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            var pc = proj.VideoClips[i];
            if (playheadTimelineUs >= pc.TimelineStartUs && playheadTimelineUs < pc.TimelineEndUs)
                return pc;
        }
        var last = proj.VideoClips[^1];
        if (playheadTimelineUs == last.TimelineEndUs)
            return last;
        return null;
    }

    /// <summary>
    /// 拖拽视频片段重新排序（音画联动时，联动音频同步跟随新顺序）。
    /// </summary>
    public static TimelineEditResult ReorderVideoClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid clipId,
        int targetIndex,
        bool isAudioLinked)
    {
        int oldIndex = videoClips.FindIndex(c => c.ClipId == clipId);
        if (oldIndex < 0 || videoClips.Count <= 1)
            return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);

        int clampedTarget = Math.Clamp(targetIndex, 0, videoClips.Count - 1);
        if (clampedTarget == oldIndex)
            return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);

        var group = GetLogicalClipMembers(videoClips, clipId);
        var movingIds = group.Select(clip => clip.ClipId).ToHashSet();
        var targetGroup = GetLogicalClipMembers(videoClips, videoClips[clampedTarget].ClipId);
        if (targetGroup.IsEmpty || movingIds.Contains(targetGroup[0].ClipId))
            return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);
        var remaining = videoClips.RemoveAll(clip => movingIds.Contains(clip.ClipId));
        Guid anchor = clampedTarget > oldIndex ? targetGroup[^1].ClipId : targetGroup[0].ClipId;
        int index = remaining.FindIndex(clip => clip.ClipId == anchor) + (clampedTarget > oldIndex ? 1 : 0);
        var nextVideos = remaining.InsertRange(index, group);
        var nextAudios = isAudioLinked
            ? OrderAudioByTime(nextVideos, CaptureAudioPlacement(Build(videoClips, audioClips)))
            : audioClips;

        var nextProj = Build(nextVideos, nextAudios);
        var movedProj = nextProj.FindVideoClip(clipId);
        return new TimelineEditResult(
            nextVideos,
            nextAudios,
            clipId,
            null,
            movedProj?.TimelineStartUs ?? 0L,
            Changed: true);
    }

    /// <summary>
    /// 在播放头位置插入定格帧片段或外部图片片段（如落在片段内部则自动切开再插入，联动时同步插入等长静音段保持音画同步）。
    /// </summary>
    public static TimelineEditResult InsertStaticClipAt(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        long timelineUs,
        TimelineVideoClip staticClip,
        bool isAudioLinked,
        long minClipDurationUs = DefaultMinClipDurationUs)
    {
        var workingVideos = videoClips;
        var workingAudios = audioClips;

        // 若播放头落在某片段中间，先切一刀
        if (CanSplitAt(workingVideos, workingAudios, timelineUs, isAudioLinked, null, minClipDurationUs))
        {
            var split = SplitAt(workingVideos, workingAudios, timelineUs, isAudioLinked, null, minClipDurationUs);
            workingVideos = split.VideoClips;
            workingAudios = split.AudioClips;
        }

        var proj = Build(workingVideos, workingAudios);
        int insertIdx = proj.VideoClips.Count(clip => clip.TimelineStartUs < timelineUs);
        var nextVideos = workingVideos.Insert(insertIdx, staticClip);
        var nextAudios = CaptureAudioPlacement(proj);
        if (isAudioLinked && workingAudios.Count > 0)
            nextAudios = nextAudios.Add(TimelineAudioClip.CreateSilenceSpacer(staticClip.DurationUs, linkedVideoClipId: staticClip.ClipId)
                with { LinkedOffsetUs = 0 });

        nextAudios = OrderAudioByTime(nextVideos, nextAudios);
        var finalProj = Build(nextVideos, nextAudios);
        var insertedProj = finalProj.FindVideoClip(staticClip.ClipId);
        return new TimelineEditResult(
            nextVideos,
            nextAudios,
            staticClip.ClipId,
            null,
            insertedProj?.TimelineStartUs ?? timelineUs,
            Changed: true);
    }

    /// <summary>
    /// 在播放头位置拼接外部视频片段：若外部视频含音轨且处于音画联动，则同步接入外部音频段
    /// （若原主视频无音轨，则先为原视频各段补齐对应静音占位段以保持时间轴严格对齐）；无音轨时补静音占位段。
    /// </summary>
    public static TimelineEditResult InsertExternalVideoClipAt(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        long timelineUs,
        TimelineVideoClip extVideoClip,
        bool extHasAudio,
        bool isAudioLinked,
        long minClipDurationUs = DefaultMinClipDurationUs)
    {
        var workingVideos = videoClips;
        var workingAudios = audioClips;

        if (CanSplitAt(workingVideos, workingAudios, timelineUs, isAudioLinked, null, minClipDurationUs))
        {
            var split = SplitAt(workingVideos, workingAudios, timelineUs, isAudioLinked, null, minClipDurationUs);
            workingVideos = split.VideoClips;
            workingAudios = split.AudioClips;
        }

        var proj = Build(workingVideos, workingAudios);
        int insertIdx = proj.VideoClips.Count(clip => clip.TimelineStartUs < timelineUs);
        var nextVideos = workingVideos.Insert(insertIdx, extVideoClip);
        var nextAudios = CaptureAudioPlacement(proj);
        if (isAudioLinked && extHasAudio)
        {
            if (nextAudios.Count == 0)
                nextAudios = nextAudios.AddRange(workingVideos.Select(clip =>
                    TimelineAudioClip.CreateSilenceSpacer(clip.DurationUs, linkedVideoClipId: clip.ClipId)
                        with { LinkedOffsetUs = 0 }));
            nextAudios = nextAudios.Add(TimelineAudioClip.CreateSource(extVideoClip.SourceStartUs,
                extVideoClip.SourceEndUs, extVideoClip.SourceDurationUs, linkedVideoClipId: extVideoClip.ClipId)
                with { AssetPath = extVideoClip.AssetPath, LinkedOffsetUs = 0 });
        }
        else if (isAudioLinked && workingAudios.Count > 0)
            nextAudios = nextAudios.Add(TimelineAudioClip.CreateSilenceSpacer(extVideoClip.DurationUs, linkedVideoClipId: extVideoClip.ClipId)
                with { LinkedOffsetUs = 0 });

        nextAudios = OrderAudioByTime(nextVideos, nextAudios);
        var finalProj = Build(nextVideos, nextAudios);
        var insertedProj = finalProj.FindVideoClip(extVideoClip.ClipId);
        return new TimelineEditResult(
            nextVideos,
            nextAudios,
            extVideoClip.ClipId,
            null,
            insertedProj?.TimelineStartUs ?? timelineUs,
            Changed: true);
    }

    /// <summary>
    /// 统一波纹删除当前单帧（底层自动按该帧边界切开并波纹移除，不维护两套并行删除模型）。
    /// </summary>
    public static TimelineEditResult RippleDeleteSingleFrameAt(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        long timelineUs,
        IReadOnlyList<long> sourceFrameStartUs,
        long sourceTotalDurationUs,
        bool isAudioLinked)
    {
        var proj = Build(videoClips, audioClips);
        var mapped = proj.MapTimelineToSource(timelineUs, sourceFrameStartUs, sourceTotalDurationUs);
        if (!mapped.HasValue || mapped.Value.IsStaticClip || mapped.Value.SourceFrameIndex < 0)
            return new TimelineEditResult(videoClips, audioClips, null, null, timelineUs, Changed: false);

        int fIdx = mapped.Value.SourceFrameIndex;
        long fStart = sourceFrameStartUs[fIdx];
        long fEnd = fIdx + 1 < sourceFrameStartUs.Count
            ? sourceFrameStartUs[fIdx + 1]
            : Math.Max(fStart + DefaultMinClipDurationUs, sourceTotalDurationUs);

        var pClip = proj.VideoClips[mapped.Value.ClipIndex];
        long cutStart = Math.Max(pClip.Clip.SourceStartUs, fStart);
        long cutEnd = Math.Min(pClip.Clip.SourceEndUs, fEnd);
        if (cutEnd <= cutStart)
            return new TimelineEditResult(videoClips, audioClips, null, null, timelineUs, Changed: false);

        long timelineCutStart = pClip.TimelineStartUs + (cutStart - pClip.Clip.SourceStartUs);
        long timelineCutEnd = timelineCutStart + (cutEnd - cutStart);
        var result = RippleDeleteFrameSpans(videoClips, audioClips,
            [(timelineCutStart, timelineCutEnd)], isAudioLinked);
        if (!result.Changed)
            return result with { NextSelectedVideoClipId = pClip.Clip.ClipId, NextPlayheadTimelineUs = timelineUs };

        var next = FindVideoClipContainingPlayhead(Build(result.VideoClips, result.AudioClips), result.NextPlayheadTimelineUs);
        return result with { NextSelectedVideoClipId = next?.Clip.ClipId };
    }

    /// <summary>
    /// 批量波纹删除一组时间线区间（供逐帧模式下删除单帧或多选帧，支持源视频切片及定格/外部图片切片）。
    /// </summary>
    public static TimelineEditResult RippleDeleteFrameSpans(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs)> spans,
        bool isAudioLinked)
    {
        if (videoClips.Count == 0 || spans == null || spans.Count == 0)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        // 先按起点升序合并相邻/重叠区间，再从右往左逆序波纹移除，避免左侧坐标偏移。
        var sorted = spans
            .Where(s => s.TimelineEndUs > s.TimelineStartUs)
            .OrderBy(s => s.TimelineStartUs)
            .ToList();
        if (sorted.Count == 0)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        var merged = new List<(long StartUs, long EndUs)>(sorted.Count);
        foreach (var sp in sorted)
        {
            if (merged.Count > 0 && sp.TimelineStartUs <= merged[^1].EndUs + 1_000L)
                merged[^1] = (merged[^1].StartUs, Math.Max(merged[^1].EndUs, sp.TimelineEndUs));
            else
                merged.Add(sp);
        }

        var workingVideos = videoClips;
        var workingAudios = audioClips;
        bool anyChanged = false;
        long nextPlayhead = merged[0].StartUs;

        for (int m = merged.Count - 1; m >= 0; m--)
        {
            long spanStart = merged[m].StartUs;
            long spanEnd = merged[m].EndUs;
            var proj = Build(workingVideos, workingAudios);

            for (int ci = proj.VideoClips.Count - 1; ci >= 0; ci--)
            {
                var pClip = proj.VideoClips[ci];
                if (pClip.TimelineEndUs <= spanStart || pClip.TimelineStartUs >= spanEnd)
                    continue;

                long overlapStart = Math.Max(pClip.TimelineStartUs, spanStart);
                long overlapEnd = Math.Min(pClip.TimelineEndUs, spanEnd);
                long localCutStart = overlapStart - pClip.TimelineStartUs;
                long localCutEnd = overlapEnd - pClip.TimelineStartUs;
                long leftDur = localCutStart;
                long rightDur = pClip.DurationUs - localCutEnd;

                // 保证至少保留最后一帧可播放内容，不清空整条视频
                if (leftDur <= 0 && rightDur <= 0 && workingVideos.Count <= 1)
                    continue;

                var retained = new List<(TimelineVideoClip Clip, long OldOffsetUs)>(2);
                if (leftDur > 0L)
                    retained.Add((pClip.Clip with
                    {
                        ClipId = Guid.NewGuid(), EditGroupId = pClip.Clip.LogicalClipId,
                        SourceEndUs = pClip.Clip.SourceStartUs + leftDur
                    }, 0));
                if (rightDur > 0L)
                    retained.Add((pClip.Clip with
                    {
                        ClipId = Guid.NewGuid(), EditGroupId = pClip.Clip.LogicalClipId,
                        SourceStartUs = pClip.Clip.IsStatic ? 0 : pClip.Clip.SourceStartUs + localCutEnd,
                        SourceEndUs = pClip.Clip.IsStatic ? rightDur : pClip.Clip.SourceEndUs
                    }, localCutEnd));

                var current = Build(workingVideos, workingAudios);
                if (isAudioLinked)
                    workingAudios = ReplaceOwnedAudio(current, pClip, retained.ToArray());
                workingVideos = workingVideos.RemoveAt(pClip.Index).InsertRange(pClip.Index, retained.Select(piece => piece.Clip));
                anyChanged = true;
                nextPlayhead = overlapStart;
            }
        }

        if (!anyChanged)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        var finalProj = Build(workingVideos, workingAudios);
        long clampedPlayhead = Math.Clamp(nextPlayhead, 0L, Math.Max(0L, finalProj.EffectiveVideoDurationUs));
        return new TimelineEditResult(workingVideos, workingAudios, null, null, clampedPlayhead, Changed: true);
    }

    /// <summary>
    /// 将视频片段与音频片段进行一对一绑定（PR 风格 Link）。
    /// </summary>
    public static TimelineEditResult LinkVideoAndAudioClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid videoClipId,
        Guid audioClipId) => LinkVideoAndAudioClips(videoClips, audioClips, videoClipId, new HashSet<Guid> { audioClipId });

    internal static TimelineEditResult LinkVideoAndAudioClips(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid videoClipId,
        IReadOnlySet<Guid> audioClipIds)
    {
        var unchanged = new TimelineEditResult(videoClips, audioClips, videoClipId, null, 0L, Changed: false);
        var members = GetLogicalClipMembers(videoClips, videoClipId);
        if (members.Count == 0 || audioClipIds.Count == 0) return unchanged;
        var projection = Build(videoClips, audioClips);
        var first = projection.FindVideoClip(members[0].ClipId)!.Value;
        var last = projection.FindVideoClip(members[^1].ClipId)!.Value;
        var sources = projection.AudioClips.Where(audio => audioClipIds.Contains(audio.Clip.ClipId))
            .OrderBy(audio => audio.TimelineStartUs).ToArray();
        if (sources.Length != audioClipIds.Count) return unchanged;
        long cursor = first.TimelineStartUs;
        foreach (var source in sources)
        {
            if (source.Clip.LinkedVideoClipId.HasValue || source.Clip.IsSilenceSpacer || source.TimelineStartUs != cursor)
                return unchanged;
            cursor = source.TimelineEndUs;
        }
        if (cursor != last.TimelineEndUs) return unchanged;

        var owners = members.Select(clip => clip.ClipId).ToHashSet();
        var next = CaptureAudioPlacement(projection).RemoveAll(clip =>
            audioClipIds.Contains(clip.ClipId) ||
            (clip.IsSilenceSpacer && clip.LinkedVideoClipId is Guid owner && owners.Contains(owner))).ToBuilder();
        int memberIndex = first.Index;
        Guid? firstAudioId = null;
        foreach (var source in sources)
        {
            long start = source.TimelineStartUs;
            while (start < source.TimelineEndUs)
            {
                var target = projection.VideoClips[memberIndex];
                long end = Math.Min(source.TimelineEndUs, target.TimelineEndUs);
                long sourceStart = source.Clip.SourceStartUs + start - source.TimelineStartUs;
                var linked = source.Clip with
                {
                    ClipId = start == source.TimelineStartUs ? source.Clip.ClipId : Guid.NewGuid(),
                    LinkedVideoClipId = target.Clip.ClipId, LinkedOffsetUs = start - target.TimelineStartUs,
                    FixedStartUs = null, SourceStartUs = sourceStart, SourceEndUs = sourceStart + end - start
                };
                firstAudioId ??= linked.ClipId;
                next.Add(linked);
                if (end == target.TimelineEndUs) memberIndex++;
                start = end;
            }
        }
        return new TimelineEditResult(videoClips, OrderAudioByTime(videoClips, next.ToImmutable()),
            first.Clip.ClipId, firstAudioId, first.TimelineStartUs, Changed: true);
    }

    /// <summary>
    /// 解除指定视频片段或音频片段的音画绑定关系（PR 风格 Unlink）。
    /// </summary>
    public static TimelineEditResult UnlinkClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid? videoClipId,
        Guid? audioClipId) => UnlinkClips(videoClips, audioClips,
        videoClipId is Guid vid ? new HashSet<Guid> { vid } : new HashSet<Guid>(),
        audioClipId is Guid aid ? new HashSet<Guid> { aid } : new HashSet<Guid>(), videoClipId, audioClipId);

    internal static TimelineEditResult UnlinkClips(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        IReadOnlySet<Guid> videoIds, IReadOnlySet<Guid> audioIds, Guid? selectedVideoId, Guid? selectedAudioId)
    {
        var projection = Build(videoClips, audioClips);
        var owners = ExpandLogicalClipIds(videoClips, videoIds);
        var positioned = CaptureAudioPlacement(projection);
        var detached = projection.AudioClips.Where(audio => audio.Clip.LinkedVideoClipId is Guid owner &&
            (owners.Contains(owner) || audioIds.Contains(audio.Clip.ClipId))).OrderBy(audio => audio.TimelineStartUs).ToArray();
        if (detached.Length == 0)
            return new TimelineEditResult(videoClips, audioClips, selectedVideoId, selectedAudioId, 0L, Changed: false);

        var detachedIds = detached.Select(audio => audio.Clip.ClipId).ToHashSet();
        var next = positioned.RemoveAll(clip => detachedIds.Contains(clip.ClipId)).ToBuilder();
        var logicalOwners = new Dictionary<Guid, Guid>(videoClips.Count);
        for (int i = 0; i < videoClips.Count; i++)
            logicalOwners.TryAdd(videoClips[i].ClipId, videoClips[i].LogicalClipId);
        Guid? previousGroup = null;
        TimelineAudioClip? previous = null;
        foreach (var audio in detached)
        {
            // Generated silence is represented by the gap itself once detached.
            if (audio.Clip.IsSilenceSpacer) continue;
            var clip = audio.Clip with
            {
                LinkedVideoClipId = null, LinkedOffsetUs = null, FixedStartUs = audio.TimelineStartUs
            };
            var group = logicalOwners.GetValueOrDefault(audio.Clip.LinkedVideoClipId!.Value);
            if (previous is not null && previousGroup == group &&
                previous.FixedStartUs + previous.DurationUs == audio.TimelineStartUs &&
                previous.SourceEndUs == clip.SourceStartUs && previous.IsMuted == clip.IsMuted &&
                previous.VolumePercent == clip.VolumePercent &&
                string.Equals(previous.AssetPath, clip.AssetPath, StringComparison.OrdinalIgnoreCase))
            {
                previous = previous with { SourceEndUs = clip.SourceEndUs };
                next[^1] = previous;
                if (selectedAudioId == clip.ClipId) selectedAudioId = previous.ClipId;
                continue;
            }
            previous = clip;
            previousGroup = group;
            next.Add(clip);
        }
        return new TimelineEditResult(videoClips, OrderAudioByTime(videoClips, next.ToImmutable()),
            selectedVideoId, selectedAudioId, 0L, Changed: true);
    }

    /// <summary>
    /// 独立拖拽音频片段重新排序（仅影响音轨顺序，通常在解绑音频后使用）。
    /// </summary>
    public static TimelineEditResult ReorderAudioClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid audioClipId,
        int targetIndex)
    {
        int oldIndex = audioClips.FindIndex(c => c.ClipId == audioClipId);
        if (oldIndex < 0 || audioClips.Count <= 1)
            return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);

        int clampedTarget = Math.Clamp(targetIndex, 0, audioClips.Count - 1);
        if (clampedTarget == oldIndex)
            return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);

        var projection = Build(videoClips, audioClips);
        var positioned = CaptureAudioPlacement(projection);
        var clip = positioned[oldIndex];
        if (clip.LinkedVideoClipId.HasValue)
            return new TimelineEditResult(videoClips, audioClips, clip.LinkedVideoClipId, audioClipId, 0L, Changed: false);

        var ordered = projection.AudioClips.OrderBy(item => item.TimelineStartUs).ToArray();
        int from = Array.FindIndex(ordered, item => item.Clip.ClipId == audioClipId);
        int to = Array.FindIndex(ordered, item => item.Clip.ClipId == audioClips[clampedTarget].ClipId);
        if (from < 0 || to < 0)
            return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);
        int left = Math.Min(from, to);
        int right = Math.Max(from, to);
        var affected = ordered[left..(right + 1)];
        if (affected.Any(item => item.Clip.LinkedVideoClipId.HasValue))
            return new TimelineEditResult(videoClips, audioClips, null, audioClipId, 0L, Changed: false);

        var nextAudios = positioned.ToBuilder();
        var order = affected.ToList();
        var dragged = order[from - left];
        order.RemoveAt(from - left);
        order.Insert(to - left, dragged);
        long cursor = affected[0].TimelineStartUs;
        for (int i = 0; i < order.Count; i++)
        {
            var item = order[i];
            nextAudios[item.Index] = positioned[item.Index] with { FixedStartUs = cursor };
            cursor += item.DurationUs;
            if (i < order.Count - 1)
                cursor += Math.Max(0, affected[i + 1].TimelineStartUs - affected[i].TimelineEndUs);
        }
        var next = nextAudios.ToImmutable();
        var nextProj = Build(videoClips, next);
        var moved = nextProj.FindAudioClip(audioClipId);
        return new TimelineEditResult(videoClips, next, null, audioClipId, moved?.TimelineStartUs ?? 0L, Changed: true);
    }

    private IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)>? _cachedSlices;
    private IReadOnlyList<long>? _cachedSlicesPtsRef;
    private long _cachedSlicesSourceDurUs;
    private double _cachedSlicesFps;

    /// <summary>
    /// 计算有效波纹时间轴上离散每一帧的边界区间（带引用缓存，零重复分配，供 PR 风格帧左对齐播放头与方格模式逐帧渲染使用）。
    /// </summary>
    public IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)>
        ComputeEffectiveFrameSlices(IReadOnlyList<long> sourceFrameStartUs, long sourceTotalDurationUs, double fallbackFps = 30.0)
    {
        if (_cachedSlices != null &&
            ReferenceEquals(_cachedSlicesPtsRef, sourceFrameStartUs) &&
            _cachedSlicesSourceDurUs == sourceTotalDurationUs &&
            Math.Abs(_cachedSlicesFps - fallbackFps) < 0.01)
        {
            return _cachedSlices;
        }

        var slices = new List<(long, long, int, int)>();
        long fallbackStepUs = Math.Max(1L, (long)Math.Round(1_000_000.0 / Math.Max(1.0, fallbackFps)));

        for (int ci = 0; ci < VideoClips.Count; ci++)
        {
            var pc = VideoClips[ci];
            if (pc.DurationUs <= 0L) continue;

            bool external = pc.Clip.Kind == TimelineClipKind.ExternalVideo;
            IReadOnlyList<long> clipFrames = external
                ? pc.Clip.ExternalFrameStartUs.IsDefault ? ImmutableArray<long>.Empty : pc.Clip.ExternalFrameStartUs
                : sourceFrameStartUs;
            long clipSourceDuration = external ? pc.Clip.SourceDurationUs : sourceTotalDurationUs;
            if (pc.Clip.IsStatic || pc.Clip.FrameImagePath is not null)
            {
                // A replacement hides the source picture but does not remove it. Keep
                // the index so removing the artwork after retiming reveals the same frame.
                int fIdx = pc.Clip.Kind switch
                {
                    TimelineClipKind.FreezeFrame => pc.Clip.FreezeSourceFrameIndex,
                    TimelineClipKind.VideoSource when clipFrames.Count > 0 =>
                        FindFrameIndexAtTimestampUs(clipFrames, pc.Clip.SourceStartUs),
                    _ => -1
                };
                slices.Add((pc.TimelineStartUs, pc.TimelineEndUs, fIdx, ci));
                continue;
            }

            if (clipFrames.Count == 0)
            {
                int count = Math.Max(1, (int)Math.Round(pc.DurationUs / (double)fallbackStepUs));
                long step = Math.Max(1L, pc.DurationUs / count);
                for (int k = 0; k < count; k++)
                {
                    long s = pc.TimelineStartUs + k * step;
                    long e = (k == count - 1) ? pc.TimelineEndUs : Math.Min(pc.TimelineEndUs, s + step);
                    if (e > s) slices.Add((s, e, -1, ci));
                }
                continue;
            }

            // Source video clip: find all source frames intersecting [SourceStartUs, SourceEndUs)
            int srcCount = clipFrames.Count;
            bool addedAny = false;
            int first = Math.Max(0, FindFrameIndexAtTimestampUs(clipFrames, pc.Clip.SourceStartUs));
            for (int f = first; f < srcCount; f++)
            {
                long fStart = clipFrames[f];
                long fEnd = f + 1 < srcCount
                    ? clipFrames[f + 1]
                    : Math.Max(fStart + fallbackStepUs, clipSourceDuration);
                if (fEnd <= pc.Clip.SourceStartUs) continue;
                if (fStart >= pc.Clip.SourceEndUs) break;

                long clippedStart = Math.Max(fStart, pc.Clip.SourceStartUs);
                long clippedEnd = Math.Min(fEnd, pc.Clip.SourceEndUs);
                if (clippedEnd <= clippedStart) continue;

                long tlStart = pc.TimelineStartUs + (clippedStart - pc.Clip.SourceStartUs);
                long tlEnd = pc.TimelineStartUs + (clippedEnd - pc.Clip.SourceStartUs);
                slices.Add((tlStart, tlEnd, external ? -1 : f, ci));
                addedAny = true;
            }

            if (!addedAny)
            {
                int rep = external ? -1 : FindNearestFrameIndexInClip(
                    clipFrames, pc.Clip.SourceStartUs, pc.Clip.SourceStartUs, pc.Clip.SourceEndUs, clipSourceDuration);
                slices.Add((pc.TimelineStartUs, pc.TimelineEndUs, rep, ci));
            }
        }

        _cachedSlices = slices;
        _cachedSlicesPtsRef = sourceFrameStartUs;
        _cachedSlicesSourceDurUs = sourceTotalDurationUs;
        _cachedSlicesFps = fallbackFps;
        return slices;
    }

    /// <summary>
    /// 将任意有效时间点吸附到 PR 风格离散帧左边界，并返回该帧的 [FrameStartUs, FrameEndUs] 跨度。
    /// snapToNearestFrameStart=false：鼠标点选/拖拽语义（落入哪一帧的 [Start, End) 格子就选哪一帧）；
    /// snapToNearestFrameStart=true：播放器帧 PTS 对齐语义（按距离最近的帧左边界吸附，避免 1/90000 舍入差 1us 被误吸退到上一帧）。
    /// </summary>
    public bool TrySnapEffectiveUsToFrameSpan(
        long effectiveUs,
        IReadOnlyList<long> sourceFrameStartUs,
        long sourceTotalDurationUs,
        double fallbackFps,
        out long frameStartUs,
        out long frameEndUs,
        out int sourceFrameIndex,
        bool snapToNearestFrameStart = false)
    {
        var slices = ComputeEffectiveFrameSlices(sourceFrameStartUs, sourceTotalDurationUs, fallbackFps);
        if (slices.Count == 0)
        {
            frameStartUs = 0L;
            frameEndUs = 0L;
            sourceFrameIndex = -1;
            return false;
        }

        long clamped = Math.Clamp(effectiveUs, 0L, Math.Max(0L, EffectiveVideoDurationUs));
        if (snapToNearestFrameStart)
        {
            int bestIdx = 0;
            long bestDiff = Math.Abs(slices[0].TimelineStartUs - clamped);
            for (int i = 1; i < slices.Count; i++)
            {
                long diff = Math.Abs(slices[i].TimelineStartUs - clamped);
                if (diff <= bestDiff)
                {
                    bestDiff = diff;
                    bestIdx = i;
                }
                else if (slices[i].TimelineStartUs > clamped)
                {
                    break;
                }
            }
            var best = slices[bestIdx];
            frameStartUs = best.TimelineStartUs;
            frameEndUs = best.TimelineEndUs;
            sourceFrameIndex = best.SourceFrameIndex;
            return true;
        }

        for (int i = 0; i < slices.Count; i++)
        {
            var s = slices[i];
            if (clamped < s.TimelineEndUs || i == slices.Count - 1)
            {
                frameStartUs = s.TimelineStartUs;
                frameEndUs = s.TimelineEndUs;
                sourceFrameIndex = s.SourceFrameIndex;
                return true;
            }
        }

        var last = slices[^1];
        frameStartUs = last.TimelineStartUs;
        frameEndUs = last.TimelineEndUs;
        sourceFrameIndex = last.SourceFrameIndex;
        return true;
    }

    private static (TimelineAudioClip Left, TimelineAudioClip Right) SplitAudioClip(
        TimelineAudioClip orig,
        long localOffsetUs,
        Guid? leftVideoId,
        Guid? rightVideoId)
    {
        if (orig.IsSilenceSpacer)
        {
            var left = orig with
            {
                ClipId = Guid.NewGuid(),
                LinkedVideoClipId = leftVideoId,
                SourceStartUs = 0L,
                SourceEndUs = localOffsetUs
            };
            var right = orig with
            {
                ClipId = Guid.NewGuid(),
                LinkedVideoClipId = rightVideoId,
                SourceStartUs = 0L,
                SourceEndUs = Math.Max(1L, orig.DurationUs - localOffsetUs)
            };
            return (left, right);
        }

        long splitSrcUs = orig.SourceStartUs + localOffsetUs;
        var leftA = orig with
        {
            ClipId = Guid.NewGuid(),
            LinkedVideoClipId = leftVideoId,
            SourceEndUs = splitSrcUs
        };
        var rightA = orig with
        {
            ClipId = Guid.NewGuid(),
            LinkedVideoClipId = rightVideoId,
            SourceStartUs = splitSrcUs
        };
        return (leftA, rightA);
    }

    private static int FindNearestFrameIndexInClip(
        IReadOnlyList<long> frameStartUs,
        long targetSourceUs,
        long clipStartUs,
        long clipEndUs,
        long totalDurationUs)
    {
        int count = frameStartUs.Count;
        if (count == 0) return -1;

        int best = TimelineMath.FindNearestFrameIndex(frameStartUs, targetSourceUs);
        if (best < 0) return -1;

        // Keep the matched frame strictly inside [clipStartUs, clipEndUs)
        if (frameStartUs[best] >= clipEndUs && best > 0)
        {
            int containing = TimelineMath.FindContainingFrameIndex(frameStartUs, Math.Max(clipStartUs, clipEndUs - 1L));
            if (containing >= 0) best = containing;
        }

        // 若因边界微小误差落到 clipStart 之前，向右微调 1 帧
        if (best + 1 < count && frameStartUs[best + 1] <= clipStartUs)
            best++;

        _ = totalDurationUs;
        return Math.Clamp(best, 0, count - 1);
    }

    /// <summary>
    /// 按比例调整整组图片的总时长，保留片段身份并分配舍入误差。
    /// </summary>
    public static ImmutableList<TimelineVideoClip> ScaleImageDurations(
        ImmutableList<TimelineVideoClip> clips, double seconds)
    {
        if (clips.Count == 0 || !double.IsFinite(seconds) || clips.Any(c => c.Kind != TimelineClipKind.ExternalImage))
            return clips;
        var durations = clips.Select(c => c.DurationUs).ToArray();
        var scaled = ScaleDurations(durations, seconds, minimum: TimelineVideoClip.MinPictureUs);
        if (scaled.SequenceEqual(durations)) return clips;
        var result = clips.ToBuilder();
        for (int i = 0; i < clips.Count; i++)
            result[i] = clips[i] with { SourceStartUs = 0L, SourceEndUs = scaled[i] };
        return result.ToImmutable();
    }

    /// <summary>批量调整静态片段和对应的静音占位段。</summary>
    public static TimelineEditResult SetStaticClipsDuration(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        IReadOnlySet<Guid> targetVideoClipIds,
        long newDurationUs)
    {
        if (videoClips.Count == 0 || targetVideoClipIds.Count == 0)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        long clampedDur = Math.Clamp(newDurationUs, TimelineVideoClip.MinPictureUs, TimelineVideoClip.MaxStaticClipDurationUs);
        bool changed = false;
        var nextVideos = videoClips.ToBuilder();
        var updatedIds = new HashSet<Guid>();

        for (int i = 0; i < nextVideos.Count; i++)
        {
            var clip = nextVideos[i];
            if (!clip.IsStatic || !targetVideoClipIds.Contains(clip.ClipId))
                continue;
            if (clip.DurationUs == clampedDur && clip.SourceStartUs == 0L)
                continue;

            nextVideos[i] = clip with
            {
                SourceStartUs = 0L,
                SourceEndUs = clampedDur
            };
            updatedIds.Add(clip.ClipId);
            changed = true;
        }

        if (!changed)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        var oldProj = Build(videoClips, audioClips);
        var positioned = CaptureAudioPlacement(oldProj);
        var nextAudios = positioned.ToBuilder();
        for (int i = 0; i < nextAudios.Count; i++)
        {
            var ac = nextAudios[i];
            if (ac.IsSilenceSpacer && ac.LinkedVideoClipId is Guid owner && updatedIds.Contains(owner))
            {
                nextAudios[i] = ac with
                {
                    SourceStartUs = 0L,
                    SourceEndUs = clampedDur
                };
            }
        }

        var finalV = nextVideos.ToImmutable();
        var finalA = OrderAudioByTime(finalV, nextAudios.ToImmutable());
        var proj = Build(finalV, finalA);
        Guid? firstUpdated = finalV.FirstOrDefault(c => updatedIds.Contains(c.ClipId))?.ClipId;
        long playheadUs = firstUpdated.HasValue ? (proj.FindVideoClip(firstUpdated.Value)?.TimelineStartUs ?? 0L) : 0L;
        return new TimelineEditResult(finalV, finalA, firstUpdated, null, playheadUs, Changed: true);
    }

    private static int FindFrameIndexAtTimestampUs(IReadOnlyList<long> frameStartUs, long targetUs) =>
        Math.Max(0, TimelineMath.FindContainingFrameIndex(frameStartUs, targetUs));
}
