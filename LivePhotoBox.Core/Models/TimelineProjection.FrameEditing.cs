using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace LivePhotoBox.Models;

public sealed partial class TimelineProjection
{
    // A frame edit changes pictures only. Pin the original soundtrack before applying
    // the new video order, including clips whose start changed due to a ripple.
    public static TimelineEditResult FinishFrameEdit(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        TimelineEditResult edit)
    {
        if (!edit.Changed) return edit;
        var before = Build(video, audio);
        var after = Build(edit.VideoClips, null);
        var positions = new Dictionary<Guid, ProjectedVideoClip>(after.VideoClips.Count);
        for (int i = 0; i < after.VideoClips.Count; i++)
            positions.TryAdd(after.VideoClips[i].Clip.ClipId, after.VideoClips[i]);
        var affected = before.VideoClips.Where(old =>
            !positions.TryGetValue(old.Clip.ClipId, out var now) ||
            now.TimelineStartUs != old.TimelineStartUs || now.Clip != old.Clip)
            .Select(p => p.Clip.ClipId).ToHashSet();
        var sound = audio;
        if (audio.Count > 0 && affected.Count > 0)
        {
            var detach = UnlinkClips(video, audio, affected, new HashSet<Guid>(), null, null);
            sound = detach.AudioClips;
        }

        // A manual split starts a new origin. Temporary cuts within that origin
        // disappear only when source frames become adjacent in the original order.
        var result = edit.VideoClips.ToBuilder();
        var used = new HashSet<Guid>();
        for (int i = 0; i < result.Count; i++)
        {
            var piece = result[i];
            var origin = piece.FrameOrigin ?? piece.LogicalClipId;
            var prev = i > 0 ? result[i - 1] : null;
            bool contiguous = prev != null && (prev.FrameOrigin ?? prev.LogicalClipId) == origin &&
                ContinuesSource(prev, piece);
            Guid group = contiguous ? prev!.LogicalClipId : used.Add(origin) ? origin : Guid.NewGuid();
            result[i] = piece with { FrameOrigin = origin, EditGroupId = group };
        }
        return edit with { VideoClips = result.ToImmutable(), AudioClips = sound };

        static bool ContinuesSource(TimelineVideoClip left, TimelineVideoClip right)
        {
            if (left.Kind == TimelineClipKind.ExternalImage && right.Kind == TimelineClipKind.ExternalImage)
                return true;

            // A retimed video frame is stored as a freeze starting at zero. Its
            // original interval still identifies its neighbours in the source.
            var kind = left.Original?.Kind ?? left.Kind;
            return kind is TimelineClipKind.VideoSource or TimelineClipKind.ExternalVideo &&
                kind == (right.Original?.Kind ?? right.Kind) &&
                left.OccurrenceId == right.OccurrenceId &&
                left.FrameImagePath == null && right.FrameImagePath == null &&
                StringComparer.OrdinalIgnoreCase.Equals(left.AssetPath, right.AssetPath) &&
                (left.Original?.End ?? left.SourceEndUs) == (right.Original?.Start ?? right.SourceStartUs);
        }
    }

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

    public static TimelineEditResult MovePictures(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        IReadOnlyList<(long Start, long End)> frames, long destination, int primary)
    {
        var unchanged = new TimelineEditResult(video, audio, null, null, 0, false);
        if (frames.Count == 0 || primary < 0 || primary >= frames.Count) return unchanged;
        if (frames.Count == 1)
            return MoveFrame(video, audio, frames[0].Start, frames[0].End, destination, false);

        var parts = SplitFrameBoundary(video, [], destination, false).VideoClips;
        var ids = new HashSet<Guid>();
        Guid focus = default;
        for (int i = 0; i < frames.Count; i++)
        {
            var isolated = IsolateFrame(parts, [], frames[i].Start, frames[i].End, false);
            if (isolated.NextSelectedVideoClipId is not Guid id || !ids.Add(id)) return unchanged;
            parts = isolated.VideoClips;
            if (i == primary) focus = id;
        }
        var moving = parts.Where(c => ids.Contains(c.ClipId)).ToArray();
        int slot = Build(parts, null).VideoClips.Count(p => p.TimelineStartUs < destination && !ids.Contains(p.Clip.ClipId));
        var result = parts.RemoveAll(c => ids.Contains(c.ClipId)).InsertRange(slot, moving);
        if (result.SequenceEqual(parts)) return unchanged;
        long time = Build(result, null).FindVideoClip(focus)!.Value.TimelineStartUs;
        return new(result, audio, focus, null, time, true);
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
                .SetItem(from, isAudioLinked ? other with { EditGroupId = moving.LogicalClipId } : other)
                .SetItem(to, isAudioLinked ? moving with { EditGroupId = other.LogicalClipId } : moving);
        }
        else
        {
            int slot = before.VideoClips.Count(clip => clip.TimelineStartUs < destinationUs);
            Guid? group = slot > 0 && slot < destination.VideoClips.Count &&
                destination.VideoClips[slot - 1].LogicalClipId == destination.VideoClips[slot].LogicalClipId
                    ? destination.VideoClips[slot].LogicalClipId : null;
            reordered = destination.VideoClips.RemoveAt(from).Insert(slot > from ? slot - 1 : slot,
                isAudioLinked ? moving with { EditGroupId = group } : moving);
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
        if (isAudioLinked && videoSlot > 0 && videoSlot < videos.Count &&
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
            result[i] = video[i] with { EditGroupId = rightGroup, FrameOrigin = null };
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
        long videoEnd = EffectiveVideoDurationUs;
        if (videoEnd <= 0L)
            return false;

        long end = 0L;
        foreach (var audio in AudioClips
            .Where(clip => !clip.Clip.IsSilenceSpacer && clip.TimelineStartUs < videoEnd && clip.TimelineEndUs > 0L)
            .OrderBy(clip => clip.TimelineStartUs))
        {
            long clippedStart = Math.Max(0L, audio.TimelineStartUs);
            long clippedEnd = Math.Min(videoEnd, audio.TimelineEndUs);
            if (clippedEnd <= clippedStart) continue;
            if (clippedStart < end) return true;
            end = clippedEnd;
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
