using System.Linq;
using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentThumbnailSamplerTests
{
    private static readonly long[] Frames =
        [0, 1_000_000, 2_000_000, 3_000_000, 4_000_000, 5_000_000, 6_000_000, 7_000_000, 8_000_000, 9_000_000, 10_000_000];

    [Fact]
    public void SelectSampleFrameIndices_ReturnsEvenlySpacedFramesInsideRange()
    {
        int[] indices = VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            Frames, 1_500_000, 8_500_000, 4);

        Assert.Equal([2, 4, 6, 8], indices);
    }

    [Fact]
    public void SelectSampleFrameIndices_IncludesStartAndExcludesEnd()
    {
        int[] indices = VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            Frames, 1_000_000, 4_000_000, 12);

        Assert.Equal([1, 2, 3], indices);
    }

    [Fact]
    public void SelectSampleFrameIndices_ReturnsAllFramesWhenFewerThanRequested()
    {
        int[] indices = VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            Frames, 7_500_000, 10_000_000, 12);

        Assert.Equal([8, 9], indices);
    }

    [Fact]
    public void SelectSampleFrameIndices_SingleRequestPicksMiddleFrame()
    {
        int[] indices = VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            Frames, 1_500_000, 8_500_000, 1);

        Assert.Equal([5], indices);
    }

    [Fact]
    public void SelectSampleFrameIndices_DenseFrameSetKeepsTwelveDistinctInRangeFrames()
    {
        long[] frames = Enumerable.Range(0, 120).Select(i => i * 33333L).ToArray();
        int first = 0;
        while (frames[first] < 1_000_000) first++;
        int last = frames.Length - 1;
        while (frames[last] >= 4_000_000) last--;

        int[] indices = VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            frames, 1_000_000, 4_000_000, 12);

        Assert.Equal(12, indices.Length);
        Assert.Equal(first, indices[0]);
        Assert.Equal(last, indices[^1]);
        Assert.All(indices, i => Assert.InRange(frames[i], 1_000_000, 3_999_999));
        Assert.Equal(indices.Length, indices.Distinct().Count());
        Assert.Equal(indices.OrderBy(i => i), indices);
    }

    [Theory]
    [InlineData(1_500_000, 8_500_000, 0)]
    [InlineData(8_500_000, 8_500_000, 12)]
    [InlineData(9_000_000, 8_000_000, 12)]
    [InlineData(20_000_000, 30_000_000, 12)]
    public void SelectSampleFrameIndices_ReturnsEmptyForInvalidRangeOrNoFrames(
        long startUs, long endUs, int maxCount)
    {
        Assert.Empty(VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            Frames, startUs, endUs, maxCount));
    }

    [Fact]
    public void SelectSampleFrameIndices_ReturnsEmptyForNullOrEmptyInput()
    {
        Assert.Empty(VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            null, 0, 1_000_000, 12));
        Assert.Empty(VideoSegmentThumbnailSampler.SelectSampleFrameIndices(
            [], 0, 1_000_000, 12));
    }
}
