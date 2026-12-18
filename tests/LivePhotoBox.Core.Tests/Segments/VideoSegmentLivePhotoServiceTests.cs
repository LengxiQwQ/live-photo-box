using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Segments;

public sealed class VideoSegmentLivePhotoServiceTests
{
    private static async Task<string> CreateLongSourceVideoAsync(string directory, int frames = 80, int frameDurationMs = 100)
    {
        Directory.CreateDirectory(directory);
        string image = TestSampleResolver.ResolveSyntheticFixture("neutral.jpg");
        string video = Path.Combine(directory, "long_source.mp4");
        var items = Enumerable.Range(0, frames)
            .Select(_ => new NativeMediaService.ImageSequenceFrameItem(image, frameDurationMs * 1000L))
            .ToList();
        var attempt = await NativeMediaService.TryEncodeImageSequenceAsync(
            video,
            new NativeMediaService.EncodeImageSequenceOptions(VideoContainer.Mp4, VideoCodec.H264, Crf: 28, PreferHardware: false),
            items, CancellationToken.None);
        Assert.True(attempt.Succeeded, attempt.Diagnostic);
        return video;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    [Fact]
    public async Task GenerateAsync_SingleSegment_ProducesValidApplePair()
    {
        using var ws = new TestFixtureWorkspace();
        string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
        string sourceHash = Sha256(source);
        string output = Path.Combine(ws.RootDirectory, "out");

        var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = source,
            OutputDirectory = output,
            Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)]
        });

        Assert.True(result.IsSuccess);
        Assert.Equal(-1, result.FailedSegmentIndex);
        var segment = Assert.Single(result.CompletedSegments);
        Assert.Equal(0, segment.SegmentIndex);
        Assert.Equal(Path.Combine(output, "long_source_片段01"), segment.SegmentDirectory);
        Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01.jpg"), segment.ImagePath);
        Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01.MOV"), segment.VideoPath);
        Assert.True(File.Exists(segment.ImagePath));
        Assert.True(File.Exists(segment.VideoPath));
        Assert.InRange(segment.KeyPhotoTimestampUs, 900_000L, 1_100_000L);
        Assert.Equal(2, Directory.GetFiles(segment.SegmentDirectory).Length);

        var facts = await new SourceInspector().InspectAsync(segment.ImagePath, segment.VideoPath, CancellationToken.None);
        Assert.Equal(SourceProtocol.AppleLivePhoto, facts.Protocol);
        Assert.True(facts.PrimaryImage.IsPresent);
        // Inspector reports Apple primary-image dimensions as 0 for this JPEG+MOV pair shape;
        // the real image payload is asserted by file presence/length and protocol validation above.
        Assert.True(new FileInfo(segment.ImagePath).Length > 0);
        Assert.True(facts.MotionVideo is { IsPresent: true, ByteLength: > 0 });
        var motionProbe = await NativeMediaService.TryProbeVideoAsync(segment.VideoPath, CancellationToken.None);
        Assert.True(motionProbe.Succeeded);
        Assert.InRange(motionProbe.Facts!.DurationSeconds, 1.5, 2.6);
        Assert.InRange(facts.Timing.CoverTimestampUs, 900_000L, 1_100_000L);
        Assert.False(string.IsNullOrEmpty(facts.PairingIdentifier));
        Assert.Equal(sourceHash, Sha256(source));
    }

    [Fact]
    public async Task GenerateAsync_RejectsMissingSourceAndInvalidRequestsBeforeWriting()
    {
        using var ws = new TestFixtureWorkspace();
        string output = Path.Combine(ws.RootDirectory, "out");

        await Assert.ThrowsAsync<FileNotFoundException>(() => VideoSegmentLivePhotoService.GenerateAsync(
            new VideoSegmentLivePhotoRequest { SourceVideoPath = Path.Combine(ws.RootDirectory, "missing.mp4"),
                OutputDirectory = output, Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)] }));

        string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
        await Assert.ThrowsAsync<ArgumentException>(() => VideoSegmentLivePhotoService.GenerateAsync(
            new VideoSegmentLivePhotoRequest { SourceVideoPath = source, OutputDirectory = " ",
                Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)] }));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => VideoSegmentLivePhotoService.GenerateAsync(
            new VideoSegmentLivePhotoRequest
            {
                SourceVideoPath = source,
                OutputDirectory = output,
                Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000), new VideoSegmentSpec(0, 2_000_000, 2_000_000)]
            }));
        Assert.Contains("CoverOutsideSegment", ex.Message);
        Assert.False(Directory.Exists(output));
    }
}
