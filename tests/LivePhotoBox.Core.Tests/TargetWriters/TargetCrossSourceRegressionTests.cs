using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P9R8CrossSourceGenerationTests.cs ====================

public sealed class P9R8CrossSourceGenerationTests
{
    [Theory]
    [InlineData(null, 100000L)]
    [InlineData(50000L, 50000L)]
    public async Task ExplicitNewTargetPolicyInitializesOnlyMissingHistory(long? original, long expectedPrimary)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ExplicitNewTargetPolicyInitializesOnlyMissingHistory) + original);
        var bundle = P9TargetTestInputs.Bundle(folder.Path, 100000);
        bundle = bundle with { Semantics = bundle.Semantics with { Timing = bundle.Semantics.Timing with { PrimaryTimestampUs = original } } };
        string imageHash = Hash(bundle.PrimaryImage.Path), videoHash = Hash(bundle.MotionVideo!.Path);
        var profile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4);
        if (original is null)
            await Assert.ThrowsAsync<NotSupportedException>(() => StructuredTargetWriterService.WriteAsync(bundle, profile,
                Path.Combine(folder.Path, "default-rejected.jpg"), folder.Path, false, CancellationToken.None));
        string output = Path.Combine(folder.Path, "new-target.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle, profile, output, folder.Path, false, CancellationToken.None,
            oppoInitialCoverPolicy: OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover);
        var expected = new TargetValidationExpectations(3, 0, 2, 100000) { UseV2 = true, PrimaryTimestampUs = expectedPrimary };
        using (var reader = File.OpenRead(output))
        {
            var observed = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
            NativeTargetValidator.RequirePass(observed, expected);
            Assert.True(observed.ObservedV2.HasValue);
            Assert.Equal(expectedPrimary, observed.ObservedV2.Value.ObservedPrimaryTimestampUs);
            Assert.Equal(100000, observed.Observed.ObservedCoverTimestampUs);
        }
        Assert.Equal(original, bundle.Semantics.Timing.PrimaryTimestampUs);
        Assert.Equal(imageHash, Hash(bundle.PrimaryImage.Path));
        Assert.Equal(videoHash, Hash(bundle.MotionVideo.Path));
        Assert.Equal(Scan(bundle.PrimaryImage.Path), Scan(output));
    }

    [Fact]
    public async Task NewTargetPolicyDoesNotGuessUnknownCover()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(NewTargetPolicyDoesNotGuessUnknownCover));
        var bundle = P9TargetTestInputs.Bundle(folder.Path, null);
        string output = Path.Combine(folder.Path, "rejected.jpg");
        await Assert.ThrowsAsync<NotSupportedException>(() => StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4), output, folder.Path, false,
            CancellationToken.None, oppoInitialCoverPolicy: OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task OppoPolicyCannotAffectOtherTarget()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(OppoPolicyCannotAffectOtherTarget));
        var bundle = P9TargetTestInputs.Bundle(folder.Path, 100000);
        string output = Path.Combine(folder.Path, "rejected.jpg");
        await Assert.ThrowsAsync<ArgumentException>(() => StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4), output, folder.Path, false,
            CancellationToken.None, oppoInitialCoverPolicy: OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover));
        Assert.False(File.Exists(output));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task XiaomiOriginalCreatesOppoWithoutChangingCurrentPhoto()
    {
        string source = TestSampleResolver.ResolveSample("小米.jpg");
        Assert.True(File.Exists(source), "Required Xiaomi RealSample is missing: " + source);
        string sourceHash = Hash(source);
        using var folder = new P9TargetTestInputs.Folder(nameof(XiaomiOriginalCreatesOppoWithoutChangingCurrentPhoto));
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace, profile.MediaRequirement, PreservationPolicy.BestEffort);
        Assert.Null(bundle.Semantics.Timing.PrimaryTimestampUs);
        Assert.True(bundle.Semantics.Timing.CoverTimestampUs.HasValue);
        string output = Path.Combine(folder.Path, "xiaomi-to-oppo.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle, profile, output, workspace.RootDirectory, false, CancellationToken.None,
            oppoInitialCoverPolicy: OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover);
        Assert.Equal(Scan(bundle.PrimaryImage.Path), Scan(output));
        Assert.Equal(sourceHash, Hash(source));
    }

    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMp4)]
    [InlineData(TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMov)]
    [InlineData(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)]
    [InlineData(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMov)]
    [InlineData(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4)]
    public async Task HuaweiMpfOriginalCreatesCrossTargetWithExactAuxiliaryAndSuffix(TargetProtocol target, OutputMediaFormat format)
    {
        string source = TestSampleResolver.ResolveSample("华为-Mate80.jpg");
        Assert.True(File.Exists(source), "Required Huawei RealSample is missing: " + source);
        string sourceHash = Hash(source);
        using var folder = new P9TargetTestInputs.Folder(nameof(HuaweiMpfOriginalCreatesCrossTargetWithExactAuxiliaryAndSuffix) + target + format);
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(target, format);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace, profile.MediaRequirement, PreservationPolicy.Strict);
        var auxiliary = Assert.Single(bundle.Manifest, r => r.Semantic == "MpfAuxiliaryImage");
        var carrier = Assert.Single(bundle.PreservationCarriers);
        Assert.Equal("CameraMetadata", carrier.Semantic);
        string output = Path.Combine(folder.Path, "huawei-cross-target.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle, profile, output, workspace.RootDirectory, false, CancellationToken.None,
            oppoInitialCoverPolicy: target == TargetProtocol.OppoLivePhoto ? OppoInitialCoverPolicy.InitializeNewTargetAtCurrentCover : OppoInitialCoverPolicy.RequireKnownOriginal);
        uint nativeTarget = target == TargetProtocol.GoogleMicroVideoV1 ? 1u : target == TargetProtocol.GoogleMotionPhotoV2 ? 2u : 3u;
        var expected = new TargetValidationExpectations(nativeTarget, (uint)format, (uint)bundle.MotionVideo!.VideoCodec, bundle.Semantics.Timing.CoverTimestampUs)
        {
            UseV2 = true, PrimaryTimestampUs = nativeTarget == 3 ? bundle.Semantics.Timing.PrimaryTimestampUs ?? bundle.Semantics.Timing.CoverTimestampUs : null,
            Auxiliaries = new[] { new TargetAuxiliaryExpectation(5, 1, (ulong)auxiliary.ByteLength, auxiliary.Sha256) }
        };
        using var reader = File.OpenRead(output);
        var observed = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
        NativeTargetValidator.RequirePass(observed, expected);
        Assert.True(observed.ObservedV2.HasValue);
        var actualAuxiliary = observed.ObservedV2.Value.Auxiliary0;
        byte[] targetBytes = File.ReadAllBytes(output);
        byte[] secondary = targetBytes.AsSpan(checked((int)actualAuxiliary.ByteOffset), checked((int)actualAuxiliary.ByteLength)).ToArray();
        Assert.Equal(auxiliary.Sha256, Convert.ToHexString(SHA256.HashData(secondary)), ignoreCase: true);
        long suffixOffset = checked((long)(actualAuxiliary.ByteOffset + actualAuxiliary.ByteLength));
        long suffixLength = checked((long)observed.Observed.VideoOffset - suffixOffset);
        Assert.Equal(carrier.SourceLength, suffixLength);
        Assert.Equal(carrier.SourceSha256, Convert.ToHexString(SHA256.HashData(targetBytes.AsSpan(checked((int)suffixOffset), checked((int)suffixLength)))), ignoreCase: true);
        Assert.Equal(Scan(bundle.PrimaryImage.Path), Scan(output));
        Assert.Equal(sourceHash, Hash(source));
    }
    private static byte[] Scan(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        Assert.True(data.Length > 4 && data[0] == 255 && data[1] == 216);
        int p = 2;
        while (p + 4 <= data.Length)
        {
            int start = p;
            Assert.Equal(255, data[p++]);
            while (data[p] == 255) p++;
            byte marker = data[p++];
            int size = (data[p] << 8) | data[p + 1];
            Assert.True(size >= 2 && p + size <= data.Length);
            p += size;
            if (marker != 218) continue;
            while (p + 1 < data.Length)
            {
                if (data[p] != 255) { p++; continue; }
                int q = p + 1;
                while (data[q] == 255) q++;
                if (data[q] == 0 || data[q] is >= 208 and <= 215) { p = q + 1; continue; }
                Assert.Equal(217, data[q]);
                return data[start..(q + 1)];
            }
        }
        throw new InvalidDataException("Missing JPEG scan/EOI.");
    }
}

// ==================== Merged from Media/ExistingTargetInputRegressionTests.cs ====================

public sealed class ExistingTargetInputRegressionTests
{
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("三星.jpg")]
    [InlineData("三星.heic")]
    [InlineData("一加-改了封面照片.jpg")]
    public async Task PreparedAuxiliaryGraphCanReachCrossTargetWithoutChangingSource(string name)
    {
        string source = TestSampleResolver.ResolveSample(name);
        string before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        using var workspace = new MediaWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace, profile.MediaRequirement, PreservationPolicy.BestEffort);
        string? evidence = Environment.GetEnvironmentVariable("LPB_STEP3_EVIDENCE");
        if (!string.IsNullOrWhiteSpace(evidence))
        {
            Directory.CreateDirectory(evidence);
            File.WriteAllText(Path.Combine(evidence, name + ".json"), JsonSerializer.Serialize(new { bundle.AuxiliaryMedia, bundle.GainMap, bundle.Manifest }, new JsonSerializerOptions { WriteIndented = true }));
        }
        await StructuredTargetWriterService.WriteAsync(bundle, profile, Path.Combine(workspace.RootDirectory, "target.jpg"), workspace.RootDirectory, false, CancellationToken.None);
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))));
    }
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("红米老款-GV1.JPG")]
    [InlineData("三星.jpg")]
    [InlineData("三星.heic")]
    [InlineData("华为-Mate80.jpg")]
    public async Task VivoTargetKeepsBoundPrimaryPayloadsAfterReflow(string name)
    {
        string source = TestSampleResolver.ResolveSample(name);
        using var outputDir = new Support.TestFixtureWorkspace();
        var profile = OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4);
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(source, "", "target", 1,
            new LivePhotoMergeRunOptions { OutputProfile = profile, OutputDirectory = outputDir.RootDirectory }, CancellationToken.None);
        var committed = Assert.Single(outcome.CommittedOutputs);
        Assert.True(File.Exists(committed.Path), outcome.Details);
        if (name == "三星.heic")
        {
            // 三星.heic declares an out-of-range firmware cover timestamp (4.25s vs 2.69s video),
            // so BestEffort legitimately emits a yellow-light quarantined export rather than green Success.
            Assert.Equal(ProductOperationStatus.Warning, outcome.Status);
            Assert.Equal(ProductCompletionKind.CompatibleCompleted, outcome.CompletionKind);
            Assert.True(outcome.HasUsableOutputs, outcome.Details);
            Assert.NotEmpty(outcome.Warnings);
            Assert.NotNull(outcome.IsolationDirectory);
            string outputPrefix = Path.GetFullPath(outputDir.RootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string isolationFull = Path.GetFullPath(outcome.IsolationDirectory!);
            Assert.StartsWith(outputPrefix, isolationFull, StringComparison.OrdinalIgnoreCase);
            string isolationPrefix = isolationFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            Assert.StartsWith(isolationPrefix, Path.GetFullPath(committed.Path), StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.True(outcome.IsSuccess, outcome.Details);
            Assert.Equal(ProductCompletionKind.TargetCompleted, outcome.CompletionKind);
            Assert.Null(outcome.IsolationDirectory);
        }
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV")]
    [InlineData("苹果双文件.HEIC", "苹果双文件.MOV")]
    public async Task HuaweiPreparesPcmAudioWithoutLosingValidatedAdditionalTracks(string image, string video)
    {
        using var outputDir = new Support.TestFixtureWorkspace();
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(TestSampleResolver.ResolveSample(image), TestSampleResolver.ResolveSample(video), "target", 1,
            new LivePhotoMergeRunOptions { OutputProfile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4), OutputDirectory = outputDir.RootDirectory }, CancellationToken.None);
        Assert.True(outcome.IsSuccess, outcome.Details);
        Assert.Single(outcome.CommittedOutputs);
        Assert.NotNull(outcome.PreparationExecution);
        Assert.Contains(outcome.PreparationExecution.Videos, v => v.AudioTranscodedToAac);
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(TargetProtocol.GoogleMicroVideoV1)]
    [InlineData(TargetProtocol.SamsungMotionPhoto)]
    [InlineData(TargetProtocol.HuaweiMovingPhoto)]
    public async Task DetachedEditHistoryDoesNotBlockBestEffortMainMedia(TargetProtocol target)
    {
        string source = TestSampleResolver.ResolveSample("一加-改了封面照片.jpg");
        string before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        using var outputDir = new Support.TestFixtureWorkspace();
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(source, "", "target", 1,
            new LivePhotoMergeRunOptions { OutputProfile = OutputProfile.Create(target, OutputMediaFormat.JpegMp4), OutputDirectory = outputDir.RootDirectory }, CancellationToken.None);
        Assert.True(outcome.IsSuccess, outcome.Details);
        Assert.Single(outcome.CommittedOutputs);
        Assert.Contains(outcome.NotCarried, item => item.Item == "Original");
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(1u, OutputMediaFormat.HeicMp4)]
    [InlineData(2u, OutputMediaFormat.HeicMp4)]
    [InlineData(1u, OutputMediaFormat.HeicMp4Hevc)]
    [InlineData(2u, OutputMediaFormat.HeicMp4Hevc)]
    public async Task HuaweiHeicEnvelopeRoundTripsThroughInspectorExtractorAndCleaner(uint variant, OutputMediaFormat format)
    {
        using var workspace = new Support.TestFixtureWorkspace();
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(TestSampleResolver.ResolveSample("华为Mate80.heic"), "", "target", 1,
            new LivePhotoMergeRunOptions
            {
                OutputProfile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, format), OutputDirectory = workspace.RootDirectory,
                StructuredOptions = new() { HuaweiVariant = (HuaweiTargetVariant)variant }
            }, CancellationToken.None);
        Assert.True(outcome.IsSuccess, outcome.Details);
        string output = Assert.Single(outcome.CommittedOutputs).Path;
        string before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output)));
        var facts = await new SourceInspector().InspectAsync(output);
        Assert.Equal(variant == 1 ? SourceProtocol.HuaweiMovingPhoto : SourceProtocol.HonorMovingPhoto, facts.Protocol);
        var split = await LivePhotoSplitService.SplitAsync(output, Path.Combine(workspace.RootDirectory, "split"), SplitMediaFormat.KeepSource, CancellationToken.None);
        Assert.True(split.Outcome!.IsSuccess, split.Outcome.Details);
        Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(split.ImageOutputPath)).Protocol);
        Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(split.VideoOutputPath)).Protocol);
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output))));
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, false)]
    [InlineData(1u, true)]
    public async Task HuaweiJpegNormalizesSingletonMpfAcrossStreamBoundary(uint variant, bool crossChunkBoundary)
    {
        using var workspace = new Support.TestFixtureWorkspace();
        byte[] baseJpeg = SyntheticProtocolFixtures.CreateMinimalJpeg();
        // MinimalJpegHeader is 20 bytes (SOI + APP0 JFIF).
        const int headerLength = 20;
        byte[] comPadding = [];
        if (crossChunkBoundary)
        {
            // Place the 4-byte MPF entry[0].size field (at mpfStart + 62) at offset 65534
            // so it straddles the 65536-byte streaming chunk boundary (2 bytes per chunk).
            const int targetMpfStart = 65534 - 62;
            const int comTotalLength = targetMpfStart - headerLength;
            const int comLengthField = comTotalLength - 2;
            comPadding = new byte[comTotalLength];
            comPadding[0] = 0xFF;
            comPadding[1] = 0xFE;
            BinaryPrimitives.WriteUInt16BigEndian(comPadding.AsSpan(2, 2), (ushort)comLengthField);
        }

        // Big-endian APP2 singleton MPF segment (74 bytes total: 4-byte marker/len + 70-byte payload).
        byte[] mpfSegment =
        [
            0xFF, 0xE2, 0x00, 0x48,
            (byte)'M', (byte)'P', (byte)'F', 0x00,
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08,
            0x00, 0x03,
            0xB0, 0x00, 0x00, 0x07, 0x00, 0x00, 0x00, 0x04, (byte)'0', (byte)'1', (byte)'0', (byte)'0',
            0xB0, 0x01, 0x00, 0x04, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
            0xB0, 0x02, 0x00, 0x07, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0x32,
            0x00, 0x00, 0x00, 0x00,
            0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        ];
        uint actualPrimaryLength = checked((uint)(baseJpeg.Length + comPadding.Length + mpfSegment.Length));
        uint stalePrimaryLength = actualPrimaryLength + 16u;
        BinaryPrimitives.WriteUInt32BigEndian(mpfSegment.AsSpan(62, 4), stalePrimaryLength);

        byte[] primaryBytes =
        [
            .. baseJpeg.AsSpan(0, headerLength),
            .. comPadding,
            .. mpfSegment,
            .. baseJpeg.AsSpan(headerLength)
        ];
        int sizeFieldOffset = headerLength + comPadding.Length + 62;
        if (crossChunkBoundary) Assert.Equal(65534, sizeFieldOffset);

        string primaryPath = Path.Combine(workspace.RootDirectory, "neutral-singleton-mpf.jpg");
        string videoPath = Path.Combine(workspace.RootDirectory, "neutral.mp4");
        File.WriteAllBytes(primaryPath, primaryBytes);
        File.Copy(TestSampleResolver.ResolveSyntheticFixture("bframes-silent-cfr.mp4"), videoPath);

        static MediaArtifact BuildArtifact(string path, MediaArtifactKind kind) => new()
        {
            Path = path,
            Kind = kind,
            ByteLength = new FileInfo(path).Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))),
            FileIdentity = WindowsFileIdentity.Capture(path),
            ImageContainer = kind == MediaArtifactKind.PrimaryImage ? ImageContainer.Jpeg : ImageContainer.Unknown,
            VideoContainer = kind == MediaArtifactKind.MotionVideo ? VideoContainer.Mp4 : VideoContainer.Unknown,
            VideoCodec = kind == MediaArtifactKind.MotionVideo ? VideoCodec.H264 : VideoCodec.Unknown
        };

        MediaArtifact primaryArtifact = BuildArtifact(primaryPath, MediaArtifactKind.PrimaryImage);
        MediaArtifact videoArtifact = BuildArtifact(videoPath, MediaArtifactKind.MotionVideo);
        var bundle = new NeutralMediaBundle
        {
            PrimaryImage = primaryArtifact,
            MotionVideo = videoArtifact,
            SourceProvenance = new SourceMediaFacts { Protocol = SourceProtocol.NonLive, PrimaryImage = new ImageFacts() },
            RemovedProtocolFacts = [],
            Manifest = [.. new[] { primaryArtifact, videoArtifact }.Select(a => new NeutralArtifactManifest
            {
                Role = a.Kind.ToString(),
                Path = a.Path,
                Sha256 = a.Sha256!,
                ByteLength = a.ByteLength
            })],
            Semantics = new NeutralMediaSemantics
            {
                PrimaryImage = new NeutralArtifactSemantics { Role = NeutralArtifactRole.PrimaryImage },
                MotionVideo = new NeutralArtifactSemantics { Role = NeutralArtifactRole.MotionVideo },
                Timing = new NeutralTimingSemantics { CoverTimestampUs = 0, EvidenceState = NeutralEvidenceState.Verified }
            }
        };

        string finalPath = Path.Combine(workspace.RootDirectory, $"huawei-v{variant}-{crossChunkBoundary}.jpg");
        var receipt = await StructuredTargetWriterService.WriteAsync(
            bundle,
            OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4),
            finalPath,
            workspace.RootDirectory,
            false,
            CancellationToken.None,
            (HuaweiTargetVariant)variant);

        Assert.Equal(primaryBytes, File.ReadAllBytes(primaryPath));

        byte[] outputBytes = File.ReadAllBytes(finalPath);
        Assert.Equal(receipt.Sha256, Convert.ToHexString(SHA256.HashData(outputBytes)));
        Assert.Equal(actualPrimaryLength, BinaryPrimitives.ReadUInt32BigEndian(outputBytes.AsSpan(sizeFieldOffset, 4)));

        byte[] expectedPrimary = (byte[])primaryBytes.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(expectedPrimary.AsSpan(sizeFieldOffset, 4), actualPrimaryLength);
        Assert.Equal(expectedPrimary, outputBytes.AsSpan(0, expectedPrimary.Length).ToArray());

        string footer = Encoding.ASCII.GetString(outputBytes.AsSpan(outputBytes.Length - 60, 60));
        Assert.StartsWith(variant == 1u ? "v6_f00 " : "v2_f00 ", footer[..20]);
        Assert.Equal(variant == 1u ? "v6_f00" : "v2_f00", footer[..20].TrimEnd());
        ulong movieLength = checked((ulong)(outputBytes.Length - expectedPrimary.Length - 60));
        Assert.Equal($"LIVE_{movieLength + 20}", footer[40..60].Trim());

        var inspected = await new SourceInspector().InspectAsync(finalPath);
        Assert.Equal(variant == 1u ? SourceProtocol.HuaweiMovingPhoto : SourceProtocol.HonorMovingPhoto, inspected.Protocol);
        Assert.Equal(0, inspected.Timing.CoverTimestampUs);
        Assert.Equal((long)movieLength, inspected.MotionVideo!.ByteLength);
    }

}

// ==================== Merged from Media/AppleSplitRegressionTests.cs ====================

[Trait("Category", "RealSamples")]
public sealed class AppleSplitRegressionTests
{
    [Fact]
    public async Task RebuiltNeutralSplit_ChunkOffsetsPointIntoMediaData()
    {
        string outputDirectory = Path.Combine(Path.GetTempPath(), $"lpb-apple-split-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outputDirectory);

        try
        {
            LivePhotoSplitResult result = await LivePhotoSplitService.SplitAsync(
                ResolveSample("oppo.jpg"),
                outputDirectory,
                protocolIndex: ProtocolFormatMatrix.SplitProtocolNone,
                outputFormatIndex: ProtocolFormatMatrix.SplitFormatJpgMov,
                CancellationToken.None);

            byte[] mov = await File.ReadAllBytesAsync(result.VideoOutputPath);
            var boxes = EnumerateBoxes(mov, 0, mov.Length).ToArray();
            var mediaDataRanges = boxes
                .Where(x => x.Type == "mdat")
                .Select(x => (Start: x.Offset + 8L, End: x.Offset + x.Size))
                .ToArray();

            Assert.NotEmpty(mediaDataRanges);
            Assert.DoesNotContain(boxes, x => x.Type == "mebx");

            var chunkOffsets = boxes
                .Where(x => x.Type is "stco" or "co64")
                .SelectMany(x => ReadChunkOffsets(mov, x))
                .ToArray();

            Assert.NotEmpty(chunkOffsets);
            Assert.All(chunkOffsets, offset =>
                Assert.True(
                    mediaDataRanges.Any(range => offset >= range.Start && offset < range.End),
                    $"Chunk offset {offset} does not point into an mdat payload."));
        }
        finally
        {
            try { Directory.Delete(outputDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AppleTarget_MissingSourceReportsReadFailureWithoutPublishing()
    {
        string outputDirectory = Path.Combine(Path.GetTempPath(), $"lpb-neutral-split-{Guid.NewGuid():N}");

        try
        {
            var exception = await Assert.ThrowsAsync<LivePhotoBox.Media.Inspection.SourceInspectionException>(() =>
                LivePhotoSplitService.SplitAsync(
                    Path.Combine(outputDirectory, "missing.jpg"),
                    outputDirectory,
                    protocolIndex: ProtocolFormatMatrix.SplitProtocolApple,
                    outputFormatIndex: ProtocolFormatMatrix.SplitFormatJpgMov,
                    CancellationToken.None));

            Assert.Equal(LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Io, exception.Category);
            Assert.Equal(LivePhotoBox.Media.Inspection.SourceInspectionStage.Read, exception.Stage);
            Assert.Contains("Primary file", exception.Message, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(outputDirectory));
        }
        finally
        {
            try { Directory.Delete(outputDirectory, recursive: true); } catch { }
        }
    }

    private static IEnumerable<long> ReadChunkOffsets(byte[] data, (string Type, int Offset, int Size) box)
    {
        int count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(box.Offset + 12, 4)));
        int cursor = box.Offset + 16;
        for (int i = 0; i < count; i++)
        {
            if (box.Type == "co64")
            {
                yield return BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(cursor, 8));
                cursor += 8;
            }
            else
            {
                yield return BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(cursor, 4));
                cursor += 4;
            }
        }
    }

    private static IEnumerable<(string Type, int Offset, int Size)> EnumerateBoxes(byte[] data, int start, int end)
    {
        int offset = start;
        while (offset + 8 <= end)
        {
            long declaredSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            int headerSize = 8;
            if (declaredSize == 1)
            {
                if (offset + 16 > end) yield break;
                declaredSize = BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(offset + 8, 8));
                headerSize = 16;
            }
            else if (declaredSize == 0)
            {
                declaredSize = end - offset;
            }

            if (declaredSize < headerSize || declaredSize > end - offset)
                yield break;

            int size = checked((int)declaredSize);
            string type = System.Text.Encoding.ASCII.GetString(data, offset + 4, 4);
            yield return (type, offset, size);

            if (type is "moov" or "trak" or "mdia" or "minf" or "stbl" or "stsd")
            {
                int childStart = offset + headerSize + (type == "stsd" ? 8 : 0);
                foreach (var child in EnumerateBoxes(data, childStart, offset + size))
                    yield return child;
            }

            offset += size;
        }
    }

    private static string ResolveSample(string fileName) => TestSampleResolver.ResolveSample(fileName);
}

// ==================== Merged from Media/SplitInputLoopTests.cs ====================

[Trait("Category", "RealSamples")]
public sealed class SplitInputLoopTests
{
    private static string Sample(string name) => TestSampleResolver.ResolveSample(name);
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Theory]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV", 1433334L)]
    [InlineData("苹果双文件.HEIC", "苹果双文件.MOV", 1500000L)]
    [InlineData("vivo双文件.jpg", "vivo双文件.mp4", 1333867L)]
    public async Task PairExportsCleanMediaAndKeepsTimingAndBothOriginals(string imageName, string videoName, long expectedCoverUs)
    {
        string image = Sample(imageName), video = Sample(videoName);
        string imageHash = Hash(image), videoHash = Hash(video);
        using var ws = new Support.TestFixtureWorkspace();
        // Frozen source fixture timeline positions, independently checked in step2 CLI evidence.
        var result = await LivePhotoSplitService.SplitAsync(image, ws.RootDirectory, SplitMediaFormat.KeepSource,
            CancellationToken.None, secondaryPath: video);
        var outcome = Assert.IsType<ProductOperationOutcome>(result.Outcome);
        Assert.True(outcome.IsSuccess, outcome.Details);
        Assert.Equal(new[] { image, video }, outcome.Inputs);
        Assert.NotEmpty(outcome.PreparationManifest);
        Assert.NotNull(outcome.PreparationSemantics);
        Assert.Equal(expectedCoverUs, outcome.PreparationSemantics.Timing.CoverTimestampUs);
        Assert.True(outcome.PreparationSemantics.Timing.DurationUs > expectedCoverUs);
        var cleanImage = await new SourceInspector().InspectAsync(result.ImageOutputPath);
        var cleanVideo = await new SourceInspector().InspectAsync(result.VideoOutputPath);
        Assert.Equal(SourceProtocol.NonLive, cleanImage.Protocol);
        Assert.Equal(SourceProtocol.NonLive, cleanVideo.Protocol);
        Assert.Null(cleanImage.PairingIdentifier);
        Assert.Null(cleanVideo.PairingIdentifier);
        Assert.Equal(imageHash, Hash(image)); Assert.Equal(videoHash, Hash(video));
    }

    [Fact]
    public async Task MismatchedCompanionIsNotPairedAndIndependentMediaIsIsolated()
    {
        using var ws = new Support.TestFixtureWorkspace();
        string output = Path.Combine(ws.RootDirectory, "output");
        string image = Sample("苹果-双文件.JPG"), video = Sample("vivo双文件.mp4");
        string imageHash = Hash(image), videoHash = Hash(video);
        var result = await LivePhotoSplitService.SplitWithOutcomeAsync(image, output,
            SplitMediaFormat.KeepSource, CancellationToken.None, secondaryPath: video);
        // Aligned with 2a71d8f1 (LivePhotoSplitService.cs:208-221, removal of ProductRecoveryService):
        // a mismatched Apple JPG + Vivo MP4 companion pair fails cleanly with NoOutput and no isolation copies,
        // leaving both originals byte-for-byte untouched.
        Assert.False(result.IsSuccess);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal(ProductCompletionKind.NoOutput, result.CompletionKind);
        Assert.Null(result.SourceActionGuard);
        Assert.Empty(result.CommittedOutputs);
        Assert.False(Directory.Exists(output));
        Assert.Equal(imageHash, Hash(image)); Assert.Equal(videoHash, Hash(video));
    }

    [Fact]
    public async Task CompanionDestinationCannotOverwriteOriginalAndRollsBack()
    {
        using var ws = new Support.TestFixtureWorkspace();
        string image = Path.Combine(ws.RootDirectory, "original.jpg"), video = Path.Combine(ws.RootDirectory, "export.MOV");
        File.Copy(Sample("苹果-双文件.JPG"), image); File.Copy(Sample("苹果-双文件.MOV"), video);
        string imageHash = Hash(image), videoHash = Hash(video);
        var result = await LivePhotoSplitService.SplitWithOutcomeAsync(image, ws.RootDirectory,
            SplitMediaFormat.KeepSource, CancellationToken.None, outputBaseName: "export", overwriteExisting: true, secondaryPath: video);
        Assert.False(result.IsSuccess); Assert.Empty(result.CommittedOutputs);
        Assert.False(File.Exists(Path.Combine(ws.RootDirectory, "export.JPG")));
        Assert.Equal(imageHash, Hash(image)); Assert.Equal(videoHash, Hash(video));
    }

    [Fact]
    public async Task BothOriginalsRemainLockedAtPublicationBoundary()
    {
        using var ws = new Support.TestFixtureWorkspace();
        string image = Path.Combine(ws.RootDirectory, "input.jpg"), video = Path.Combine(ws.RootDirectory, "input.MOV");
        File.Copy(Sample("苹果-双文件.JPG"), image); File.Copy(Sample("苹果-双文件.MOV"), video);
        string output = Path.Combine(ws.RootDirectory, "out");
        bool visited = false;
        using var hook = LivePhotoSplitService.SetBeforeSplitPublicationTestHook(output, (_, _) =>
        {
            visited = true;
            Assert.Throws<IOException>(() => File.Open(image, FileMode.Open, FileAccess.Write, FileShare.Read).Dispose());
            Assert.Throws<IOException>(() => File.Open(video, FileMode.Open, FileAccess.Write, FileShare.Read).Dispose());
            return Task.CompletedTask;
        });
        var result = await LivePhotoSplitService.SplitWithOutcomeAsync(image, output,
            SplitMediaFormat.KeepSource, CancellationToken.None, secondaryPath: video);
        Assert.True(result.IsSuccess, result.Details); Assert.True(visited);
    }

    [Fact]
    public async Task DualDiscoveryDoesNotGuessNamesOrAcceptDuplicateIdentity()
    {
        using var ws = new Support.TestFixtureWorkspace();
        string image = Path.Combine(ws.RootDirectory, "photo.jpg"), video = Path.Combine(ws.RootDirectory, "renamed.MOV");
        File.Copy(Sample("苹果-双文件.JPG"), image); File.Copy(Sample("苹果-双文件.MOV"), video);
        var first = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.SplitOnly | DiscoveryScanMode.CidMatch);
        Assert.Single(first.DualFilePairs);
        File.Copy(image, Path.Combine(ws.RootDirectory, "duplicate.jpg"));
        var conflict = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.SplitOnly | DiscoveryScanMode.CidMatch);
        Assert.Empty(conflict.DualFilePairs);
        Assert.Contains(conflict.Diagnostics, d => d.DiagnosticCode == "ConflictDuplicateIdentity");
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV", "Apple", "iPhone 16 Pro Max", "2025-12-18T16:23:54+0700")]
    [InlineData("苹果双文件.HEIC", "苹果双文件.MOV", "Apple", "iPhone 13 Pro", "2025-01-02T16:17:56+0800")]
    [InlineData("oppo.jpg", null, null, null, "2026-08-27T10:55:54Z")]
    [InlineData("华为Mate80.heic", null, null, null, "2026-07-27T06:18:21Z")]
    public async Task FRZ06_AppleAllIntraMergePreservesMovieCreationTimestampAndQuickTimeKeys(
        string imageName, string? videoName, string? expectedMake, string? expectedModel, string expectedCreationDate)
    {
        using var ws = new Support.TestFixtureWorkspace();
        string imagePath = Sample(imageName);
        string videoPath = videoName is null ? string.Empty : Sample(videoName);
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = ws.RootDirectory,
            OutputProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov)
        };
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            imagePath, videoPath, "apple_meta_check", 0, options, CancellationToken.None);
        Assert.True(outcome.IsSuccess, outcome.Details);
        string movPath = Assert.Single(outcome.CommittedOutputs, a => a.Role == "MotionVideo").Path;
        byte[] movBytes = await File.ReadAllBytesAsync(movPath);

        int mvhdIdx = movBytes.AsSpan().IndexOf("mvhd"u8);
        Assert.True(mvhdIdx >= 4 && mvhdIdx + 16 <= movBytes.Length);
        ulong mvhdCreated = movBytes[mvhdIdx + 4] == 1
            ? BinaryPrimitives.ReadUInt64BigEndian(movBytes.AsSpan(mvhdIdx + 8, 8))
            : BinaryPrimitives.ReadUInt32BigEndian(movBytes.AsSpan(mvhdIdx + 8, 4));
        Assert.NotEqual(0ul, mvhdCreated);

        string movAscii = Encoding.UTF8.GetString(movBytes);
        Assert.Contains("com.apple.quicktime.creationdate", movAscii, StringComparison.Ordinal);
        Assert.Contains(expectedCreationDate, movAscii, StringComparison.Ordinal);
        if (expectedMake is not null)
        {
            Assert.Contains("com.apple.quicktime.make", movAscii, StringComparison.Ordinal);
            Assert.Contains(expectedMake, movAscii, StringComparison.Ordinal);
            Assert.Contains("com.apple.quicktime.model", movAscii, StringComparison.Ordinal);
            Assert.Contains(expectedModel!, movAscii, StringComparison.Ordinal);
            Assert.Contains("com.apple.quicktime.location.ISO6709", movAscii, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FRZ02_NeutralPreparationSessionCache_DeduplicatesBundleAndMediaConversionsAcrossVariants()
    {
        using var ws = new Support.TestFixtureWorkspace();
        string imagePath = Sample("oppo.jpg");
        var cacheAttempt = NeutralPreparationSessionCache.TryCreate(CancellationToken.None);
        Assert.Null(cacheAttempt.Failure);
        Assert.NotNull(cacheAttempt.Cache);

        string workspaceRoot;
        using (var cache = cacheAttempt.Cache!)
        {
            workspaceRoot = cache.WorkspaceRootDirectory;
            Assert.True(Directory.Exists(workspaceRoot));

            var profiles = new[]
            {
                OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4),
                OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4),
                OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.JpegMov),
                OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov),
            };

            var outcomes = await Task.WhenAll(profiles.Select((profile, i) =>
            {
                string outDir = Path.Combine(ws.RootDirectory, $"v{i}");
                Directory.CreateDirectory(outDir);
                var options = new LivePhotoMergeRunOptions
                {
                    OutputDirectory = outDir,
                    OutputProfile = profile
                };
                return LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                    imagePath, string.Empty, $"frz02_{i}", 0, options, CancellationToken.None, cache);
            }));

            Assert.All(outcomes, outcome => Assert.True(outcome.IsSuccess, outcome.Details));
            Assert.True(cache.BundleHits >= 1, $"Expected Level-1 bundle reuse, hits={cache.BundleHits}, misses={cache.BundleMisses}.");
            Assert.True(cache.VideoHits >= 1, $"Expected Level-2 video conversion reuse, hits={cache.VideoHits}, misses={cache.VideoMisses}.");
        }

        Assert.False(Directory.Exists(workspaceRoot));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FRZ02_NeutralPreparationSessionCache_CancelledAttemptDoesNotPoisonSubsequentCall()
    {
        string imagePath = Sample("oppo.jpg");
        var cacheAttempt = NeutralPreparationSessionCache.TryCreate(CancellationToken.None);
        Assert.Null(cacheAttempt.Failure);
        using var cache = cacheAttempt.Cache!;

        var requirement = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4).MediaRequirement;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var cancelled = await cache.GetOrPrepareAsync(
            imagePath,
            null,
            requirement,
            PreservationPolicy.BestEffort,
            SelectionIntent.UserComposition,
            cts.Token);
        Assert.False(cancelled.Succeeded);
        Assert.IsType<OperationCanceledException>(cancelled.Failure);

        var recovered = await cache.GetOrPrepareAsync(
            imagePath,
            null,
            requirement,
            PreservationPolicy.BestEffort,
            SelectionIntent.UserComposition,
            CancellationToken.None);
        Assert.True(recovered.Succeeded, recovered.Failure?.Message);
        Assert.NotNull(recovered.Bundle);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FRZ06_AppleJpgMov_ToHuawei_PreservesFreeBoxAndQuickTimeKeys()
    {
        using var ws = new Support.TestFixtureWorkspace();
        string imagePath = Sample("苹果-双文件.JPG");
        string videoPath = Sample("苹果-双文件.MOV");
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = ws.RootDirectory,
            OutputProfile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4)
        };

        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            imagePath, videoPath, "apple_to_huawei", 0, options, CancellationToken.None);
        Assert.True(outcome.IsSuccess, outcome.Details);
        string outputJpg = Assert.Single(outcome.CommittedOutputs, a => a.Role == "TargetLivePhoto").Path;
        byte[] outputBytes = await File.ReadAllBytesAsync(outputJpg);
        string ascii = Encoding.UTF8.GetString(outputBytes);
        Assert.Contains("com.openharmony.covertime", ascii, StringComparison.Ordinal);
        Assert.Contains("com.apple.quicktime.make", ascii, StringComparison.Ordinal);
        Assert.Contains("iPhone 16 Pro Max", ascii, StringComparison.Ordinal);
    }
}
