using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentTimecodeTests
{
    [Theory]
    [InlineData("00:00.000", 0L)]
    [InlineData("00:01.500", 1_500_000L)]
    [InlineData("1.5", 1_500_000L)]
    [InlineData("90", 90_000_000L)]
    [InlineData("01:02:03.250", 3_723_250_000L)]
    [InlineData(" 00:03.500 ", 3_500_000L)]
    [InlineData("12.345678", 12_345_678L)]
    public void TryParseUs_AcceptsSupportedFormats(string text, long expected)
    {
        Assert.True(VideoSegmentTimecode.TryParseUs(text, out long us));
        Assert.Equal(expected, us);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1:99")]
    [InlineData("1:60:00")]
    [InlineData("1:2:3:4")]
    [InlineData("1:2.")]
    [InlineData("1..5")]
    [InlineData("12.3456789")]
    public void TryParseUs_RejectsInvalidInput(string? text)
    {
        Assert.False(VideoSegmentTimecode.TryParseUs(text, out _));
    }

    [Fact]
    public void Format_UsesMinutesOrHours()
    {
        Assert.Equal("00:00.000", VideoSegmentTimecode.Format(0));
        Assert.Equal("00:01.500", VideoSegmentTimecode.Format(1_500_000));
        Assert.Equal("01:02:03.250", VideoSegmentTimecode.Format(3_723_250_000));
        Assert.Equal("01:30.000", VideoSegmentTimecode.Format(90_000_000));
        Assert.Equal("01:30:00.000", VideoSegmentTimecode.Format(5_400_000_000));
    }

    [Fact]
    public void ParseUs_ThrowsFormatExceptionForGarbage()
    {
        Assert.Throws<FormatException>(() => VideoSegmentTimecode.ParseUs("not-a-time"));
    }
}
