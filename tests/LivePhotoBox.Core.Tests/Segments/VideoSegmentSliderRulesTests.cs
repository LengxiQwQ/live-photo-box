using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentSliderRulesTests
{
    [Theory]
    [InlineData(10_000_000, 0, 3_000_000, 0, 7_000_000)]
    [InlineData(10_000_000, 3_000_000, 3_000_000, 3_000_000, 7_000_000)]
    [InlineData(10_000_000, 7_000_000, 3_000_000, 7_000_000, 7_000_000)]
    [InlineData(10_000_000, -500_000, 1_000_000, 0, 9_000_000)]
    public void TryGetStartRange_ReturnsExpectedBounds(
        long sourceDurationUs,
        long previousEndUs,
        long durationUs,
        long expectedMinUs,
        long expectedMaxUs)
    {
        bool ok = VideoSegmentRules.TryGetStartRange(
            sourceDurationUs, previousEndUs, durationUs, out long minUs, out long maxUs);

        Assert.True(ok);
        Assert.Equal(expectedMinUs, minUs);
        Assert.Equal(expectedMaxUs, maxUs);
    }

    [Theory]
    [InlineData(0, 0, 3_000_000)]
    [InlineData(10_000_000, 0, 999_999)]
    [InlineData(10_000_000, 0, 5_000_001)]
    [InlineData(2_000_000, 0, 3_000_000)]
    [InlineData(10_000_000, 8_000_000, 3_000_000)]
    public void TryGetStartRange_ReturnsFalseWhenRangeIsUnavailable(
        long sourceDurationUs,
        long previousEndUs,
        long durationUs)
    {
        Assert.False(VideoSegmentRules.TryGetStartRange(
            sourceDurationUs, previousEndUs, durationUs, out _, out _));
    }

    [Fact]
    public void TryGetCoverRange_ReturnsHalfOpenBounds()
    {
        bool ok = VideoSegmentRules.TryGetCoverRange(1_000_000, 4_000_000, out long minUs, out long maxUs);

        Assert.True(ok);
        Assert.Equal(1_000_000, minUs);
        Assert.Equal(3_999_999, maxUs);
    }

    [Theory]
    [InlineData(-1, 1_000_000)]
    [InlineData(1_000_000, 1_000_000)]
    [InlineData(2_000_000, 1_000_000)]
    public void TryGetCoverRange_ReturnsFalseForInvalidSegment(long startUs, long endUs)
    {
        Assert.False(VideoSegmentRules.TryGetCoverRange(startUs, endUs, out _, out _));
    }

    [Theory]
    [InlineData(1_000_000, 4_000_000, 2_000_000, 3_000_000, 6_000_000, 4_000_000)]
    [InlineData(0, 3_000_000, 0, 1_000_000, 4_000_000, 1_000_000)]
    [InlineData(0, 3_500_000, 1_000_000, 2_000_000, 5_500_000, 3_000_000)]
    public void ShiftStart_PreservesDurationAndCoverOffset(
        long startUs,
        long endUs,
        long coverUs,
        long newStartUs,
        long expectedEndUs,
        long expectedCoverUs)
    {
        var shifted = VideoSegmentRules.ShiftStart(
            new VideoSegmentSpec(startUs, endUs, coverUs), newStartUs);

        Assert.Equal(newStartUs, shifted.StartUs);
        Assert.Equal(expectedEndUs, shifted.EndUs);
        Assert.Equal(expectedCoverUs, shifted.CoverUs);
    }

    [Fact]
    public void ShiftStart_ClampsInvalidCoverIntoShiftedSegment()
    {
        var shifted = VideoSegmentRules.ShiftStart(
            new VideoSegmentSpec(0, 3_000_000, 3_000_000), 1_000_000);

        Assert.Equal(1_000_000, shifted.StartUs);
        Assert.Equal(4_000_000, shifted.EndUs);
        Assert.Equal(3_999_999, shifted.CoverUs);
    }
}
