using System;
using System.Collections.Generic;

namespace LivePhotoBox.Media.Models;

public sealed record VideoSegmentSpec(long StartUs, long EndUs, long CoverUs);

public enum VideoSegmentIssueCode
{
    NoSegments,
    NegativeStart,
    EndNotAfterStart,
    DurationTooShort,
    DurationTooLong,
    BeyondSourceDuration,
    CoverOutsideSegment
}

public sealed record VideoSegmentIssue(int SegmentIndex, VideoSegmentIssueCode Code);

public static class VideoSegmentRules
{
    public const long MinDurationUs = 1_000_000;
    public const long MaxDurationUs = 5_000_000;
    public const long DefaultDurationUs = 3_000_000;

    public static IReadOnlyList<VideoSegmentIssue> Validate(
        IReadOnlyList<VideoSegmentSpec> segments, long sourceDurationUs)
    {
        if (segments is null || segments.Count == 0)
            return [new VideoSegmentIssue(-1, VideoSegmentIssueCode.NoSegments)];

        var issues = new List<VideoSegmentIssue>();
        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            var code = ValidateOne(s, sourceDurationUs);
            if (code is { } c) issues.Add(new VideoSegmentIssue(i, c));
        }
        return issues;
    }

    private static VideoSegmentIssueCode? ValidateOne(VideoSegmentSpec s, long sourceDurationUs)
    {
        if (s.StartUs < 0) return VideoSegmentIssueCode.NegativeStart;
        if (s.EndUs <= s.StartUs) return VideoSegmentIssueCode.EndNotAfterStart;
        long duration = s.EndUs - s.StartUs;
        if (duration < MinDurationUs) return VideoSegmentIssueCode.DurationTooShort;
        if (duration > MaxDurationUs) return VideoSegmentIssueCode.DurationTooLong;
        if (s.EndUs > sourceDurationUs) return VideoSegmentIssueCode.BeyondSourceDuration;
        if (s.CoverUs < s.StartUs || s.CoverUs >= s.EndUs) return VideoSegmentIssueCode.CoverOutsideSegment;
        return null;
    }

    public static VideoSegmentSpec? CreateDefault(long sourceDurationUs, long startUs)
    {
        if (sourceDurationUs < MinDurationUs) return null;
        long maxStart = Math.Max(0, sourceDurationUs - DefaultDurationUs);
        long start = Math.Clamp(startUs, 0, maxStart);
        long end = Math.Min(sourceDurationUs, start + DefaultDurationUs);
        if (end - start < MinDurationUs)
            start = Math.Max(0, end - MinDurationUs);
        return new VideoSegmentSpec(start, end, start + (end - start) / 2);
    }
}
