using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace LivePhotoBox.Models;

public sealed partial class TimelineProjection
{
    private const long MinTime = TimelineVideoClip.MinPictureUs;
    private const long MaxTime = TimelineVideoClip.MaxStaticClipDurationUs;

    // Round cumulative boundaries, so 24 pictures at 24 fps end at exactly one second.
    internal static long PeriodAt(double period, int index) =>
        (long)Math.Round((index + 1d) * period) - (long)Math.Round(index * period);

    internal static TimelineVideoClip WithPictureDuration(TimelineVideoClip clip, long duration,
        int sourceIndex, string? heldImage = null, bool restore = false)
    {
        long target = Math.Clamp(duration, MinTime, MaxTime);
        var original = clip.Original ?? new TimelineVideoClip.OriginalPicture(
            clip.Kind, clip.SourceStartUs, clip.SourceEndUs, clip.FreezeSourceFrameIndex);
        if (restore || (target == original.End - original.Start && clip.Kind != TimelineClipKind.ExternalImage))
            return clip with
            {
                Kind = original.Kind, SourceStartUs = original.Start, SourceEndUs = original.End,
                FreezeSourceFrameIndex = original.Index, Original = null, HeldImagePath = null
            };
        if (target == clip.DurationUs) return clip;
        if (original.Kind == TimelineClipKind.ExternalVideo && heldImage == null && clip.HeldImagePath == null)
            throw new InvalidOperationException("Missing external frame snapshot.");
        return clip with
        {
            Original = original, SourceStartUs = 0, SourceEndUs = target,
            Kind = original.Kind == TimelineClipKind.ExternalImage ? original.Kind : TimelineClipKind.FreezeFrame,
            FreezeSourceFrameIndex = clip.IsStatic ? clip.FreezeSourceFrameIndex : sourceIndex,
            HeldImagePath = heldImage ?? clip.HeldImagePath
        };
    }

    internal static List<(int Index, long DelayUs)> GifTiming(IEnumerable<long> durations)
    {
        var output = new List<(int, long)>();
        long elapsed = 0, written = 0;
        int index = 0;
        foreach (long duration in durations)
        {
            elapsed += duration;
            // For rates above 50 fps, sample every 20 ms. Skip a source
            // picture only when its entire interval has already been covered.
            if (elapsed > written)
            {
                long boundary = Math.Max(written + 20_000, (elapsed + 5_000) / 10_000 * 10_000);
                output.Add((index, boundary - written));
                written = boundary;
            }
            index++;
        }
        long end = Math.Max(20_000, (elapsed + 5_000) / 10_000 * 10_000);
        if (output.Count > 1 && written > end)
        {
            long start = written - output[^1].Item2;
            output.RemoveAt(output.Count - 1);
            output[^1] = (output[^1].Item1, output[^1].Item2 + end - start);
        }
        return output;
    }

    internal static long[] ScaleDurations(IReadOnlyList<long> durations, double seconds, long minimum = MinTime)
    {
        if (durations.Count == 0 || !double.IsFinite(seconds)) return [];
        long total = (long)Math.Round(Math.Clamp(seconds * 1_000_000d, minimum * durations.Count, MaxTime * durations.Count));
        double lo = 0, hi = (double)MaxTime / Math.Max(1L, durations.Min());
        for (int n = 0; n < 50; n++)
        {
            double mid = (lo + hi) / 2;
            if (durations.Sum(d => Math.Clamp(d * mid, minimum, MaxTime)) < total) lo = mid;
            else hi = mid;
        }
        var result = new long[durations.Count];
        double carry = 0;
        for (int i = 0; i < result.Length; i++)
        {
            int left = result.Length - i - 1;
            double exact = Math.Clamp(durations[i] * hi, minimum, MaxTime) + carry;
            long dur = Math.Clamp((long)Math.Round(exact), Math.Max(minimum, total - MaxTime * left), Math.Min(MaxTime, total - minimum * left));
            result[i] = dur;
            carry = exact - dur;
            total -= dur;
        }
        return result;
    }

    internal static ImmutableList<TimelineVideoClip> SetSequencePeriod(
        ImmutableList<TimelineVideoClip> clips, IReadOnlySet<Guid> selected, double period, bool uniform)
    {
        if (!double.IsFinite(period) || period < MinTime || period > MaxTime) return clips;
        int i = 0;
        return clips.ConvertAll(c =>
        {
            if (!selected.Contains(c.ClipId) || c.Kind != TimelineClipKind.ExternalImage) return c;
            long duration = PeriodAt(period, i++);
            var next = c with { BasePeriodUs = period };
            return c.HasCustomTime && !uniform ? next : next with
            {
                SourceStartUs = 0, SourceEndUs = duration, Original = null
            };
        });
    }

    // Split only at edited frames. Untouched runs keep their source timestamps.
    internal static TimelineEditResult RetimePictures(
        ImmutableList<TimelineVideoClip> video, ImmutableList<TimelineAudioClip> audio,
        IReadOnlyList<(long TimelineStartUs, long TimelineEndUs, int SourceFrameIndex, int ClipIndex)> slices,
        IReadOnlyDictionary<int, long> targets, int focus, bool restore,
        IReadOnlyDictionary<int, string>? snapshots = null)
    {
        if (slices.Count == 0 || targets.Count == 0)
            return new(video, audio, null, null, 0, false);

        int safeFocus = Math.Clamp(focus, 0, slices.Count - 1);
        var projection = Build(video, audio);
        var pieces = ImmutableList.CreateBuilder<TimelineVideoClip>();
        int cursor = 0;
        long start = 0;
        long focusShiftUs = 0L;

        for (int i = 0; i < slices.Count; i++)
        {
            var slice = slices[i];
            if (!targets.TryGetValue(i, out long target)) continue;
            if (slice.ClipIndex < 0 || slice.ClipIndex >= projection.VideoClips.Count) continue;
            var owner = projection.VideoClips[slice.ClipIndex];
            var source = owner.Clip;
            long oldDurationUs = slice.TimelineEndUs - slice.TimelineStartUs;
            long clampedTarget = Math.Clamp(target, MinTime, MaxTime);
            if (restore ? !source.HasCustomTime : clampedTarget == oldDurationUs) continue;
            if (cursor < owner.Index)
            {
                if (start != 0)
                {
                    var tail = projection.VideoClips[cursor];
                    pieces.Add(Slice(tail, start, tail.TimelineEndUs));
                    cursor++;
                }
                while (cursor < owner.Index) pieces.Add(video[cursor++]);
                start = 0;
            }
            long begin = start == 0 ? owner.TimelineStartUs : start;
            if (begin < slice.TimelineStartUs) pieces.Add(Slice(owner, begin, slice.TimelineStartUs));
            var isolated = Slice(owner, slice.TimelineStartUs, slice.TimelineEndUs);
            var next = WithPictureDuration(isolated, clampedTarget, slice.SourceFrameIndex, snapshots?.GetValueOrDefault(i), restore);
            if (restore && next.Kind == TimelineClipKind.ExternalImage)
                next = next with { SourceStartUs = 0L, SourceEndUs = clampedTarget };
            pieces.Add(next);
            if (i < safeFocus)
                focusShiftUs += next.DurationUs - oldDurationUs;
            start = slice.TimelineEndUs;
            if (start == owner.TimelineEndUs) { cursor++; start = 0; }
        }
        if (pieces.Count == 0) return new(video, audio, null, null, 0, false);
        if (start != 0)
        {
            var tail = projection.VideoClips[cursor++];
            pieces.Add(Slice(tail, start, tail.TimelineEndUs));
        }
        while (cursor < video.Count) pieces.Add(video[cursor++]);
        long time = Math.Max(0L, slices[safeFocus].TimelineStartUs + focusShiftUs);
        return new(pieces.ToImmutable(), audio, null, null, time, true);

        static TimelineVideoClip Slice(ProjectedVideoClip owner, long first, long end)
        {
            if (first == owner.TimelineStartUs && end == owner.TimelineEndUs) return owner.Clip;
            if (owner.Clip.IsStatic)
            {
                return owner.Clip with
                {
                    ClipId = Guid.NewGuid(),
                    EditGroupId = owner.Clip.LogicalClipId,
                    OccurrenceId = first == owner.TimelineStartUs ? owner.Clip.OccurrenceId : Guid.NewGuid(),
                    Original = null,
                    SourceStartUs = 0L,
                    SourceEndUs = Math.Max(0L, end - first)
                };
            }
            return owner.Clip with
            {
                ClipId = Guid.NewGuid(), EditGroupId = owner.Clip.LogicalClipId,
                SourceStartUs = owner.Clip.SourceStartUs + first - owner.TimelineStartUs,
                SourceEndUs = owner.Clip.SourceStartUs + end - owner.TimelineStartUs
            };
        }
    }
}
