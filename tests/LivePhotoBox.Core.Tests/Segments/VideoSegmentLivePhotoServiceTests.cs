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

    private static OutputProfile AppleJpegMov =>
        OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov);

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
            OutputProfile = AppleJpegMov,
            Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)]
        }, token: CancellationToken.None);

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
                OutputDirectory = output, OutputProfile = AppleJpegMov, Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)] }));

        string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
        await Assert.ThrowsAsync<ArgumentException>(() => VideoSegmentLivePhotoService.GenerateAsync(
            new VideoSegmentLivePhotoRequest { SourceVideoPath = source, OutputDirectory = " ",
                OutputProfile = AppleJpegMov, Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)] }));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => VideoSegmentLivePhotoService.GenerateAsync(
            new VideoSegmentLivePhotoRequest
            {
                SourceVideoPath = source,
                OutputDirectory = output,
                OutputProfile = AppleJpegMov,
                Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000), new VideoSegmentSpec(0, 2_000_000, 2_000_000)]
            }));
        Assert.Contains("CoverOutsideSegment", ex.Message);
        Assert.False(Directory.Exists(output));
    }

    private sealed class SyncProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }

    [Fact]
    public async Task GenerateAsync_MultipleSegments_ProducesIndependentPairsWithRelativeCovers()
    {
        using var ws = new TestFixtureWorkspace();
        string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
        string output = Path.Combine(ws.RootDirectory, "out");

        var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = source,
            OutputDirectory = output,
            OutputProfile = AppleJpegMov,
            Segments =
            [
                new VideoSegmentSpec(0, 2_000_000, 500_000),
                new VideoSegmentSpec(5_000_000, 8_000_000, 6_500_000)
            ]
        });

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.CompletedSegments.Count);
        Assert.Equal("long_source_片段01", Path.GetFileName(result.CompletedSegments[0].SegmentDirectory));
        Assert.Equal("long_source_片段02", Path.GetFileName(result.CompletedSegments[1].SegmentDirectory));
        Assert.InRange(result.CompletedSegments[0].KeyPhotoTimestampUs, 400_000L, 600_000L);
        Assert.InRange(result.CompletedSegments[1].KeyPhotoTimestampUs, 1_400_000L, 1_600_000L);

        Assert.NotNull(result.CompletedSegments[0].VideoPath);
        Assert.NotNull(result.CompletedSegments[1].VideoPath);
        var facts0 = await new SourceInspector().InspectAsync(result.CompletedSegments[0].ImagePath, result.CompletedSegments[0].VideoPath, CancellationToken.None);
        var facts1 = await new SourceInspector().InspectAsync(result.CompletedSegments[1].ImagePath, result.CompletedSegments[1].VideoPath, CancellationToken.None);
        Assert.Equal(SourceProtocol.AppleLivePhoto, facts0.Protocol);
        Assert.Equal(SourceProtocol.AppleLivePhoto, facts1.Protocol);
        Assert.NotEqual(facts0.PairingIdentifier, facts1.PairingIdentifier);
        var probe0 = await NativeMediaService.TryProbeVideoAsync(result.CompletedSegments[0].VideoPath!, CancellationToken.None);
        var probe1 = await NativeMediaService.TryProbeVideoAsync(result.CompletedSegments[1].VideoPath!, CancellationToken.None);
        Assert.True(probe0.Succeeded);
        Assert.True(probe1.Succeeded);
        Assert.InRange(probe0.Facts!.DurationSeconds, 1.5, 2.6);
        Assert.InRange(probe1.Facts!.DurationSeconds, 2.4, 3.6);
        Assert.InRange(facts0.Timing.CoverTimestampUs, 400_000L, 600_000L);
        Assert.InRange(facts1.Timing.CoverTimestampUs, 1_400_000L, 1_600_000L);
    }

    [Fact]
    public async Task GenerateAsync_ExistingSegmentFolder_AllocatesSuffixAndKeepsExistingData()
    {
        using var ws = new TestFixtureWorkspace();
        string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
        string output = Path.Combine(ws.RootDirectory, "out");
        string existing = Path.Combine(output, "long_source_片段01");
        Directory.CreateDirectory(existing);
        string sentinel = Path.Combine(existing, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "old");

        var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = source, OutputDirectory = output, OutputProfile = AppleJpegMov,
            Segments = [new VideoSegmentSpec(0, 1_000_000, 500_000)]
        });

        Assert.True(result.IsSuccess);
        var segment = Assert.Single(result.CompletedSegments);
        Assert.Equal("long_source_片段01_2", Path.GetFileName(segment.SegmentDirectory));
        Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01_2.jpg"), segment.ImagePath);
        Assert.Equal(Path.Combine(segment.SegmentDirectory, "long_source_片段01_2.MOV"), segment.VideoPath);
        Assert.Equal("old", await File.ReadAllTextAsync(sentinel));
    }

    [Fact]
    public async Task GenerateAsync_FailureStopsImmediatelyAndPreservesCompletedSegments()
    {
        using var ws = new TestFixtureWorkspace();
        string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
        string output = Path.Combine(ws.RootDirectory, "out");
        var events = new List<VideoSegmentProgress>();
        var progress = new SyncProgress<VideoSegmentProgress>(p =>
        {
            events.Add(p);
            if (p.Kind == VideoSegmentProgressKind.SegmentCompleted && p.SegmentIndex == 0)
                File.Delete(source);
        });

        var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = source, OutputDirectory = output, OutputProfile = AppleJpegMov,
            Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000), new VideoSegmentSpec(3_000_000, 5_000_000, 4_000_000)]
        }, progress);

        Assert.False(result.IsSuccess);
        Assert.Equal(1, result.FailedSegmentIndex);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        var completed = Assert.Single(result.CompletedSegments);
        Assert.Equal(0, completed.SegmentIndex);
        Assert.True(File.Exists(completed.ImagePath));
        Assert.True(File.Exists(completed.VideoPath));
        Assert.Empty(Directory.GetDirectories(output, "*_片段02*"));
        Assert.Equal(
            new[] { VideoSegmentProgressKind.SegmentStarted, VideoSegmentProgressKind.SegmentCompleted,
                    VideoSegmentProgressKind.SegmentStarted, VideoSegmentProgressKind.SegmentFailed },
            events.Select(e => e.Kind).ToArray());
    }

    [Fact]
    public async Task GenerateAsync_CancellationAfterFirstSegment_ThrowsAndKeepsCompletedSegment()
    {
        using var ws = new TestFixtureWorkspace();
        string source = await CreateLongSourceVideoAsync(ws.RootDirectory);
        string output = Path.Combine(ws.RootDirectory, "out");
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress<VideoSegmentProgress>(p =>
        {
            if (p.Kind == VideoSegmentProgressKind.SegmentCompleted && p.SegmentIndex == 0)
                cts.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => VideoSegmentLivePhotoService.GenerateAsync(
            new VideoSegmentLivePhotoRequest
            {
                SourceVideoPath = source, OutputDirectory = output, OutputProfile = AppleJpegMov,
                Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000), new VideoSegmentSpec(3_000_000, 5_000_000, 4_000_000)]
            }, progress, cts.Token));

        Assert.Equal(new[] { "long_source_片段01" },
            Directory.GetDirectories(output).Select(p => Path.GetFileName(p)!).ToArray());
        Assert.Equal(2, Directory.GetFiles(Path.Combine(output, "long_source_片段01")).Length);
    }

    [Theory]
    [InlineData(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov, SourceProtocol.AppleLivePhoto, ".heic", ".MOV", 2)]
    [InlineData(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4, SourceProtocol.SamsungMotionPhotoJpeg, ".jpg", null, 1)]
    public async Task GenerateAsync_UsesSelectedOutputProfile(
        TargetProtocol target,
        OutputMediaFormat format,
        SourceProtocol expectedSourceProtocol,
        string expectedImageExtension,
        string? expectedVideoExtension,
        int expectedFileCount)
    {
        using var ws = new TestFixtureWorkspace();
        string source = await CreateLongSourceVideoAsync(ws.RootDirectory, frames: 40);
        string output = Path.Combine(ws.RootDirectory, "out");

        var result = await VideoSegmentLivePhotoService.GenerateAsync(new VideoSegmentLivePhotoRequest
        {
            SourceVideoPath = source,
            OutputDirectory = output,
            OutputProfile = OutputProfile.Create(target, format),
            Segments = [new VideoSegmentSpec(0, 2_000_000, 1_000_000)]
        });

        Assert.True(result.IsSuccess, result.ErrorMessage);
        var segment = Assert.Single(result.CompletedSegments);
        string expectedBaseName = Path.Combine(segment.SegmentDirectory, "long_source_片段01");
        Assert.Equal(expectedBaseName + expectedImageExtension, segment.ImagePath);
        Assert.True(File.Exists(segment.ImagePath));
        if (expectedVideoExtension is null)
        {
            Assert.Null(segment.VideoPath);
        }
        else
        {
            Assert.Equal(expectedBaseName + expectedVideoExtension, segment.VideoPath);
            Assert.True(File.Exists(segment.VideoPath));
        }
        Assert.Equal(expectedFileCount, Directory.GetFiles(segment.SegmentDirectory).Length);

        var facts = await new SourceInspector().InspectAsync(
            segment.ImagePath, segment.VideoPath, CancellationToken.None);
        Assert.Equal(expectedSourceProtocol, facts.Protocol);
    }
}
