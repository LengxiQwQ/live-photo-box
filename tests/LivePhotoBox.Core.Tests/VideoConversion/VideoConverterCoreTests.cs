using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/VideoConverterTests.cs ====================

public sealed class VideoConverterTests
{
    private static void AssertCompleteRemuxProof(string source, VideoConversionResult result)
    {
        string hash(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        var proof=Assert.IsType<VideoCompleteRemuxEvidence>(result.ExecutionRecord.CompleteRemuxProof);
        Assert.Equal(2,proof.ProofVersion);
        Assert.Equal("OriginalCopyRemux",proof.ProofKind);
        Assert.Equal((ulong)new FileInfo(source).Length,proof.SourceLength);
        Assert.Equal(hash(source),proof.SourceSha256);
        Assert.Equal((ulong)new FileInfo(result.OutputArtifact!.Path).Length,proof.OutputLength);
        Assert.Equal(hash(result.OutputArtifact.Path),proof.OutputSha256);
        Assert.Equal(ConversionComponentOutcome.Preserved,result.ExecutionRecord.Truth.Timing);
        Assert.Equal(ConversionComponentOutcome.Preserved,result.ExecutionRecord.Truth.Orientation);
    }
    private static string ResolveSample(string fileName) => TestSampleResolver.ResolveSample(fileName);

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(VideoCodec.Hevc)]
    [InlineData(VideoCodec.H264)]
    public async Task CompatibleAudioAndCopyFlagsSurviveBackendDescription(VideoCodec targetCodec)
    {
        using var workspace = new MediaWorkspace();
        string source = ResolveSample("苹果双文件.MOV");
        string output = Path.Combine(workspace.RootDirectory, "compatible.mp4");
        var attempt = await NativeMediaService.TranscodeVideoAttemptAsync(source,
            output, VideoContainer.Mp4, targetCodec, 23,
            preservationPolicy: PreservationPolicy.BestEffort);
        Assert.True(attempt.Succeeded, attempt.FailureException?.Message);
        Assert.NotNull(attempt.OutputEvidence);
        Assert.True(attempt.Diagnostics.AudioTranscodedToAac, attempt.Diagnostics.HardwareFallbackReason);
        Assert.StartsWith("compat:", attempt.Diagnostics.HardwareFallbackReason);
        Assert.Contains("pcm_aac=1;copied=0", attempt.Diagnostics.HardwareFallbackReason);
        Assert.False(attempt.Diagnostics.StreamCopied);
        await AudioOutputAssertions.AssertPcmToAacAsync(source, output);
    }

    [Theory]
    [InlineData("vivo双文件.mp4")]
    [InlineData("苹果双文件.MOV")]
    [Trait("Category", "RealSamples")]
    public async Task P7R4_NativeTranscode_ExistingSourceWriterRejectsBeforeOutput(string filename)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, filename);
        File.Copy(ResolveSample(filename), source);
        string output = Path.Combine(workspace.RootDirectory, "must-not-exist.mp4");
        using var writer = new FileStream(source, FileMode.Open, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        var attempt = await NativeMediaService.TranscodeVideoAttemptAsync(source, output,
            VideoContainer.Mp4, VideoCodec.H264, 23);
        Assert.Equal(NativeResult.InvalidArgument, attempt.ResultCode);
        Assert.False(attempt.Succeeded);
        Assert.Null(attempt.OutputEvidence);
        Assert.Contains("pinned read-only", attempt.LastError, StringComparison.Ordinal);
        Assert.False(attempt.Diagnostics.OutputCandidateObserved);
        Assert.False(attempt.Diagnostics.HardwareFallbackOccurred);
        Assert.False(File.Exists(output));
        Assert.Equal(new[] { source }, Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P7R4_VivoVfrH264Reencode_RetainsMfOwnerAndValidTiming()
    {
        using var workspace = new MediaWorkspace();
        string source = ResolveSample("vivo双文件.mp4");
        var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact { Path = source, Kind = MediaArtifactKind.MotionVideo,
                VideoContainer = VideoContainer.Mp4, VideoCodec = VideoCodec.H264, ByteLength = new FileInfo(source).Length },
            TargetContainer = VideoContainer.Mp4, TargetCodec = VideoCodec.H264, TargetDirectory = workspace.RootDirectory
        });
        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.Equal("WindowsMediaFoundation", result.ExecutionRecord.Truth.BackendName);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.VideoTranscodeSdr, result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal(VideoCodec.H264, (await new VideoConverter().ProbeAsync(result.OutputArtifact.Path)).Codec);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P7R4_MixedDepthConcurrentHevcRequests_KeepIndependentProfiles()
    {
        using var eightWorkspace = new MediaWorkspace();
        using var tenWorkspace = new MediaWorkspace();
        using var secondEightWorkspace = new MediaWorkspace();
        async Task Check(string path, VideoContainer container, string target, ConversionCapability capability)
        {
            var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
            {
                SourceArtifact = new MediaArtifact { Path = path, Kind = MediaArtifactKind.MotionVideo,
                    VideoContainer = container, VideoCodec = VideoCodec.Hevc, ByteLength = new FileInfo(path).Length },
                TargetContainer = VideoContainer.Mp4, TargetCodec = VideoCodec.Hevc, TargetDirectory = target,
                PreservationPolicy = PreservationPolicy.Strict
            });
            Assert.True(result.Success, $"[{Path.GetFileName(path)}|{container}|{capability}] {result.ErrorMessage}");
            Assert.NotNull(result.OutputArtifact);
            Assert.Equal("minimal-libav", result.ExecutionRecord.Truth.BackendName);
            Assert.Equal(capability, result.ExecutionRecord.Truth.ActualCapability);
            Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
            Assert.Contains(capability == ConversionCapability.VideoTranscodeHdr10Bit ? "lumaDepth=10;chromaDepth=10" : "lumaDepth=8;chromaDepth=8",
                result.ExecutionRecord.Truth.OutputProfile, StringComparison.Ordinal);
        }
        string apple = ResolveSample("苹果双文件.MOV");
        await Task.WhenAll(Check(apple, VideoContainer.Mov, eightWorkspace.RootDirectory, ConversionCapability.VideoTranscodeSdr),
            Check(ResolveHuaweiDerivedVideo(), VideoContainer.Mp4, tenWorkspace.RootDirectory, ConversionCapability.VideoTranscodeHdr10Bit),
            Check(apple, VideoContainer.Mov, secondEightWorkspace.RootDirectory, ConversionCapability.VideoTranscodeSdr));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Probe_AppleMov_ExtractsVideoFacts()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        var converter = new VideoConverter();
        var facts = await converter.ProbeAsync(sample);

        Assert.NotNull(facts);
        Assert.True(facts.IsPresent);
        Assert.Equal(VideoContainer.Mov, facts.Container);
        Assert.Equal(VideoCodec.Hevc, facts.Codec);
        Assert.True(facts.Width > 0);
        Assert.True(facts.Height > 0);
        Assert.True(facts.DurationSeconds > 0);
        Assert.True(facts.Fps > 0);
        Assert.True(facts.HasAudio);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Probe_VivoMp4_ExtractsVideoFacts()
    {
        string sample = ResolveSample("vivo双文件.mp4");
        var converter = new VideoConverter();
        var facts = await converter.ProbeAsync(sample);

        Assert.NotNull(facts);
        Assert.True(facts.IsPresent);
        Assert.Equal(VideoContainer.Mp4, facts.Container);
        Assert.Equal(VideoCodec.H264, facts.Codec);
        Assert.True(facts.Width > 0);
        Assert.True(facts.Height > 0);
        Assert.True(facts.DurationSeconds > 0);
        Assert.True(facts.Fps > 0);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_MovToMp4_CopyRequest_ProjectsRemuxTruth()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.MotionVideo,
            MimeType = "video/quicktime",
            VideoContainer = VideoContainer.Mov,
            VideoCodec = VideoCodec.Hevc,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new VideoConverter();
        var result = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.Copy,
            TargetDirectory = workspace.RootDirectory,
            // Explicit Strict: BestEffort default (d1ebad7f) transcodes Apple MOV lpcm audio to AAC -> PartiallyPreserved.
            PreservationPolicy = PreservationPolicy.Strict
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(ConversionOperationKind.ContainerRemux, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.Truth.PreservationOutcome);
        AssertCompleteRemuxProof(sample, result);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.True(result.ExecutionRecord.RemuxUsed);
        Assert.Equal(VideoBackend.ProjectIsoBmffRemux, result.ExecutionRecord.Backend);
        Assert.Contains("HEVC;", result.ExecutionRecord.Truth.InputProfile, StringComparison.Ordinal);
        Assert.Equal(result.ExecutionRecord.Truth.InputProfile, result.ExecutionRecord.Truth.OutputProfile);
        Assert.Equal(ConversionCapability.VideoRemux, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionCapability.VideoRemux, result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal("ProjectIsoBmffRemux", result.ExecutionRecord.Truth.BackendName);
        Assert.Equal(ConversionOperationKind.ContainerRemux, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(VideoHardwareMode.NotApplicable, result.ExecutionRecord.HardwareMode);
        Assert.False(result.ExecutionRecord.HardwareFallbackOccurred);
        Assert.Equal(VideoContainer.Mov, result.ExecutionRecord.InputContainer);
        Assert.Equal(VideoContainer.Mp4, result.ExecutionRecord.OutputContainer);
        Assert.Equal(VideoCodec.Hevc, result.ExecutionRecord.OutputCodec);
        Assert.True(result.ExecutionRecord.AudioPreserved);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_AppleMovToMov_CopyRequest_ReportsByteIdenticalPassthrough()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/quicktime",
                VideoContainer = VideoContainer.Mov,
                VideoCodec = VideoCodec.Hevc,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = VideoContainer.Mov,
            TargetCodec = VideoCodec.Copy,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.Equal(await File.ReadAllBytesAsync(sample), await File.ReadAllBytesAsync(result.OutputArtifact.Path));
        Assert.Equal(ConversionOperationKind.ContainerRemux, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.Passthrough, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.True(result.ExecutionRecord.RemuxUsed);
        Assert.Equal(VideoBackend.ProjectIsoBmffRemux, result.ExecutionRecord.Backend);
        Assert.Equal("ProjectIsoBmffStreamRemux", result.ExecutionRecord.SelectedEncoder);
        Assert.Equal(ConversionCapability.VideoRemux, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionCapability.VideoRemux, result.ExecutionRecord.Truth.ActualCapability);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_VivoMp4ToMp4_CopyRequest_ReportsNonIdenticalContainerRemux()
    {
        string sample = ResolveSample("vivo双文件.mp4");
        using var workspace = new MediaWorkspace();

        var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.H264,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.Copy,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        byte[] sourceBytes = await File.ReadAllBytesAsync(sample);
        byte[] outputBytes = await File.ReadAllBytesAsync(result.OutputArtifact.Path);
        Assert.False(sourceBytes.AsSpan().SequenceEqual(outputBytes));
        Assert.Equal(ConversionOperationKind.ContainerRemux, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.ContainerRemux, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.Truth.PreservationOutcome);
        AssertCompleteRemuxProof(sample, result);
        Assert.True(result.ExecutionRecord.RemuxUsed);
        Assert.Equal(VideoBackend.ProjectIsoBmffRemux, result.ExecutionRecord.Backend);
        Assert.Equal("ProjectIsoBmffStreamRemux", result.ExecutionRecord.SelectedEncoder);
        Assert.Equal(ConversionCapability.VideoRemux, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionCapability.VideoRemux, result.ExecutionRecord.Truth.ActualCapability);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_Mp4ToMov_PrioritizesStreamRemux()
    {
        string sample = ResolveSample("vivo双文件.mp4");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.MotionVideo,
            MimeType = "video/mp4",
            VideoContainer = VideoContainer.Mp4,
            VideoCodec = VideoCodec.H264,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new VideoConverter();
        var result = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = VideoContainer.Mov,
            TargetCodec = VideoCodec.Copy,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(ConversionOperationKind.ContainerRemux, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.True(result.ExecutionRecord.RemuxUsed);
        Assert.Equal(VideoContainer.Mp4, result.ExecutionRecord.InputContainer);
        Assert.Equal(VideoContainer.Mov, result.ExecutionRecord.OutputContainer);
        Assert.Equal(VideoCodec.H264, result.ExecutionRecord.OutputCodec);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_AppleHevcToH264_ProjectsSoftwareForcedSdrTruth()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.MotionVideo,
            MimeType = "video/quicktime",
            VideoContainer = VideoContainer.Mov,
            VideoCodec = VideoCodec.Hevc,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new VideoConverter();
        var result = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.False(result.ExecutionRecord.RemuxUsed);
        Assert.Null(result.ExecutionRecord.CompleteRemuxProof);
        Assert.NotEqual(PreservationOutcome.Preserved, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.Equal(VideoBackend.MinimalLibav, result.ExecutionRecord.Backend);
        Assert.Equal(VideoHardwareMode.SoftwareForced, result.ExecutionRecord.HardwareMode);
        Assert.False(result.ExecutionRecord.HardwareFallbackOccurred);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.VideoTranscodeSdr, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionCapability.VideoTranscodeSdr, result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal("minimal-libav", result.ExecutionRecord.Truth.BackendName);
        Assert.Equal("SoftwareForced", result.ExecutionRecord.Truth.HardwareMode);
        Assert.Contains("HEVC;", result.ExecutionRecord.Truth.InputProfile, StringComparison.Ordinal);
        Assert.Contains("H.264;", result.ExecutionRecord.Truth.OutputProfile, StringComparison.Ordinal);
        Assert.Contains("CICP=12/1/6;range=full", result.ExecutionRecord.Truth.InputProfile, StringComparison.Ordinal);
        Assert.Contains("CICP=12/1/6;range=full", result.ExecutionRecord.Truth.OutputProfile, StringComparison.Ordinal);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.Contains("no fallback", result.ExecutionRecord.HardwareFallbackReason,
            StringComparison.Ordinal);
        Assert.Equal(VideoCodec.H264, result.ExecutionRecord.OutputCodec);
        Assert.Equal(VideoContainer.Mp4, result.ExecutionRecord.OutputContainer);

        // Product structural re-probe; independent decode validation runs separately.
        var reProbed = await converter.ProbeAsync(result.OutputArtifact.Path);
        Assert.Equal(VideoContainer.Mp4, reProbed.Container);
        Assert.Equal(VideoCodec.H264, reProbed.Codec);
        Assert.True(reProbed.DurationSeconds > 0);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_HevcToH264Mov_PublishesRealTranscode()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();
        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.MotionVideo,
            MimeType = "video/quicktime",
            VideoContainer = VideoContainer.Mov,
            VideoCodec = VideoCodec.Hevc,
            ByteLength = new FileInfo(sample).Length
        };
        var converter = new VideoConverter();
        var result = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = VideoContainer.Mov,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.False(result.ExecutionRecord.RemuxUsed);
        Assert.Null(result.ExecutionRecord.CompleteRemuxProof);
        Assert.NotEqual(PreservationOutcome.Preserved, result.ExecutionRecord.Truth.PreservationOutcome);
        var facts = await converter.ProbeAsync(result.OutputArtifact.Path);
        Assert.Equal(VideoContainer.Mov, facts.Container);
        Assert.Equal(VideoCodec.H264, facts.Codec);
        Assert.True(facts.DurationSeconds > 0);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_VivoH264ToHevc_ProjectsSoftwareForcedSdrTruth()
    {
        string sample = ResolveSample("vivo双文件.mp4");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.MotionVideo,
            MimeType = "video/mp4",
            VideoContainer = VideoContainer.Mp4,
            VideoCodec = VideoCodec.H264,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new VideoConverter();
        var result = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.Hevc,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.False(result.ExecutionRecord.RemuxUsed);
        Assert.Null(result.ExecutionRecord.CompleteRemuxProof);
        Assert.NotEqual(PreservationOutcome.Preserved, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.VideoTranscodeSdr, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal("minimal-libav", result.ExecutionRecord.Truth.BackendName);
        Assert.Equal("SoftwareForced", result.ExecutionRecord.Truth.HardwareMode);
        Assert.Contains("H.264;", result.ExecutionRecord.Truth.InputProfile, StringComparison.Ordinal);
        Assert.Contains("HEVC;", result.ExecutionRecord.Truth.OutputProfile, StringComparison.Ordinal);
        Assert.Contains("CICP=5/6/6;range=full", result.ExecutionRecord.Truth.InputProfile, StringComparison.Ordinal);
        Assert.Contains("CICP=5/6/6;range=full", result.ExecutionRecord.Truth.OutputProfile, StringComparison.Ordinal);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.Equal(VideoCodec.Hevc, result.ExecutionRecord.OutputCodec);
        Assert.Equal(VideoContainer.Mp4, result.ExecutionRecord.OutputContainer);

        // Product structural re-probe; independent decode validation runs separately.
        var reProbed = await converter.ProbeAsync(result.OutputArtifact.Path);
        Assert.Equal(VideoContainer.Mp4, reProbed.Container);
        Assert.Equal(VideoCodec.Hevc, reProbed.Codec);
        Assert.True(reProbed.DurationSeconds > 0);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_TargetFps_ReturnsExplicitUnsupportedWithoutOutput()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.MotionVideo,
            MimeType = "video/quicktime",
            VideoContainer = VideoContainer.Mov,
            VideoCodec = VideoCodec.Hevc,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new VideoConverter();
        var result = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.Copy,
            TargetDirectory = workspace.RootDirectory,
            TargetFps = 60
        });

        Assert.False(result.Success);
        Assert.Contains("TargetFps", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ConversionOperationKind.Unsupported, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionFailureStage.InvalidRequest, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionCapability.Unknown, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(PreservationOutcome.Unsupported, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_TrustedFactsMismatchDoesNotSelectAnSdrOwner()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();
        VideoConversionResult result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/quicktime",
                VideoContainer = VideoContainer.Mov,
                VideoCodec = VideoCodec.Hevc,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory,
            TrustedSourceFacts = new VideoConversionSourceFacts
            {
                Container = VideoContainer.Mov,
                Codec = VideoCodec.H264
            }
        });

        Assert.False(result.Success);
        Assert.Equal(ConversionFailureCategory.TrustedFactsMismatch, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionFailureStage.TrustedFactsMismatch, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionCapability.Unknown, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal("Unknown", result.ExecutionRecord.Truth.InputProfile);
        Assert.Equal("Unknown", result.ExecutionRecord.Truth.OutputProfile);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Fact]
    public async Task P5R5_Convert_SourceProbeFailureDoesNotSelectAnSdrOwner()
    {
        using var workspace = new MediaWorkspace();
        string missingSource = Path.Combine(workspace.RootDirectory, "missing-source.mp4");
        VideoConversionResult result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = missingSource,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.Hevc,
                ByteLength = 1
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.False(result.Success);
        Assert.Equal(ConversionFailureCategory.SourceInspection, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionCapability.Unknown, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_HuaweiMain10ToHevc_ReportsMinimalLibavAndHdrCapability()
    {
        string sample = ResolveHuaweiDerivedVideo();
        using var workspace = new MediaWorkspace();
        var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.Hevc,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.Hevc,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.Strict
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.Equal(VideoBackend.MinimalLibav, result.ExecutionRecord.Backend);
        Assert.Equal(VideoHardwareMode.SoftwareForced, result.ExecutionRecord.HardwareMode);
        Assert.StartsWith("minimal-libav/P7-R4-HEVC-v2/", result.ExecutionRecord.SelectedEncoder, StringComparison.Ordinal);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.VideoTranscodeHdr10Bit, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionCapability.VideoTranscodeHdr10Bit, result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal("minimal-libav", result.ExecutionRecord.Truth.BackendName);
        Assert.Equal("9.0.1", result.ExecutionRecord.Truth.BackendVersion);
        Assert.Contains("HEVC;", result.ExecutionRecord.Truth.InputProfile, StringComparison.Ordinal);
        Assert.Contains("HEVC;", result.ExecutionRecord.Truth.OutputProfile, StringComparison.Ordinal);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_Convert_HuaweiDynamicHdrToH264_RejectsWithoutDegradationOrRetry()
    {
        string sample = ResolveHuaweiDerivedVideo();
        using var workspace = new MediaWorkspace();
        var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.Hevc,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.Strict
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
        Assert.Equal(VideoBackend.MinimalLibav, result.ExecutionRecord.Backend);
        Assert.Equal(VideoHardwareMode.SoftwareForced, result.ExecutionRecord.HardwareMode);
        Assert.Equal(ConversionOperationKind.Unsupported, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionFailureStage.PolicyRejection, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionCapability.VideoTranscodeHdr10Bit, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal("minimal-libav", result.ExecutionRecord.Truth.BackendName);
        Assert.Equal("9.0.1", result.ExecutionRecord.Truth.BackendVersion);
        Assert.Equal(PreservationOutcome.Unsupported, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.Contains("HEVC;", result.ExecutionRecord.Truth.InputProfile, StringComparison.Ordinal);
        Assert.Equal("Unknown", result.ExecutionRecord.Truth.OutputProfile);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.Equal(ConversionCapability.Unknown, result.ExecutionRecord.Truth.ActualCapability);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_NativeAttempt_DynamicHdrRefusalRetainsFailureAndNoOwnedOutput()
    {
        string sample = ResolveHuaweiDerivedVideo();
        using var workspace = new MediaWorkspace();
        string outputPath = Path.Combine(workspace.RootDirectory, "huawei-h264.mp4");

        NativeMediaService.NativeVideoTranscodeAttempt attempt = await NativeMediaService.TranscodeVideoAttemptAsync(
            sample,
            outputPath,
            VideoContainer.Mp4,
            VideoCodec.H264,
            23);

        Assert.Equal(NativeResult.InvalidArgument, attempt.ResultCode);
        Assert.False(attempt.Succeeded);
        Assert.NotNull(attempt.FailureException);
        Assert.Null(attempt.OutputEvidence);
        Assert.False(string.IsNullOrWhiteSpace(attempt.LastError));
        Assert.Equal(VideoBackend.MinimalLibav, attempt.Diagnostics.Backend);
        Assert.Equal(VideoHardwareMode.SoftwareForced, attempt.Diagnostics.HardwareMode);
        Assert.Equal("9.0.1", attempt.Diagnostics.BackendVersion);
        Assert.False(attempt.Diagnostics.OutputCandidateObserved);
        Assert.Contains("HEVC;", attempt.Diagnostics.InputProfile, StringComparison.Ordinal);
        Assert.Equal("Unknown", attempt.Diagnostics.OutputProfile);
        Assert.False(attempt.Diagnostics.HardwareFallbackOccurred);
        Assert.False(File.Exists(outputPath));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P7R4_NativeAttempt_InvalidSidecarCrfRetainsFailureAndNoArtifact()
    {
        using var workspace = new MediaWorkspace();
        string outputPath = Path.Combine(workspace.RootDirectory, "invalid-crf.mp4");
        var attempt = await NativeMediaService.TranscodeVideoAttemptAsync(
            ResolveHuaweiDerivedVideo(), outputPath, VideoContainer.Mp4, VideoCodec.H264, 52);
        Assert.Equal(NativeResult.InvalidArgument, attempt.ResultCode);
        Assert.False(attempt.Succeeded);
        Assert.NotNull(attempt.FailureException);
        Assert.False(string.IsNullOrWhiteSpace(attempt.LastError));
        Assert.False(attempt.Diagnostics.HardwareFallbackOccurred);
        Assert.Null(attempt.OutputEvidence);
        Assert.False(File.Exists(outputPath));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FRZ04_HuaweiMate80DynamicHdrToH264_BestEffortDegradesToSdrAndPreservesTimestampsWithoutCuvv(bool preferHardware)
    {
        string sample = ResolveHuaweiDerivedVideo();
        byte[] sourceBytes = await File.ReadAllBytesAsync(sample);
        ulong sourceMvhdCreated = ReadMvhdCreationTime(sourceBytes);
        Assert.NotEqual(0ul, sourceMvhdCreated);

        using var workspace = new TestFixtureWorkspace();
        var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.Hevc,
                ByteLength = sourceBytes.Length
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.BestEffort,
            PreferHardwareAcceleration = preferHardware
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        string outputPath = result.OutputArtifact.Path;
        Assert.True(File.Exists(outputPath));
        Assert.Equal(PreservationOutcome.DegradedToSdr, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.Equal(ConversionComponentOutcome.Degraded, result.ExecutionRecord.Truth.HdrGainMap);

        VideoFacts outputFacts = await new VideoConverter().ProbeAsync(outputPath);
        Assert.Equal(VideoContainer.Mp4, outputFacts.Container);
        Assert.Equal(VideoCodec.H264, outputFacts.Codec);

        byte[] outputBytes = await File.ReadAllBytesAsync(outputPath);
        Assert.Equal(sourceMvhdCreated, ReadMvhdCreationTime(outputBytes));
        Assert.Equal(-1, outputBytes.AsSpan().IndexOf("cuvv"u8));
        Assert.Equal(-1, outputBytes.AsSpan().IndexOf("mdcv"u8));
        Assert.Equal(-1, outputBytes.AsSpan().IndexOf("clli"u8));
    }

    private static ulong ReadMvhdCreationTime(byte[] mp4)
    {
        int mvhd = mp4.AsSpan().IndexOf("mvhd"u8);
        Assert.True(mvhd >= 4 && mvhd + 16 <= mp4.Length);
        return mp4[mvhd + 4] == 1
            ? System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(mp4.AsSpan(mvhd + 8, 8))
            : System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(mp4.AsSpan(mvhd + 8, 4));
    }

    private static readonly Lazy<string> s_huaweiDerivedVideoPath = new(MaterializeHuaweiDerivedVideo, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);

    private static string ResolveHuaweiDerivedVideo() => s_huaweiDerivedVideoPath.Value;

    private static string MaterializeHuaweiDerivedVideo()
    {
        const long expectedLength = 6_519_404;
        const string expectedSha256 = "664EF6DBA25D7B04228C79B874A0EDA742B1211E17EE770D0E82E765BD454CE6";
        string cacheDir = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "derived-real-samples");
        Directory.CreateDirectory(cacheDir);
        string path = Path.Combine(cacheDir, "huawei-mate80-motion.mp4");

        if (!File.Exists(path) || new FileInfo(path).Length != expectedLength)
        {
            string huaweiSample = TestSampleResolver.ResolveSample("华为-Mate80.jpg");
            byte[] all = File.ReadAllBytes(huaweiSample);
            if (all.Length < 60 + expectedLength)
                throw new InvalidDataException("Huawei Mate80 sample is shorter than expected.");
            string footer = System.Text.Encoding.ASCII.GetString(all, all.Length - 60, 60);
            string liveTag = footer.Substring(40, 20).Trim();
            if (!liveTag.StartsWith("LIVE_", StringComparison.Ordinal) ||
                !long.TryParse(liveTag.AsSpan(5), out long declaredPlus20) ||
                declaredPlus20 - 20 != expectedLength)
            {
                throw new InvalidDataException($"Unexpected Huawei Mate80 live footer '{liveTag}'.");
            }

            byte[] motion = all.AsSpan(all.Length - 60 - (int)expectedLength, (int)expectedLength).ToArray();
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, motion);
            try { File.Move(temp, path, overwrite: true); }
            catch (IOException) { try { File.Delete(temp); } catch { } }
        }

        if (new FileInfo(path).Length != expectedLength)
        {
            throw new InvalidDataException("The Huawei motion-video sample has an unexpected byte length.");
        }
        using var stream = File.OpenRead(path);
        string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        if (!string.Equals(sha256, expectedSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The Huawei motion-video sample identity does not match the frozen canonical extraction.");
        }
        return path;
    }

    [Fact]
    public void ProtocolMediaRequirements_MapsMergeMatricesCorrectly()
    {
        // Google V1 (1): JPG+MP4 (0), JPG+MOV (1)
        var g1Mp4 = ProtocolMediaRequirements.GetMergeRequirement(1, 0);
        Assert.Equal(ImageContainer.Jpeg, g1Mp4.ImageContainer);
        Assert.Equal(VideoContainer.Mp4, g1Mp4.VideoContainer);

        var g1Mov = ProtocolMediaRequirements.GetMergeRequirement(1, 1);
        Assert.Equal(ImageContainer.Jpeg, g1Mov.ImageContainer);
        Assert.Equal(VideoContainer.Mov, g1Mov.VideoContainer);

        // Google V2 (2): HEIC+MOV (3)
        var g2Heic = ProtocolMediaRequirements.GetMergeRequirement(2, 3);
        Assert.Equal(ImageContainer.Heic, g2Heic.ImageContainer);
        Assert.Equal(VideoContainer.Mov, g2Heic.VideoContainer);

        // Huawei (6): HEIC+MP4(H265) (4)
        var hwH265 = ProtocolMediaRequirements.GetMergeRequirement(6, 4);
        Assert.Equal(ImageContainer.Heic, hwH265.ImageContainer);
        Assert.Equal(VideoContainer.Mp4, hwH265.VideoContainer);
        Assert.Equal(VideoCodec.Hevc, hwH265.VideoCodec);
    }

    [Fact]
    public void ProtocolMediaRequirements_MapsSplitMatricesCorrectly()
    {
        var keep = ProtocolMediaRequirements.GetSplitRequirement(0, 0);
        Assert.Equal(ImageContainer.Unknown, keep.ImageContainer);

        var noneJpgMov = ProtocolMediaRequirements.GetSplitRequirement(0, 1);
        Assert.Equal(ImageContainer.Jpeg, noneJpgMov.ImageContainer);
        Assert.Equal(VideoContainer.Mov, noneJpgMov.VideoContainer);
        Assert.Equal(VideoCodec.Hevc, noneJpgMov.VideoCodec);

        var noneJpgMp4 = ProtocolMediaRequirements.GetSplitRequirement(0, 3);
        Assert.Equal(ImageContainer.Jpeg, noneJpgMp4.ImageContainer);
        Assert.Equal(VideoContainer.Mp4, noneJpgMp4.VideoContainer);
        Assert.Equal(VideoCodec.H264, noneJpgMp4.VideoCodec);

        // d1ebad7f / 2a71d8f1 (OutputProfile.cs:48-49, 101-103): Apple/Vivo split targets use
        // VideoCodec.Copy (and RequireAllIntra for Apple) via OutputProfile.MediaRequirement.
        var appleJpgMov = ProtocolMediaRequirements.GetSplitRequirement(1, 1);
        Assert.Equal(ImageContainer.Jpeg, appleJpgMov.ImageContainer);
        Assert.Equal(VideoContainer.Mov, appleJpgMov.VideoContainer);
        Assert.Equal(VideoCodec.Copy, appleJpgMov.VideoCodec);
        Assert.True(appleJpgMov.RequireAllIntra);

        var appleHeicMov = ProtocolMediaRequirements.GetSplitRequirement(1, 2);
        Assert.Equal(ImageContainer.Heic, appleHeicMov.ImageContainer);
        Assert.Equal(VideoContainer.Mov, appleHeicMov.VideoContainer);
        Assert.Equal(VideoCodec.Copy, appleHeicMov.VideoCodec);
        Assert.True(appleHeicMov.RequireAllIntra);

        var vivoJpgMp4 = ProtocolMediaRequirements.GetSplitRequirement(2, 3);
        Assert.Equal(ImageContainer.Jpeg, vivoJpgMp4.ImageContainer);
        Assert.Equal(VideoContainer.Mp4, vivoJpgMp4.VideoContainer);
        Assert.Equal(VideoCodec.Copy, vivoJpgMp4.VideoCodec);
    }

    [Theory]
    [InlineData(1, 0)] // Apple + Keep -> Invalid
    [InlineData(1, 3)] // Apple + JPG+MP4 -> Invalid
    [InlineData(2, 0)] // vivo + Keep -> Invalid
    [InlineData(2, 1)] // vivo + JPG+MOV -> Invalid
    [InlineData(2, 2)] // vivo + HEIC+MOV -> Invalid
    [InlineData(99, 1)] // Unknown protocol -> Invalid
    [InlineData(1, 99)] // Unknown format -> Invalid
    public void ProtocolMediaRequirements_InvalidSplitCombinations_ThrowsArgumentException(int protocol, int format)
    {
        Assert.Throws<ArgumentException>(() =>
            ProtocolMediaRequirements.GetSplitRequirement(protocol, format));
    }

    [Fact]
    public async Task Probe_NonExistentFile_ThrowsFileNotFoundException()
    {
        var converter = new VideoConverter();
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            converter.ProbeAsync(@"C:\non_existent_video_path_xyz123.mp4"));
    }

    [Fact]
    public async Task Probe_IncompleteIsoBmff_ThrowsInsteadOfReturningGuessedFacts()
    {
        using var workspace = new TestFixtureWorkspace();
        string inputPath = workspace.AllocateFilePath("incomplete_video", ".mp4");
        await File.WriteAllBytesAsync(inputPath, [
            0x00, 0x00, 0x00, 0x10, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
            (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0x00, 0x00, 0x00, 0x00
        ]);

        var converter = new VideoConverter();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => converter.ProbeAsync(inputPath));

        Assert.Contains("moov/mdat", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Convert_SourceProbeFailure_DoesNotGuessFromArtifact()
    {
        using var workspace = new MediaWorkspace();
        var converter = new VideoConverter();
        var result = await converter.ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = @"C:\non_existent_video_path_xyz123.mp4",
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mov,
                VideoCodec = VideoCodec.Hevc
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.False(result.Success);
        Assert.Contains("Source video probe failed", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(VideoContainer.Unknown, result.ExecutionRecord.InputContainer);
        Assert.Equal(VideoCodec.Unknown, result.ExecutionRecord.InputCodec);
    }

    [Theory]
    [InlineData("av01", "AV1")]
    [InlineData("vp09", "VP9")]
    [InlineData("mp4v", "MPEG-4")]
    public async Task Convert_UnsupportedCodecMp4_ClassifiesAsUnsupportedNotSourceInspection(string fourcc, string label)
    {
        using var workspace = new TestFixtureWorkspace();
        byte[] bytes = (byte[])P9TargetTestInputs.Video.Clone();
        int stsd = bytes.AsSpan().IndexOf("stsd"u8);
        Assert.True(stsd >= 4);
        int avc1Rel = bytes.AsSpan(stsd).IndexOf("avc1"u8);
        Assert.True(avc1Rel > 0);
        System.Text.Encoding.ASCII.GetBytes(fourcc).CopyTo(bytes, stsd + avc1Rel);
        string inputPath = Path.Combine(workspace.RootDirectory, $"sample-{fourcc}.mp4");
        await File.WriteAllBytesAsync(inputPath, bytes);

        var result = await new VideoConverter().ConvertAsync(new VideoConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = inputPath,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mp4,
                VideoCodec = VideoCodec.Unknown,
                ByteLength = bytes.Length
            },
            TargetContainer = VideoContainer.Mp4,
            TargetCodec = VideoCodec.H264,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.False(result.Success);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionFailureStage.PolicyRejection, result.ExecutionRecord.Truth.FailureStage);
        Assert.Contains("Unsupported:", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains(label, result.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_WhenCancelled_ThrowsOperationCanceledException()
    {
        string sample = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.MotionVideo,
            MimeType = "video/quicktime",
            VideoContainer = VideoContainer.Mov,
            VideoCodec = VideoCodec.Hevc,
            ByteLength = new FileInfo(sample).Length
        };

        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel(); // pre-cancelled

        var converter = new VideoConverter();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            converter.ConvertAsync(new VideoConversionRequest
            {
                SourceArtifact = artifact,
                TargetContainer = VideoContainer.Mp4,
                TargetCodec = VideoCodec.H264,
                TargetDirectory = workspace.RootDirectory
            }, cts.Token));

        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }
}

// ==================== Merged from Media/VideoProbeResultTests.cs ====================

public sealed class VideoProbeResultTests
{
    [Fact]
    public async Task MissingVideoReturnsDiagnosticWithoutThrowing()
    {
        var result = await NativeMediaService.TryProbeVideoAsync(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "absent.mov"));
        Assert.False(result.Succeeded);
        Assert.Null(result.Facts);
        Assert.False(string.IsNullOrWhiteSpace(result.Diagnostic));
    }

    [Fact]
    public async Task CancelledProbeReturnsCancelledWithoutStartingNativeOperation()
    {
        var result = await NativeMediaService.TryProbeVideoAsync("absent.mov", new CancellationToken(true));
        Assert.Equal(NativeResult.Cancelled, result.Result);
        Assert.Null(result.Facts);
    }

    [Fact]
    public async Task MalformedVideoDoesNotRaiseFirstChanceNativeRefusal()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".mov");
        File.WriteAllBytes(path, new byte[32]);
        int refusals = 0;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer = (_, args) =>
        {
            if (args.Exception is InvalidOperationException &&
                args.Exception.Message.StartsWith("Native media operation failed", StringComparison.Ordinal))
                Interlocked.Increment(ref refusals);
        };
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            var result = await NativeMediaService.TryProbeVideoAsync(path);
            Assert.False(result.Succeeded);
            Assert.Null(result.Facts);
            Assert.Equal(0, refusals);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= observer;
            File.Delete(path);
        }
    }
}

// ==================== Merged from Media/VideoTranscodeServiceP5R5Tests.cs ====================

public sealed class VideoTranscodeServiceP5R5Tests
{
    private static string ResolveAppleSample() => TestSampleResolver.ResolveSample("苹果双文件.MOV");

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_RemuxAsync_UsesCopyAndPublishesCanonicalRemux()
    {
        string sample = ResolveAppleSample();
        using var workspace = new MediaWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "apple-remux.mp4");

        var result = await VideoTranscodeService.RemuxAsync(sample, output);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(output, result.OutputPath);
        Assert.True(result.WasRemux);
        Assert.True(File.Exists(output));
        VideoFacts outputFacts = await new VideoConverter().ProbeAsync(output);
        Assert.Equal(VideoContainer.Mp4, outputFacts.Container);
        Assert.Equal(VideoCodec.Hevc, outputFacts.Codec);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Theory]
    [InlineData("苹果双文件.MOV", "apple-same-container.mov", true, false)]
    [InlineData("vivo双文件.mp4", "vivo-same-container.mp4", false, true)]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_RemuxAsync_SameContainerLegacyFlagsFollowByteIdentity(
        string sampleName,
        string outputName,
        bool expectedByteIdentical,
        bool expectedWasRemux)
    {
        string sample = TestSampleResolver.ResolveSample(sampleName);
        using var workspace = new MediaWorkspace();
        string output = Path.Combine(workspace.RootDirectory, outputName);
        byte[] sourceBytes = await File.ReadAllBytesAsync(sample);

        VideoTranscodeService.TranscodeResult result = await VideoTranscodeService.RemuxAsync(sample, output);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(output, result.OutputPath);
        Assert.Equal(expectedWasRemux, result.WasRemux);
        Assert.False(result.WasTranscoded);
        byte[] outputBytes = await File.ReadAllBytesAsync(output);
        Assert.Equal(expectedByteIdentical, sourceBytes.AsSpan().SequenceEqual(outputBytes));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_TranscodeToMp4_CopyNeverBecomesH264()
    {
        string sample = ResolveAppleSample();
        using var workspace = new MediaWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "apple-copy.mp4");

        var result = await VideoTranscodeService.TranscodeToMp4Async(sample, output, videoCodec: "copy");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.WasRemux);
        VideoFacts outputFacts = await new VideoConverter().ProbeAsync(output);
        Assert.Equal(VideoCodec.Hevc, outputFacts.Codec);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_EnsureMp4_CopyReportsNotTranscoded()
    {
        string sample = ResolveAppleSample();
        using var workspace = new MediaWorkspace();

        (string path, bool wasTranscoded) = await VideoTranscodeService.EnsureMp4Async(
            sample, workspace.RootDirectory, videoCodec: "copy");

        Assert.False(wasTranscoded);
        Assert.True(File.Exists(path));
        VideoFacts outputFacts = await new VideoConverter().ProbeAsync(path);
        Assert.Equal(VideoCodec.Hevc, outputFacts.Codec);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_EnsureMp4_ReportsTranscodedOnlyAfterRealH264Reencode()
    {
        string sample = ResolveAppleSample();
        using var workspace = new MediaWorkspace();

        (string path, bool wasTranscoded) = await VideoTranscodeService.EnsureMp4Async(
            sample, workspace.RootDirectory, videoCodec: "h264");

        Assert.True(wasTranscoded);
        Assert.True(File.Exists(path));
        VideoFacts outputFacts = await new VideoConverter().ProbeAsync(path);
        Assert.Equal(VideoCodec.H264, outputFacts.Codec);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_UnknownCodecFailsClosed()
    {
        string sample = ResolveAppleSample();
        using var workspace = new MediaWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "unknown-codec.mp4");

        var result = await VideoTranscodeService.TranscodeToMp4Async(sample, output, videoCodec: "h264-or-something-else");

        Assert.False(result.Success);
        Assert.False(result.WasRemux);
        Assert.False(File.Exists(output));
        Assert.Contains("Unsupported video codec selection", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "vid-conv-*"));
    }

    [Theory]
    [InlineData("remux")]
    [InlineData("transcode-copy")]
    [Trait("Category", "RealSamples")]
    public async Task P5R5_PreexistingCallerDestinationIsNotOverwrittenOrPartiallyPublished(string operation)
    {
        string sample = ResolveAppleSample();
        using var workspace = new TestFixtureWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "caller-owned.mp4");
        byte[] originalBytes = [0x43, 0x41, 0x4C, 0x4C, 0x45, 0x52, 0x01, 0x02];
        await File.WriteAllBytesAsync(output, originalBytes);

        VideoTranscodeService.TranscodeResult result = operation switch
        {
            "remux" => await VideoTranscodeService.RemuxAsync(sample, output),
            "transcode-copy" => await VideoTranscodeService.TranscodeToMp4Async(sample, output, videoCodec: "copy"),
            _ => throw new InvalidOperationException($"Unknown test operation: {operation}")
        };

        Assert.False(result.Success);
        Assert.False(result.WasRemux);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(output));
        Assert.Equal(new[] { output }, Directory.GetFiles(workspace.RootDirectory).OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
    }
}

// ==================== Merged from Media/VideoVariableFrameDurationTests.cs ====================

public sealed class VideoVariableFrameDurationTests
{
    [Theory]
    [Trait("Category", "Synthetic")]
    [InlineData("vfr-silent-last-short.mp4", 8)]
    [InlineData("bframes-silent-cfr.mp4", 16)]
    public async Task SidecarKeepsSourceEndTimeForVfrAndDecoderDrain(string fixture, int expectedFrames)
    {
        string source = Path.Combine(AppContext.BaseDirectory, "synthetic", fixture);
        string expectedHash = fixture == "vfr-silent-last-short.mp4"
            ? "B267AC6156E653BB268FC06E205F4271AD5A16B2732A0D00BAA492921A9BDFF6"
            : "F00813467BE53AF70E1B9A95EBE5FA298D23FAF8993CD1C1FBCC81042B7BEBAA";
        Assert.Equal(expectedHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))));
        using var workspace = new TestFixtureWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "hevc.mp4");
        var attempt = await NativeMediaService.TranscodeVideoAttemptAsync(source, output,
            VideoContainer.Mp4, VideoCodec.Hevc, 23, preservationPolicy: PreservationPolicy.BestEffort);
        Assert.True(attempt.Succeeded, attempt.FailureException?.ToString());
        Assert.Equal(VideoBackend.MinimalLibav, attempt.Diagnostics.Backend);
        var sourceFacts = await new SourceInspector().InspectAsync(source);
        var artifact = new MediaArtifact { Kind = MediaArtifactKind.MotionVideo, Path = output,
            ByteLength = new FileInfo(output).Length, Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output))) };
        var timing = await NativeNeutralTiming.ObserveAsync(source, null, artifact, sourceFacts);
        Assert.Equal(expectedFrames, timing.TotalFrames);
        // These fixed fixtures independently end at 1.6 s. VFR has eight
        // presentation stamps ending at 1.5 s, with a 0.1 s final interval;
        // guessing the 0.2 s average frame duration is incorrect.
        Assert.Equal(1_600_000, timing.DurationUs);
    }
}

// ==================== Merged from Media/CompositionVideoRequirementsTests.cs ====================

public sealed class CompositionVideoRequirementsTests
{
    [Theory]
    [InlineData(VideoCodec.H264, false)]
    [InlineData(VideoCodec.Hevc, true)]
    public async Task ExplicitCompanionMeetsTargetCodecWithOnePreparation(VideoCodec codec, bool allIntra)
    {
        using var inputs = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        string image = inputs.AllocateFilePath("input", ".jpg");
        string video = inputs.AllocateFilePath("input", ".mp4");
        await File.WriteAllBytesAsync(image, P9TargetTestInputs.Image);
        await File.WriteAllBytesAsync(video, P9TargetTestInputs.Video);
        string beforeImage = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(image)));
        string beforeVideo = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(video)));
        var requirement = new MediaFormatRequirement
        {
            ImageContainer = ImageContainer.Jpeg,
            VideoContainer = allIntra ? VideoContainer.Mov : VideoContainer.Mp4,
            VideoCodec = codec,
            RequireAllIntra = allIntra
        };
        var bundle = await new NeutralMediaService().CreateCompositionBundleAsync(
            image, video, workspace, requirement, PreservationPolicy.BestEffort, default);
        var facts = await NativeMediaService.ProbeVideoAsync(bundle.MotionVideo!.Path);
        Assert.Equal(codec, facts.Codec);
        Assert.Equal(requirement.VideoContainer, facts.Container);
        Assert.Single(bundle.PreparationExecution!.Videos);
        Assert.Equal(beforeImage, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(image))));
        Assert.Equal(beforeVideo, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(video))));
    }
}
