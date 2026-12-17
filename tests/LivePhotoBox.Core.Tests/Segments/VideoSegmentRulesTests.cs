using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentRulesTests
{
    [Fact]
    public void Validate_AcceptsBoundariesAndOverlap()
    {
        var segments = new[]
        {
            new VideoSegmentSpec(0, 1_000_000, 0),
            new VideoSegmentSpec(1_000_000, 6_000_000, 5_999_999),
            new VideoSegmentSpec(5_000_000, 8_000_000, 6_500_000)
        };
        Assert.Empty(VideoSegmentRules.Validate(segments, 8_000_000));
    }

    [Fact]
    public void Validate_RejectsEmptySelection()
    {
        var issue = Assert.Single(VideoSegmentRules.Validate([], 8_000_000));
        Assert.Equal(-1, issue.SegmentIndex);
        Assert.Equal(VideoSegmentIssueCode.NoSegments, issue.Code);
    }

    [Theory]
    [InlineData(-1, 2_000_000, 1_000_000, VideoSegmentIssueCode.NegativeStart)]
    [InlineData(2_000_000, 2_000_000, 2_000_000, VideoSegmentIssueCode.EndNotAfterStart)]
    [InlineData(0, 999_999, 500_000, VideoSegmentIssueCode.DurationTooShort)]
    [InlineData(0, 5_000_001, 1_000_000, VideoSegmentIssueCode.DurationTooLong)]
    [InlineData(7_000_000, 8_000_001, 7_500_000, VideoSegmentIssueCode.BeyondSourceDuration)]
    [InlineData(1_000_000, 4_000_000, 4_000_000, VideoSegmentIssueCode.CoverOutsideSegment)]
    [InlineData(1_000_000, 4_000_000, 999_999, VideoSegmentIssueCode.CoverOutsideSegment)]
    public void Validate_ReportsExpectedIssue(long start, long end, long cover, VideoSegmentIssueCode code)
    {
        var issue = Assert.Single(VideoSegmentRules.Validate(
            [new VideoSegmentSpec(start, end, cover)], 8_000_000));
        Assert.Equal(0, issue.SegmentIndex);
        Assert.Equal(code, issue.Code);
    }

    [Theory]
    [InlineData(8_000_000, 0, 0, 3_000_000, 1_500_000)]
    [InlineData(8_000_000, 3_000_000, 3_000_000, 6_000_000, 4_500_000)]
    [InlineData(8_000_000, 7_000_000, 5_000_000, 8_000_000, 6_500_000)]
    [InlineData(1_600_000, 0, 0, 1_600_000, 800_000)]
    public void CreateDefault_ClampsToDuration(long source, long requestedStart, long start, long end, long cover)
    {
        Assert.Equal(new VideoSegmentSpec(start, end, cover),
            VideoSegmentRules.CreateDefault(source, requestedStart));
    }

    [Fact]
    public void CreateDefault_ReturnsNullWhenShorterThanOneSecond()
    {
        Assert.Null(VideoSegmentRules.CreateDefault(999_999, 0));
    }
}
