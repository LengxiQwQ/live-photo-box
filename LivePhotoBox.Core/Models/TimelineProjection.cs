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
public sealed class TimelineProjection
{
    /// <summary>默认最小片段时长（33.33ms ≈ 1 帧 @30fps）</summary>
    public const long DefaultMinClipDurationUs = 33_333L;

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
        long aCursor = 0L;
        if (audioClips != null)
        {
            for (int i = 0; i < audioClips.Count; i++)
            {
                var c = audioClips[i];
                long dur = c.DurationUs;
                if (dur <= 0L) continue;
                projAudios.Add(new ProjectedAudioClip(projAudios.Count, c, aCursor, aCursor + dur));
                aCursor += dur;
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
            !string.IsNullOrWhiteSpace(a.AssetPath) || a.SourceStartUs != 0L)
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

        for (int i = 0; i < AudioClips.Count; i++)
        {
            var p = AudioClips[i];
            if (timelineUs < p.TimelineEndUs || (i == AudioClips.Count - 1 && timelineUs <= p.TimelineEndUs))
                return p;
        }
        return null;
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
        long frameEnd = sourceFrameIndex + 1 < sourceFrameStartUs.Count
            ? sourceFrameStartUs[sourceFrameIndex + 1]
            : Math.Max(frameStart + DefaultMinClipDurationUs, sourceTotalDurationUs);
        long frameMid = frameStart + (frameEnd - frameStart) / 2L;

        // 优先在指定的 ClipId 中查找（解决切分/复制后优先跟随原片段）
        if (preferredClipId.HasValue)
        {
            var pref = FindVideoClip(preferredClipId.Value);
            if (pref.HasValue && pref.Value.Clip.Kind == TimelineClipKind.VideoSource &&
                frameMid >= pref.Value.Clip.SourceStartUs && frameMid <= pref.Value.Clip.SourceEndUs)
            {
                long offset = Math.Clamp(frameStart - pref.Value.Clip.SourceStartUs, 0L, pref.Value.DurationUs);
                return new TimelineCoverMapping(
                    pref.Value.Clip.ClipId, pref.Value.Index, sourceFrameIndex,
                    pref.Value.TimelineStartUs + offset, frameStart);
            }
        }

        for (int i = 0; i < VideoClips.Count; i++)
        {
            var p = VideoClips[i];
            if (p.Clip.Kind != TimelineClipKind.VideoSource)
                continue;
            if (frameMid >= p.Clip.SourceStartUs && frameMid <= p.Clip.SourceEndUs)
            {
                long offset = Math.Clamp(frameStart - p.Clip.SourceStartUs, 0L, p.DurationUs);
                return new TimelineCoverMapping(
                    p.Clip.ClipId, p.Index, sourceFrameIndex,
                    p.TimelineStartUs + offset, frameStart);
            }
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
            {
                return (timelineUs - p.TimelineStartUs) >= minClipDurationUs &&
                       (p.TimelineEndUs - timelineUs) >= minClipDurationUs;
            }
        }

        // 若播放头超出视频轨（如落在更长的解绑音频段尾部），自动允许分割该音频段
        var tailAudio = proj.FindAudioClipAt(timelineUs);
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
        long minClipDurationUs = DefaultMinClipDurationUs)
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
                var (leftA, rightA) = SplitAudioClip(audioHit.Value.Clip, localUs, null, null);
                var nextAudios = audioClips.RemoveAt(audioHit.Value.Index).InsertRange(audioHit.Value.Index, new[] { leftA, rightA });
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

        if (!hit.HasValue)
        {
            // 播放头超出视频轨时，自动回退分割播放头处的解绑音频段
            var tailAudio = proj.FindAudioClipAt(timelineUs);
            if (tailAudio.HasValue && !tailAudio.Value.Clip.LinkedVideoClipId.HasValue &&
                timelineUs - tailAudio.Value.TimelineStartUs >= minClipDurationUs &&
                tailAudio.Value.TimelineEndUs - timelineUs >= minClipDurationUs)
            {
                long localUs = timelineUs - tailAudio.Value.TimelineStartUs;
                var (leftA, rightA) = SplitAudioClip(tailAudio.Value.Clip, localUs, null, null);
                var nextAudios = audioClips.RemoveAt(tailAudio.Value.Index).InsertRange(tailAudio.Value.Index, new[] { leftA, rightA });
                return new TimelineEditResult(videoClips, nextAudios, null, rightA.ClipId, timelineUs, Changed: true);
            }
            return new TimelineEditResult(videoClips, audioClips, null, null, timelineUs, Changed: false);
        }

        if (timelineUs - hit.Value.TimelineStartUs < minClipDurationUs ||
            hit.Value.TimelineEndUs - timelineUs < minClipDurationUs)
        {
            return new TimelineEditResult(videoClips, audioClips, null, null, timelineUs, Changed: false);
        }

        long localOffsetUs = timelineUs - hit.Value.TimelineStartUs;
        var origV = hit.Value.Clip;
        var leftV = origV with
        {
            ClipId = Guid.NewGuid(),
            SourceEndUs = origV.IsStatic ? localOffsetUs : origV.SourceStartUs + localOffsetUs
        };
        var rightV = origV with
        {
            ClipId = Guid.NewGuid(),
            SourceStartUs = origV.IsStatic ? 0L : origV.SourceStartUs + localOffsetUs,
            SourceEndUs = origV.IsStatic ? (origV.DurationUs - localOffsetUs) : origV.SourceEndUs
        };

        var nextVideos = videoClips.RemoveAt(hit.Value.Index).InsertRange(hit.Value.Index, new[] { leftV, rightV });
        var nextAudioList = audioClips;
        Guid? nextSelectedAudio = null;

        if (isAudioLinked && audioClips.Count > 0)
        {
            int linkedIdx = FindLinkedAudioIndex(audioClips, origV.ClipId);
            if (linkedIdx >= 0)
            {
                var origA = audioClips[linkedIdx];
                if (localOffsetUs >= minClipDurationUs && origA.DurationUs - localOffsetUs >= minClipDurationUs)
                {
                    var (leftA, rightA) = SplitAudioClip(origA, localOffsetUs, leftV.ClipId, rightV.ClipId);
                    nextAudioList = audioClips.RemoveAt(linkedIdx).InsertRange(linkedIdx, new[] { leftA, rightA });
                    nextSelectedAudio = rightA.ClipId;
                }
                else
                {
                    nextAudioList = audioClips.SetItem(linkedIdx, origA with { LinkedVideoClipId = leftV.ClipId });
                }
            }
        }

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
        if (videoClips.Count <= 1)
            return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);

        var proj = Build(videoClips, audioClips);
        var hit = proj.FindVideoClip(clipId);
        if (!hit.HasValue)
            return new TimelineEditResult(videoClips, audioClips, null, null, 0L, Changed: false);

        int idx = hit.Value.Index;
        var nextVideos = videoClips.RemoveAt(idx);
        var nextAudios = audioClips;

        if (isAudioLinked)
        {
            int linkedIdx = FindLinkedAudioIndex(audioClips, clipId);
            if (linkedIdx >= 0)
                nextAudios = audioClips.RemoveAt(linkedIdx);
        }

        var nextProj = Build(nextVideos, nextAudios);
        int nextSelIdx = Math.Clamp(idx, 0, nextVideos.Count - 1);
        Guid nextSelId = nextVideos[nextSelIdx].ClipId;
        long nextPlayhead = Math.Clamp(hit.Value.TimelineStartUs, 0L, Math.Max(0L, nextProj.EffectiveVideoDurationUs));

        return new TimelineEditResult(nextVideos, nextAudios, nextSelId, null, nextPlayhead, Changed: true);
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
        var nextAudios = audioClips.RemoveAt(idx);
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
        var nextAudios = isAudioLinked
            ? audioClips.RemoveAll(a => a.LinkedVideoClipId.HasValue && clipIds.Contains(a.LinkedVideoClipId.Value))
            : audioClips;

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
        var nextAudios = audioClips.RemoveAll(a =>
            audioClipIds.Contains(a.ClipId) ||
            (a.LinkedVideoClipId.HasValue && linkedVideoIds.Contains(a.LinkedVideoClipId.Value)));

        if (nextVideos.Count == videoClips.Count && nextAudios.Count == audioClips.Count)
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
        if (c.VolumePercent == clamped) return audioClips;
        return audioClips.SetItem(idx, c with { VolumePercent = clamped, IsMuted = clamped == 0 });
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
        long minClipDurationUs = DefaultMinClipDurationUs)
    {
        int idx = videoClips.FindIndex(c => c.ClipId == clipId);
        if (idx < 0 || deltaUs == 0L)
            return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);

        var orig = videoClips[idx];
        TimelineVideoClip updated;
        long appliedDeltaUs;

        if (orig.IsStatic)
        {
            long newDur = Math.Clamp(
                orig.DurationUs + (isStartEdge ? -deltaUs : deltaUs),
                minClipDurationUs,
                TimelineVideoClip.MaxStaticClipDurationUs);
            appliedDeltaUs = isStartEdge ? (orig.DurationUs - newDur) : (newDur - orig.DurationUs);
            if (newDur == orig.DurationUs)
                return new TimelineEditResult(videoClips, audioClips, clipId, null, 0L, Changed: false);
            updated = orig with { SourceStartUs = 0L, SourceEndUs = newDur };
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
            int linkedIdx = FindLinkedAudioIndex(audioClips, clipId);
            if (linkedIdx >= 0)
            {
                var origA = audioClips[linkedIdx];
                TimelineAudioClip updatedA;
                if (origA.IsSilenceSpacer)
                {
                    updatedA = origA with { SourceStartUs = 0L, SourceEndUs = updated.DurationUs };
                }
                else if (isStartEdge)
                {
                    long nextAStart = Math.Clamp(origA.SourceStartUs + appliedDeltaUs, 0L, Math.Max(0L, origA.SourceEndUs - minClipDurationUs));
                    updatedA = origA with { SourceStartUs = nextAStart };
                }
                else
                {
                    long nextAEnd = Math.Clamp(origA.SourceEndUs + appliedDeltaUs, Math.Min(origA.SourceDurationUs, origA.SourceStartUs + minClipDurationUs), origA.SourceDurationUs);
                    updatedA = origA with { SourceEndUs = nextAEnd };
                }
                nextAudios = audioClips.SetItem(linkedIdx, updatedA);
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

        var nextAudios = audioClips.SetItem(idx, updated);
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

        if (trimStartToPlayhead)
            return playheadTimelineUs > hitV.Value.TimelineStartUs &&
                   hitV.Value.TimelineEndUs - playheadTimelineUs >= minClipDurationUs;
        return playheadTimelineUs < hitV.Value.TimelineEndUs &&
               playheadTimelineUs - hitV.Value.TimelineStartUs >= minClipDurationUs;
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

        if (trimStartToPlayhead)
        {
            if (playheadTimelineUs <= hitV.Value.TimelineStartUs ||
                hitV.Value.TimelineEndUs - playheadTimelineUs < minClipDurationUs)
                return new TimelineEditResult(videoClips, audioClips, hitV.Value.Clip.ClipId, null, playheadTimelineUs, Changed: false);

            return TrimVideoClipEdge(
                videoClips, audioClips, hitV.Value.Clip.ClipId,
                isStartEdge: true,
                deltaUs: playheadTimelineUs - hitV.Value.TimelineStartUs,
                isAudioLinked: isAudioLinked,
                minClipDurationUs: minClipDurationUs);
        }
        else
        {
            if (playheadTimelineUs >= hitV.Value.TimelineEndUs ||
                playheadTimelineUs - hitV.Value.TimelineStartUs < minClipDurationUs)
                return new TimelineEditResult(videoClips, audioClips, hitV.Value.Clip.ClipId, null, playheadTimelineUs, Changed: false);

            return TrimVideoClipEdge(
                videoClips, audioClips, hitV.Value.Clip.ClipId,
                isStartEdge: false,
                deltaUs: playheadTimelineUs - hitV.Value.TimelineEndUs,
                isAudioLinked: isAudioLinked,
                minClipDurationUs: minClipDurationUs);
        }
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

        var clip = videoClips[oldIndex];
        var nextVideos = videoClips.RemoveAt(oldIndex).Insert(clampedTarget, clip);
        var nextAudios = audioClips;

        if (isAudioLinked && audioClips.Count > 0)
        {
            // 按新视频顺序重排已联动的音频段，未联动段保留在末尾
            var byVideoId = new Dictionary<Guid, TimelineAudioClip>();
            var unlinked = new List<TimelineAudioClip>();
            foreach (var a in audioClips)
            {
                if (a.LinkedVideoClipId.HasValue && !byVideoId.ContainsKey(a.LinkedVideoClipId.Value))
                    byVideoId[a.LinkedVideoClipId.Value] = a;
                else
                    unlinked.Add(a);
            }

            var reordered = ImmutableList.CreateBuilder<TimelineAudioClip>();
            foreach (var v in nextVideos)
            {
                if (byVideoId.TryGetValue(v.ClipId, out var linkedA))
                    reordered.Add(linkedA);
            }
            reordered.AddRange(unlinked);
            nextAudios = reordered.ToImmutable();
        }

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
        int insertIdx = workingVideos.Count;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            if (timelineUs <= proj.VideoClips[i].TimelineStartUs + 1_000L)
            {
                insertIdx = i;
                break;
            }
        }

        var nextVideos = workingVideos.Insert(insertIdx, staticClip);
        var nextAudios = workingAudios;
        if (isAudioLinked && workingAudios.Count > 0)
        {
            var silence = TimelineAudioClip.CreateSilenceSpacer(staticClip.DurationUs, linkedVideoClipId: staticClip.ClipId);
            int audioInsertIdx = Math.Clamp(insertIdx, 0, workingAudios.Count);
            nextAudios = workingAudios.Insert(audioInsertIdx, silence);
        }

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
        int insertIdx = workingVideos.Count;
        for (int i = 0; i < proj.VideoClips.Count; i++)
        {
            if (timelineUs <= proj.VideoClips[i].TimelineStartUs + 1_000L)
            {
                insertIdx = i;
                break;
            }
        }

        var nextVideos = workingVideos.Insert(insertIdx, extVideoClip);
        var nextAudios = workingAudios;
        if (isAudioLinked)
        {
            if (extHasAudio)
            {
                if (workingAudios.Count == 0 && workingVideos.Count > 0)
                {
                    var builder = ImmutableList.CreateBuilder<TimelineAudioClip>();
                    foreach (var v in workingVideos)
                    {
                        builder.Add(TimelineAudioClip.CreateSilenceSpacer(v.DurationUs, linkedVideoClipId: v.ClipId));
                    }
                    workingAudios = builder.ToImmutable();
                }

                var extAudio = TimelineAudioClip.CreateSource(
                    extVideoClip.SourceStartUs,
                    extVideoClip.SourceEndUs,
                    extVideoClip.SourceDurationUs,
                    linkedVideoClipId: extVideoClip.ClipId) with
                {
                    AssetPath = extVideoClip.AssetPath
                };

                int audioInsertIdx = Math.Clamp(insertIdx, 0, workingAudios.Count);
                nextAudios = workingAudios.Insert(audioInsertIdx, extAudio);
            }
            else if (workingAudios.Count > 0)
            {
                var silence = TimelineAudioClip.CreateSilenceSpacer(extVideoClip.DurationUs, linkedVideoClipId: extVideoClip.ClipId);
                int audioInsertIdx = Math.Clamp(insertIdx, 0, workingAudios.Count);
                nextAudios = workingAudios.Insert(audioInsertIdx, silence);
            }
        }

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

        long leftDur = cutStart - pClip.Clip.SourceStartUs;
        long rightDur = pClip.Clip.SourceEndUs - cutEnd;

        // 如果删掉这一帧会把整个视频清空则拒绝
        if (leftDur <= 1_000L && rightDur <= 1_000L && videoClips.Count <= 1)
            return new TimelineEditResult(videoClips, audioClips, pClip.Clip.ClipId, null, timelineUs, Changed: false);

        var replacementsV = new List<TimelineVideoClip>(2);
        TimelineVideoClip? leftV = null;
        TimelineVideoClip? rightV = null;
        if (leftDur > 1_000L)
        {
            leftV = pClip.Clip with { ClipId = Guid.NewGuid(), SourceEndUs = cutStart };
            replacementsV.Add(leftV);
        }
        if (rightDur > 1_000L)
        {
            rightV = pClip.Clip with { ClipId = Guid.NewGuid(), SourceStartUs = cutEnd };
            replacementsV.Add(rightV);
        }

        var nextVideos = videoClips.RemoveAt(pClip.Index).InsertRange(pClip.Index, replacementsV);
        var nextAudios = audioClips;

        if (isAudioLinked)
        {
            int linkedIdx = FindLinkedAudioIndex(audioClips, pClip.Clip.ClipId);
            if (linkedIdx >= 0)
            {
                var origA = audioClips[linkedIdx];
                var replacementsA = new List<TimelineAudioClip>(2);
                if (leftV != null && leftDur > 1_000L)
                {
                    long aLeftEnd = Math.Min(origA.SourceEndUs, origA.SourceStartUs + leftDur);
                    if (aLeftEnd > origA.SourceStartUs)
                        replacementsA.Add(origA with { ClipId = Guid.NewGuid(), LinkedVideoClipId = leftV.ClipId, SourceEndUs = aLeftEnd });
                }
                if (rightV != null && rightDur > 1_000L)
                {
                    long aRightStart = Math.Min(origA.SourceEndUs, origA.SourceStartUs + (cutEnd - pClip.Clip.SourceStartUs));
                    if (origA.SourceEndUs > aRightStart)
                        replacementsA.Add(origA with { ClipId = Guid.NewGuid(), LinkedVideoClipId = rightV.ClipId, SourceStartUs = aRightStart });
                }
                nextAudios = audioClips.RemoveAt(linkedIdx).InsertRange(linkedIdx, replacementsA);
            }
        }

        Guid? nextSel = rightV?.ClipId ?? leftV?.ClipId ?? (nextVideos.Count > 0 ? nextVideos[0].ClipId : null);
        long nextPlayhead = pClip.TimelineStartUs + Math.Max(0L, leftDur);
        return new TimelineEditResult(nextVideos, nextAudios, nextSel, null, nextPlayhead, Changed: true);
    }

    /// <summary>
    /// 将视频片段与音频片段进行一对一绑定（PR 风格 Link）。
    /// </summary>
    public static TimelineEditResult LinkVideoAndAudioClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid videoClipId,
        Guid audioClipId)
    {
        if (!videoClips.Any(v => v.ClipId == videoClipId))
            return new TimelineEditResult(videoClips, audioClips, videoClipId, audioClipId, 0L, Changed: false);

        int aIdx = audioClips.FindIndex(a => a.ClipId == audioClipId);
        if (aIdx < 0)
            return new TimelineEditResult(videoClips, audioClips, videoClipId, audioClipId, 0L, Changed: false);

        var nextAudios = audioClips;
        // 先解除原先绑定到同一 videoClipId 的其他音频段，保持一对一清晰关系
        for (int i = 0; i < nextAudios.Count; i++)
        {
            if (i != aIdx && nextAudios[i].LinkedVideoClipId == videoClipId)
                nextAudios = nextAudios.SetItem(i, nextAudios[i] with { LinkedVideoClipId = null });
        }

        if (nextAudios[aIdx].LinkedVideoClipId == videoClipId && ReferenceEquals(nextAudios, audioClips))
            return new TimelineEditResult(videoClips, audioClips, videoClipId, audioClipId, 0L, Changed: false);

        nextAudios = nextAudios.SetItem(aIdx, nextAudios[aIdx] with { LinkedVideoClipId = videoClipId });
        return new TimelineEditResult(videoClips, nextAudios, videoClipId, audioClipId, 0L, Changed: true);
    }

    /// <summary>
    /// 解除指定视频片段或音频片段的音画绑定关系（PR 风格 Unlink）。
    /// </summary>
    public static TimelineEditResult UnlinkClip(
        ImmutableList<TimelineVideoClip> videoClips,
        ImmutableList<TimelineAudioClip> audioClips,
        Guid? videoClipId,
        Guid? audioClipId)
    {
        bool changed = false;
        var nextAudios = audioClips;
        for (int i = 0; i < nextAudios.Count; i++)
        {
            var a = nextAudios[i];
            bool match = (audioClipId.HasValue && a.ClipId == audioClipId.Value && a.LinkedVideoClipId.HasValue) ||
                         (videoClipId.HasValue && a.LinkedVideoClipId == videoClipId.Value);
            if (match)
            {
                nextAudios = nextAudios.SetItem(i, a with { LinkedVideoClipId = null });
                changed = true;
            }
        }
        return new TimelineEditResult(videoClips, nextAudios, videoClipId, audioClipId, 0L, Changed: changed);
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

        var clip = audioClips[oldIndex];
        var nextAudios = audioClips.RemoveAt(oldIndex).Insert(clampedTarget, clip);
        var nextProj = Build(videoClips, nextAudios);
        var moved = nextProj.FindAudioClip(audioClipId);
        return new TimelineEditResult(videoClips, nextAudios, null, audioClipId, moved?.TimelineStartUs ?? 0L, Changed: true);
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
        long fallbackStepUs = Math.Max(16_667L, (long)Math.Round(1_000_000.0 / Math.Max(1.0, fallbackFps)));

        for (int ci = 0; ci < VideoClips.Count; ci++)
        {
            var pc = VideoClips[ci];
            if (pc.DurationUs <= 0L) continue;

            if (pc.Clip.IsStatic || sourceFrameStartUs.Count == 0)
            {
                int count = Math.Max(1, (int)Math.Round(pc.DurationUs / (double)fallbackStepUs));
                long step = Math.Max(1L, pc.DurationUs / count);
                int fIdx = pc.Clip.Kind == TimelineClipKind.FreezeFrame ? pc.Clip.FreezeSourceFrameIndex : -1;
                for (int k = 0; k < count; k++)
                {
                    long s = pc.TimelineStartUs + k * step;
                    long e = (k == count - 1) ? pc.TimelineEndUs : Math.Min(pc.TimelineEndUs, s + step);
                    if (e > s) slices.Add((s, e, fIdx, ci));
                }
                continue;
            }

            // Source video clip: find all source frames intersecting [SourceStartUs, SourceEndUs)
            int srcCount = sourceFrameStartUs.Count;
            bool addedAny = false;
            for (int f = 0; f < srcCount; f++)
            {
                long fStart = sourceFrameStartUs[f];
                long fEnd = f + 1 < srcCount
                    ? sourceFrameStartUs[f + 1]
                    : Math.Max(fStart + fallbackStepUs, sourceTotalDurationUs);
                if (fEnd <= pc.Clip.SourceStartUs) continue;
                if (fStart >= pc.Clip.SourceEndUs) break;

                long clippedStart = Math.Max(fStart, pc.Clip.SourceStartUs);
                long clippedEnd = Math.Min(fEnd, pc.Clip.SourceEndUs);
                if (clippedEnd <= clippedStart) continue;

                long tlStart = pc.TimelineStartUs + (clippedStart - pc.Clip.SourceStartUs);
                long tlEnd = pc.TimelineStartUs + (clippedEnd - pc.Clip.SourceStartUs);
                slices.Add((tlStart, tlEnd, f, ci));
                addedAny = true;
            }

            if (!addedAny)
            {
                int rep = FindNearestFrameIndexInClip(sourceFrameStartUs, pc.Clip.SourceStartUs, pc.Clip.SourceStartUs, pc.Clip.SourceEndUs, sourceTotalDurationUs);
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

    private static int FindLinkedAudioIndex(ImmutableList<TimelineAudioClip> audioClips, Guid videoClipId)
    {
        for (int i = 0; i < audioClips.Count; i++)
        {
            if (audioClips[i].LinkedVideoClipId == videoClipId)
                return i;
        }
        return -1;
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

        int lo = 0;
        int hi = count - 1;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo + 1) >> 1);
            if (frameStartUs[mid] <= targetSourceUs)
                lo = mid;
            else
                hi = mid - 1;
        }

        // 确保落在 clip 区间内
        int best = lo;
        if (best + 1 < count)
        {
            long d0 = Math.Abs(frameStartUs[best] - targetSourceUs);
            long d1 = Math.Abs(frameStartUs[best + 1] - targetSourceUs);
            if (d1 < d0 && frameStartUs[best + 1] < clipEndUs)
                best = best + 1;
        }

        // 若因边界微小误差落到 clipStart 之前，向右微调 1 帧
        if (best + 1 < count)
        {
            long fEnd = frameStartUs[best + 1];
            if (fEnd <= clipStartUs)
                best++;
        }

        _ = totalDurationUs;
        return Math.Clamp(best, 0, count - 1);
    }
}
