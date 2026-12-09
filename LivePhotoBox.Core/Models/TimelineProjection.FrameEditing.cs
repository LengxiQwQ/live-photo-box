using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace LivePhotoBox.Models;

public sealed partial class TimelineProjection
{
    public static TimelineEditResult IsolateFrame(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        long startUs, long endUs, bool isAudioLinked)
    {
        var projection = Build(video, audio);
        if (startUs < 0 || endUs <= startUs || endUs > projection.EffectiveVideoDurationUs)
            return new(video, audio, null, null, startUs, Changed: false);

        var after = SplitFrameBoundary(video, audio, endUs, isAudioLinked);
        var before = SplitFrameBoundary(after.VideoClips, after.AudioClips, startUs, isAudioLinked);
        var frame = Build(before.VideoClips, before.AudioClips).VideoClips
            .FirstOrDefault(clip => clip.TimelineStartUs == startUs && clip.TimelineEndUs == endUs);
        return new(before.VideoClips, before.AudioClips, frame.Clip?.ClipId, null, startUs,
            Changed: after.Changed || before.Changed);
    }

    public static TimelineEditResult MoveFrame(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        long startUs, long endUs, long destinationUs, bool isAudioLinked, long? swapEndUs = null)
    {
        var unchanged = new TimelineEditResult(video, audio, null, null, startUs, Changed: false);
        var original = Build(video, audio);
        if (destinationUs < 0 || destinationUs > original.EffectiveVideoDurationUs ||
            (destinationUs >= startUs && destinationUs < endUs) || (!swapEndUs.HasValue && destinationUs == endUs))
            return unchanged;

        var isolated = IsolateFrame(video, audio, startUs, endUs, isAudioLinked);
        if (!isolated.NextSelectedVideoClipId.HasValue)
            return unchanged;

        var destination = swapEndUs.HasValue
            ? IsolateFrame(isolated.VideoClips, isolated.AudioClips, destinationUs, swapEndUs.Value, isAudioLinked)
            : SplitFrameBoundary(isolated.VideoClips, isolated.AudioClips, destinationUs, isAudioLinked);
        var before = Build(destination.VideoClips, destination.AudioClips);
        int from = destination.VideoClips.FindIndex(clip => clip.ClipId == isolated.NextSelectedVideoClipId);
        if (from < 0)
            return unchanged;

        var moving = destination.VideoClips[from];
        ImmutableList<TimelineVideoClip> reordered;
        if (swapEndUs.HasValue)
        {
            int to = destination.VideoClips.FindIndex(clip => clip.ClipId == destination.NextSelectedVideoClipId);
            if (to < 0 || to == from)
                return unchanged;
            var other = destination.VideoClips[to];
            reordered = destination.VideoClips
                .SetItem(from, other with { EditGroupId = moving.LogicalClipId })
                .SetItem(to, moving with { EditGroupId = other.LogicalClipId });
        }
        else
        {
            int slot = before.VideoClips.Count(clip => clip.TimelineStartUs < destinationUs);
            Guid? group = slot > 0 && slot < destination.VideoClips.Count &&
                destination.VideoClips[slot - 1].LogicalClipId == destination.VideoClips[slot].LogicalClipId
                    ? destination.VideoClips[slot].LogicalClipId : null;
            reordered = destination.VideoClips.RemoveAt(from).Insert(slot > from ? slot - 1 : slot,
                moving with { EditGroupId = group });
        }

        var after = Build(reordered, destination.AudioClips);
        var movedAudio = CaptureAudioPlacement(before);
        return new(reordered, OrderAudioByTime(reordered, movedAudio), moving.ClipId, null,
            after.FindVideoClip(moving.ClipId)!.Value.TimelineStartUs, Changed: true);
    }

    public static TimelineEditResult InsertFrameClip(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        long timelineUs, TimelineVideoClip inserted, bool isAudioLinked) =>
        InsertFrameClips(video, audio, timelineUs, [inserted], isAudioLinked);

    internal static TimelineEditResult InsertFrameClips(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        long timelineUs, IReadOnlyList<TimelineVideoClip> inserted, bool isAudioLinked)
    {
        if (inserted.Count == 0)
            return new(video, audio, null, null, timelineUs, Changed: false);
        var split = SplitFrameBoundary(video, audio, timelineUs, isAudioLinked);
        var projection = Build(split.VideoClips, split.AudioClips);
        int videoSlot = projection.VideoClips.Count(clip => clip.TimelineStartUs < timelineUs);
        var videos = split.VideoClips;
        var group = Guid.NewGuid();
        var batch = inserted.Select(clip => clip with { EditGroupId = group }).ToArray();
        if (videoSlot > 0 && videoSlot < videos.Count &&
            videos[videoSlot - 1].LogicalClipId == videos[videoSlot].LogicalClipId)
            videos = SplitLogicalGroupAt(videos, videoSlot, videos[videoSlot].LogicalClipId);

        var nextAudio = CaptureAudioPlacement(projection);
        if (isAudioLinked && projection.AudioClips.Any(clip => clip.Clip.LinkedVideoClipId.HasValue &&
                clip.TimelineStartUs <= timelineUs && timelineUs <= clip.TimelineEndUs))
        {
            nextAudio = nextAudio.AddRange(batch.Select(clip =>
                TimelineAudioClip.CreateSilenceSpacer(clip.DurationUs, linkedVideoClipId: clip.ClipId)
                    with { LinkedOffsetUs = 0 }));
        }
        var insertedVideo = videos.InsertRange(videoSlot, batch);
        return new(insertedVideo, OrderAudioByTime(insertedVideo, nextAudio), batch[0].ClipId, null, timelineUs, Changed: true);
    }

    private static TimelineEditResult SplitFrameBoundary(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        long timeUs, bool isAudioLinked)
    {
        var projection = Build(video, audio);
        if (!projection.VideoClips.Any(clip => clip.TimelineStartUs < timeUs && timeUs < clip.TimelineEndUs))
            return new(video, audio, null, null, timeUs, Changed: false);
        return SplitAt(video, audio, timeUs, isAudioLinked, minClipDurationUs: 1, preserveGroup: true);
    }

    internal static ImmutableList<TimelineVideoClip> GetLogicalClipMembers(
        ImmutableList<TimelineVideoClip> video, Guid id)
    {
        int index = video.FindIndex(clip => clip.ClipId == id);
        if (index < 0) return [];
        Guid group = video[index].LogicalClipId;
        int first = index;
        int last = index;
        while (first > 0 && video[first - 1].LogicalClipId == group) first--;
        while (last < video.Count - 1 && video[last + 1].LogicalClipId == group) last++;
        return video.GetRange(first, last - first + 1);
    }

    private static HashSet<Guid> ExpandLogicalClipIds(ImmutableList<TimelineVideoClip> video, IReadOnlySet<Guid> ids) =>
        ids.SelectMany(id => GetLogicalClipMembers(video, id)).Select(clip => clip.ClipId).ToHashSet();

    private static bool TryGetInternalGroupSeam(TimelineProjection projection, long time, out ProjectedVideoClip right)
    {
        for (int i = 1; i < projection.VideoClips.Count; i++)
        {
            right = projection.VideoClips[i];
            if (right.TimelineStartUs == time && projection.VideoClips[i - 1].Clip.LogicalClipId == right.Clip.LogicalClipId)
                return true;
        }
        right = default;
        return false;
    }

    private static bool HasRoomForVisibleSplit(TimelineProjection projection, ProjectedVideoClip clip,
        long timeUs, long minDurationUs)
    {
        int first = clip.Index;
        int last = clip.Index;
        Guid group = clip.Clip.LogicalClipId;
        var video = projection.VideoClips;
        while (first > 0 && video[first - 1].Clip.LogicalClipId == group) first--;
        while (last < video.Count - 1 && video[last + 1].Clip.LogicalClipId == group) last++;
        return timeUs - video[first].TimelineStartUs >= minDurationUs &&
               video[last].TimelineEndUs - timeUs >= minDurationUs;
    }

    private static ImmutableList<TimelineVideoClip> SplitLogicalGroupAt(
        ImmutableList<TimelineVideoClip> video, int index, Guid originalGroup)
    {
        Guid rightGroup = Guid.NewGuid();
        var result = video.ToBuilder();
        for (int i = index; i < video.Count && video[i].LogicalClipId == originalGroup; i++)
            result[i] = video[i] with { EditGroupId = rightGroup };
        return result.ToImmutable();
    }

    internal static ImmutableList<TimelineAudioClip> CaptureAudioPlacement(TimelineProjection projection) =>
        projection.AudioClips.Select(audio =>
        {
            if (audio.Clip.LinkedVideoClipId is Guid owner && projection.FindVideoClip(owner) is { } video)
                return audio.Clip with { LinkedOffsetUs = audio.TimelineStartUs - video.TimelineStartUs, FixedStartUs = null };

            return audio.Clip with { LinkedVideoClipId = null, LinkedOffsetUs = null, FixedStartUs = audio.TimelineStartUs };
        }).ToImmutableList();

    internal static ImmutableList<TimelineAudioClip> OrderAudioByTime(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio) =>
        Build(video, audio).AudioClips.OrderBy(clip => clip.TimelineStartUs).Select(clip => clip.Clip).ToImmutableList();

    internal bool HasConflictingAudioPlacement()
    {
        long end = 0;
        foreach (var audio in AudioClips.Where(clip => !clip.Clip.IsSilenceSpacer).OrderBy(clip => clip.TimelineStartUs))
        {
            if (audio.TimelineStartUs < end) return true;
            end = audio.TimelineEndUs;
        }
        return false;
    }

    private static ImmutableList<TimelineAudioClip> ReplaceOwnedAudio(TimelineProjection projection,
        ProjectedVideoClip oldVideo, params (TimelineVideoClip Clip, long OldOffsetUs)[] retained)
    {
        var result = ImmutableList.CreateBuilder<TimelineAudioClip>();
        var positioned = CaptureAudioPlacement(projection);
        foreach (var audio in projection.AudioClips)
        {
            var captured = positioned[audio.Index];
            if (captured.LinkedVideoClipId != oldVideo.Clip.ClipId)
            {
                result.Add(captured);
                continue;
            }

            foreach (var piece in retained)
            {
                long oldStart = oldVideo.TimelineStartUs + piece.OldOffsetUs;
                long start = Math.Max(audio.TimelineStartUs, oldStart);
                long end = Math.Min(audio.TimelineEndUs, oldStart + piece.Clip.DurationUs);
                if (end <= start) continue;
                long sourceStart = captured.IsSilenceSpacer ? 0 : captured.SourceStartUs + start - audio.TimelineStartUs;
                result.Add(captured with
                {
                    ClipId = Guid.NewGuid(), LinkedVideoClipId = piece.Clip.ClipId,
                    LinkedOffsetUs = start - oldStart,
                    SourceStartUs = sourceStart, SourceEndUs = sourceStart + end - start
                });
            }
        }
        return result.ToImmutable();
    }
}
