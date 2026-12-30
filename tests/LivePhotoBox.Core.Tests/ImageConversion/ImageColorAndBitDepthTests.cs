using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Interop;
using LivePhotoBox.Media;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

public sealed class ImageColorHighBitDepthTests
{
    private const long AppleP3JpegByteSize = 2_823_948;
    private const string AppleP3JpegSha256 = "998C82938748DE56C8A226B0B4C8984D2ED0EE04A2AB4EF436267CFB5B59D55F";
    private const string AppleP3JpegIccSha256 = "0FF6958F98684C61F6BBDCE1368DDEAF3873BAF84545BABA482E920D92A914C0";

    private const long HuaweiHeicByteSize = 6_816_675;
    private const string HuaweiHeicSha256 = "904E94CD37CC0336060409C07025C1341A5621EDA3AB53AE2840EE6613F5834A";
    private const string HuaweiHeicIccSha256 = "F429BCB7F1D7F38D69FB371272E2566B90AA0177B4121AFF63352F2A1CA2B840";

    private const long TenBitSyntheticHeicByteSize = 1_702;
    private const string TenBitSyntheticHeicSha256 = "0E8EEBEA257AB86A54F9D539415DDB71D35D9DD8D1A8100645759FADF096BBAE";

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task DirectSrgbNclxCanConvertWithoutDeletingItsColorMeaning()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = await CreateNclxOnlyPrimaryFixtureAsync(workspace);
        byte[] bytes = await File.ReadAllBytesAsync(source);
        var color = Assert.Single(ParseHeifPrimaryColorGraph(bytes).PrimaryColorProperties);
        Assert.Equal("NCLX", color.Kind);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(color.Box.BoxStart + 14, 2), 13);
        string fixture = workspace.AllocateFilePath("srgb", ".heic");
        await File.WriteAllBytesAsync(fixture, bytes);
        string before = Convert.ToHexString(SHA256.HashData(bytes));
        var actual = await NativeMediaService.DecodeHeicPrimaryAsync(fixture);
        Assert.Equal((byte)1, actual.HasNclx);
        Assert.Equal((ushort)13, actual.NclxTransfer);
        string outputDir = CreateTargetDirectory(workspace, "direct-srgb-output");
        var result = await ConvertAsync(CreateArtifact(fixture, ImageContainer.Heic), ImageContainer.Jpeg,
            outputDir, PreservationPolicy.BestEffort);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        using var decoded = new ImageMagick.MagickImage(result.OutputArtifact.Path);
        Assert.Equal(actual.Width, decoded.Width);
        Assert.Equal(actual.Height, decoded.Height);
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(fixture))));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R4_AppleP3JpegToHeic()
    {
        using var workspace = new TestFixtureWorkspace();
        R4Sample sample = LoadKnownRealSample("苹果-双文件.JPG", AppleP3JpegByteSize, AppleP3JpegSha256, AppleP3JpegIccSha256);
        await AssertSampleIdentityAsync(sample);
        string expectedIccSha = sample.ExpectedIccSha256!;
        string strictTarget = CreateTargetDirectory(workspace, "apple-p3-strict");
        AssertEmptyDirectory(strictTarget);

        ImageConversionResult strict = await ConvertAsync(
            CreateArtifact(sample.Path, ImageContainer.Jpeg), ImageContainer.Heic,
            strictTarget, PreservationPolicy.Strict);
        AssertNoPublishedOutput(strict, strictTarget);
        // Aligned with ImageConverter.cs:514 (BUG-5B-3 fix) & R1CollisionProductPathTests:
        // Strict bound-ordinary JPEG->HEIC rejects uncleaned Apple Live Photo metadata as PolicyRejection + Unsupported.
        Assert.Equal(ConversionFailureStage.PolicyRejection, strict.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.Unsupported, strict.ExecutionRecord.Truth.FailureCategory);

        string bestEffortRawTarget = CreateTargetDirectory(workspace, "apple-p3-best-effort-raw");
        ImageConversionResult rawBestEffort = await ConvertAsync(
            CreateArtifact(sample.Path, ImageContainer.Jpeg), ImageContainer.Heic,
            bestEffortRawTarget, PreservationPolicy.BestEffort);
        AssertNoPublishedOutput(rawBestEffort, bestEffortRawTarget);
        // Standalone ImageConverter enforces Source-to-Neutral cleaning before converting any live-bound image.
        Assert.Equal(ConversionFailureStage.PolicyRejection, rawBestEffort.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.Unsupported, rawBestEffort.ExecutionRecord.Truth.FailureCategory);

        using var neutralWs = new LivePhotoBox.Media.Workspace.MediaWorkspace();
        var cleanPrep = await new LivePhotoBox.Media.NeutralMediaService().TryCreateStandaloneImageBundleAsync(
            sample.Path, neutralWs,
            new MediaFormatRequirement { ImageContainer = ImageContainer.Jpeg, VideoContainer = VideoContainer.Unknown, VideoCodec = VideoCodec.Copy },
            PreservationPolicy.BestEffort, CancellationToken.None);
        Assert.True(cleanPrep.Succeeded, cleanPrep.Failure?.Message);
        Assert.NotNull(cleanPrep.Bundle?.PrimaryImage);

        string bestEffortTarget = CreateTargetDirectory(workspace, "apple-p3-best-effort");
        ImageConversionResult result = await ConvertAsync(
            CreateArtifact(cleanPrep.Bundle!.PrimaryImage.Path, ImageContainer.Jpeg), ImageContainer.Heic,
            bestEffortTarget, PreservationPolicy.BestEffort);

        AssertSuccessfulLossyIccCarriage(result, ImageContainer.Heic, PreservationOutcome.Preserved);
        Assert.NotNull(result.OutputArtifact);
        PreservationObservation outputColor = await NativeMediaService.CapturePreservationObservationAsync(
            result.OutputArtifact.Path, SourceProtocol.Unknown, ImageContainer.Heic);
        Assert.True(outputColor.HasIcc);
        Assert.False(outputColor.IccParseError);
        Assert.Equal(expectedIccSha, outputColor.IccSha256, ignoreCase: true);
        Assert.Equal(new[] { "ICC" }, ReadPrimaryColrKinds(await File.ReadAllBytesAsync(result.OutputArtifact.Path)));
        NativeHeicPrimaryDecodeInfo decoded = await NativeMediaService.DecodeHeicPrimaryAsync(result.OutputArtifact.Path);
        Assert.Equal((byte)1, decoded.HasIcc);
        Assert.Equal((byte)0, decoded.HasNclx);
        await AssertSampleIdentityAsync(sample);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task P5R4_UnprofiledJpegToHeic()
    {
        using var workspace = new TestFixtureWorkspace();
        string sourcePath = workspace.AllocateFilePath("unprofiled-sdr", ".jpg");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 64, 64))
        {
            var exif = new ImageMagick.ExifProfile();
            exif.SetValue(ImageMagick.ExifTag.Orientation, (ushort)1);
            image.SetProfile(exif);
            image.Orientation = ImageMagick.OrientationType.TopLeft;
            image.Write(sourcePath, ImageMagick.MagickFormat.Jpeg);
        }

        string sourceSha256 = await ComputeSha256Async(sourcePath);
        PreservationObservation sourceColor = await NativeMediaService.CapturePreservationObservationAsync(
            sourcePath, SourceProtocol.Unknown, ImageContainer.Jpeg);
        Assert.False(sourceColor.HasIcc);
        Assert.False(sourceColor.IccParseError);

        string strictTarget = CreateTargetDirectory(workspace, "unprofiled-jpeg-strict");
        AssertEmptyDirectory(strictTarget);

        ImageConversionResult strict = await ConvertAsync(
            CreateArtifact(sourcePath, ImageContainer.Jpeg), ImageContainer.Heic,
            strictTarget, PreservationPolicy.Strict);
        // Under P9R8 bound-ordinary JPEG->HEIC routing, a clean unprofiled SDR JPEG satisfies Strict
        // via NativeBoundImageConverter without inventing an ICC/NCLX color profile.
        Assert.True(strict.Success, strict.ErrorMessage);
        Assert.NotNull(strict.OutputArtifact);
        Assert.Equal(ConversionOperationKind.LossyReencode, strict.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionComponentOutcome.NotApplicable, strict.ExecutionRecord.Truth.ColorIcc);
        PreservationObservation strictColor = await NativeMediaService.CapturePreservationObservationAsync(
            strict.OutputArtifact.Path, SourceProtocol.Unknown, ImageContainer.Heic);
        Assert.False(strictColor.HasIcc);
        Assert.False(strictColor.IccParseError);
        Assert.Empty(ReadPrimaryColrKinds(await File.ReadAllBytesAsync(strict.OutputArtifact.Path)));

        string bestEffortTarget = CreateTargetDirectory(workspace, "unprofiled-jpeg-best-effort");
        ImageConversionResult result = await ConvertAsync(
            CreateArtifact(sourcePath, ImageContainer.Jpeg), ImageContainer.Heic,
            bestEffortTarget, PreservationPolicy.BestEffort);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionComponentOutcome.NotApplicable, result.ExecutionRecord.Truth.ColorIcc);
        Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        PreservationObservation outputColor = await NativeMediaService.CapturePreservationObservationAsync(
            result.OutputArtifact.Path, SourceProtocol.Unknown, ImageContainer.Heic);
        Assert.False(outputColor.HasIcc);
        Assert.False(outputColor.IccParseError);
        Assert.Empty(ReadPrimaryColrKinds(await File.ReadAllBytesAsync(result.OutputArtifact.Path)));
        Assert.Equal(sourceSha256, await ComputeSha256Async(sourcePath), ignoreCase: true);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P5R4_HuaweiHeicPrimaryToJpeg()
    {
        using var workspace = new TestFixtureWorkspace();
        R4Sample sample = LoadKnownRealSample("华为Mate80.heic", HuaweiHeicByteSize, HuaweiHeicSha256, HuaweiHeicIccSha256);
        await AssertSampleIdentityAsync(sample);
        string expectedIccSha = sample.ExpectedIccSha256!;
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sample.Path);
        SourceMediaFacts facts = inspected.Facts;
        Assert.Equal(ImageContainer.Heic, facts.PrimaryImage.Container);
        Assert.NotNull(facts.GainMap);
        Assert.True(facts.GainMap!.IsPresent);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, sample.Path, null, workspace);
        MediaArtifact primary = bundle.PrimaryImage;
        Assert.Equal(ImageContainer.Heic, primary.ImageContainer);
        Assert.Equal(facts.PrimaryImage.ByteOffset, primary.SourceOffset);
        Assert.Equal(facts.PrimaryImage.ByteLength, primary.ByteLength);
        Assert.Equal(await ComputeRangeSha256Async(sample.Path, facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength),
            primary.Sha256, ignoreCase: true);

        PreservationObservation sourceColor = await NativeMediaService.CapturePreservationObservationAsync(
            primary.Path, SourceProtocol.Unknown, ImageContainer.Heic);
        Assert.True(sourceColor.HasIcc);
        Assert.False(sourceColor.IccParseError);
        Assert.True(sourceColor.HasHeicGainMapSemantic);
        Assert.Equal(expectedIccSha, sourceColor.IccSha256, ignoreCase: true);

        // Ordinary R2 conversion without a GainMap binding must refuse to silently drop the ISO 21496-1 tmap GainMap.
        string strictTarget = CreateTargetDirectory(workspace, "huawei-primary-strict");
        AssertEmptyDirectory(strictTarget);
        ImageConversionResult strict = await ConvertAsync(
            primary, ImageContainer.Jpeg, strictTarget, PreservationPolicy.Strict);
        AssertNoPublishedOutput(strict, strictTarget);
        Assert.Equal(ConversionFailureStage.PolicyRejection, strict.ExecutionRecord.Truth.FailureStage);

        // Neutral pipeline routes 华为Mate80.heic through the bound HDR GainMap converter to UltraHDR JPEG while preserving exact P3 ICC.
        using var neutralWorkspace = new MediaWorkspace();
        NeutralMediaBundle neutral = await new NeutralMediaService().CreateNeutralBundleAsync(
            sample.Path, null, neutralWorkspace,
            new MediaFormatRequirement { ImageContainer = ImageContainer.Jpeg, VideoContainer = VideoContainer.Mp4 },
            PreservationPolicy.BestEffort);
        Assert.Equal(ImageContainer.Jpeg, neutral.PrimaryImage.ImageContainer);
        Assert.NotNull(neutral.HdrGainMapBinding);
        PreservationObservation outputColor = await NativeMediaService.CapturePreservationObservationAsync(
            neutral.PrimaryImage.Path, SourceProtocol.Unknown, ImageContainer.Jpeg);
        Assert.True(outputColor.HasIcc);
        Assert.False(outputColor.IccParseError);
        Assert.Equal(expectedIccSha, outputColor.IccSha256, ignoreCase: true);
        Assert.Equal(sample.Sha256, await ComputeSha256Async(sample.Path), ignoreCase: true);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task P5R4_TenBitHeicToJpeg()
    {
        using var workspace = new TestFixtureWorkspace();
        R4Sample sample = LoadTenBitSyntheticHeic();
        await AssertSampleIdentityAsync(sample);
        string samplePath = sample.Path;
        NativeHeicPrimaryDecodeInfo input = await NativeMediaService.DecodeHeicPrimaryAsync(samplePath);
        Assert.True(input.SourceBitDepth > 8);
        Assert.True(input.DecodedSignalBitDepth > 8);
        string strictTarget = CreateTargetDirectory(workspace, "ten-bit-jpeg-strict");
        string bestEffortTarget = CreateTargetDirectory(workspace, "ten-bit-jpeg-best-effort");
        AssertEmptyDirectory(strictTarget);
        AssertEmptyDirectory(bestEffortTarget);

        ImageConversionResult strict = await ConvertAsync(
            CreateArtifact(samplePath, ImageContainer.Heic), ImageContainer.Jpeg,
            strictTarget, PreservationPolicy.Strict);
        AssertNoPublishedOutput(strict, strictTarget);
        Assert.Equal(ConversionFailureStage.PolicyRejection, strict.ExecutionRecord.Truth.FailureStage);

        ImageConversionResult bestEffort = await ConvertAsync(
            CreateArtifact(samplePath, ImageContainer.Heic), ImageContainer.Jpeg,
            bestEffortTarget, PreservationPolicy.BestEffort);
        Assert.True(bestEffort.Success, bestEffort.ErrorMessage);
        Assert.Equal(ConversionOperationKind.LossyReencode, bestEffort.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(PreservationOutcome.PartiallyPreserved, bestEffort.ExecutionRecord.PreservationOutcome);
        Assert.Single(Directory.GetFiles(bestEffortTarget));
        using var decoded = new ImageMagick.MagickImage(bestEffort.OutputArtifact!.Path);
        Assert.Equal(ImageMagick.MagickFormat.Jpeg, decoded.Format);
        Assert.Equal(input.Width, decoded.Width);
        Assert.Equal(input.Height, decoded.Height);
        await AssertSampleIdentityAsync(sample);
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task P5R4_TenBitHeicPassthrough()
    {
        using var workspace = new TestFixtureWorkspace();
        R4Sample sample = LoadTenBitSyntheticHeic();
        await AssertSampleIdentityAsync(sample);
        string samplePath = sample.Path;
        NativeHeicPrimaryDecodeInfo input = await NativeMediaService.DecodeHeicPrimaryAsync(samplePath);
        Assert.True(input.SourceBitDepth > 8);
        string strictTarget = CreateTargetDirectory(workspace, "ten-bit-passthrough-strict");
        string bestEffortTarget = CreateTargetDirectory(workspace, "ten-bit-passthrough-best-effort");

        foreach ((PreservationPolicy policy, string target) in new[]
        {
            (PreservationPolicy.Strict, strictTarget),
            (PreservationPolicy.BestEffort, bestEffortTarget)
        })
        {
            ImageConversionResult result = await ConvertAsync(
                CreateArtifact(samplePath, ImageContainer.Heic), ImageContainer.Heic, target, policy);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.NotNull(result.OutputArtifact);
            Assert.Equal(ConversionOperationKind.Passthrough, result.ExecutionRecord.Truth.ActualOperationKind);
            Assert.False(result.ExecutionRecord.PixelReencoded);
            Assert.Equal(sample.Sha256, await ComputeSha256Async(result.OutputArtifact.Path), ignoreCase: true);
            NativeHeicPrimaryDecodeInfo output = await NativeMediaService.DecodeHeicPrimaryAsync(result.OutputArtifact.Path);
            Assert.True(output.SourceBitDepth > 8);
            Assert.Equal(input.SourceBitDepth, output.SourceBitDepth);
        }

        await AssertSampleIdentityAsync(sample);
    }

    [Fact]
    public async Task P5R4_TargetProfileTransformUnsupported()
    {
        using var workspace = new TestFixtureWorkspace();
        string[] publicRequestProperties = typeof(ImageConversionRequest)
            .GetProperties()
            .Select(property => property.Name)
            .ToArray();
        Assert.DoesNotContain(publicRequestProperties, name =>
            name.Contains("TargetProfile", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("TargetColorSpace", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("TargetBitDepth", StringComparison.OrdinalIgnoreCase));

        string fixturePath = await CreateNclxOnlyPrimaryFixtureAsync(workspace);
        NativeHeicPrimaryDecodeInfo fixtureFacts = await NativeMediaService.DecodeHeicPrimaryAsync(fixturePath);
        Assert.Equal(8u, fixtureFacts.SourceBitDepth);
        Assert.Equal((byte)1, fixtureFacts.HasNclx);
        Assert.Equal((byte)0, fixtureFacts.HasIcc);
        Assert.Equal(new[] { "NCLX" }, ReadPrimaryColrKinds(await File.ReadAllBytesAsync(fixturePath)));

        string target = CreateTargetDirectory(workspace, "nclx-only-no-transform");
        AssertEmptyDirectory(target);
        ImageConversionResult result = await ConvertAsync(
            CreateArtifact(fixturePath, ImageContainer.Heic), ImageContainer.Jpeg,
            target, PreservationPolicy.BestEffort);

        AssertNoPublishedOutput(result, target);
        Assert.Equal(ConversionOperationKind.Unsupported, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionFailureStage.PolicyRejection, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
    }

    [Fact]
    public async Task P5R4_AmbiguousColorMetadata()
    {
        using var workspace = new TestFixtureWorkspace();
        R4Sample sample = LoadKnownRealSample("华为Mate80.heic", HuaweiHeicByteSize, HuaweiHeicSha256, HuaweiHeicIccSha256);
        await AssertSampleIdentityAsync(sample);
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sample.Path);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, sample.Path, null, workspace);
        string neutralPrimaryHash = await ComputeSha256Async(bundle.PrimaryImage.Path);
        byte[] ambiguousBytes = DuplicatePrimaryColrAssociation(await File.ReadAllBytesAsync(bundle.PrimaryImage.Path));
        string ambiguousPath = workspace.AllocateFilePath("duplicate-primary-colr", ".heic");
        await File.WriteAllBytesAsync(ambiguousPath, ambiguousBytes);

        PreservationObservation observation = await NativeMediaService.CapturePreservationObservationAsync(
            ambiguousPath, SourceProtocol.Unknown, ImageContainer.Heic);
        Assert.True(observation.IccParseError);

        string target = CreateTargetDirectory(workspace, "ambiguous-color-output");
        AssertEmptyDirectory(target);
        ImageConversionResult result = await ConvertAsync(
            CreateArtifact(ambiguousPath, ImageContainer.Heic), ImageContainer.Jpeg,
            target, PreservationPolicy.BestEffort);
        AssertNoPublishedOutput(result, target);
        Assert.Equal(neutralPrimaryHash, await ComputeSha256Async(bundle.PrimaryImage.Path), ignoreCase: true);
        await AssertSampleIdentityAsync(sample);
    }

    private static async Task<ImageConversionResult> ConvertAsync(
        MediaArtifact source, ImageContainer target, string targetDirectory, PreservationPolicy policy) =>
        await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = source,
            TargetContainer = target,
            TargetDirectory = targetDirectory,
            Quality = 92,
            PreservationPolicy = policy
        });

    private static MediaArtifact CreateArtifact(string path, ImageContainer container) => new()
    {
        Path = path,
        Kind = MediaArtifactKind.PrimaryImage,
        MimeType = container == ImageContainer.Heic ? "image/heic" : "image/jpeg",
        ImageContainer = container,
        ImageCodec = container == ImageContainer.Heic ? ImageCodec.Hevc : ImageCodec.Jpeg,
        ByteLength = new FileInfo(path).Length
    };

    private static void AssertSuccessfulLossyIccCarriage(
        ImageConversionResult result,
        ImageContainer target,
        PreservationOutcome expectedOutcome = PreservationOutcome.PartiallyPreserved)
    {
        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.Equal(target, result.OutputArtifact.ImageContainer);
        Assert.True(result.ExecutionRecord.PixelReencoded);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.ImageCodec, result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.ColorIcc);
        Assert.Equal(expectedOutcome, result.ExecutionRecord.Truth.PreservationOutcome);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
    }

    private static void AssertNoPublishedOutput(ImageConversionResult result, string targetDirectory)
    {
        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Empty(Directory.EnumerateFileSystemEntries(targetDirectory));
    }

    private static void AssertEmptyDirectory(string path)
    {
        Directory.CreateDirectory(path);
        Assert.Empty(Directory.EnumerateFileSystemEntries(path));
    }

    private static string CreateTargetDirectory(TestFixtureWorkspace workspace, string scenario)
    {
        string path = Path.Combine(workspace.RootDirectory, scenario);
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task AssertSampleIdentityAsync(R4Sample sample)
    {
        var info = new FileInfo(sample.Path);
        Assert.True(info.Exists, $"Required color test RealSample is missing: {sample.Path}");
        Assert.Equal(sample.ByteSize, info.Length);
        Assert.Equal(sample.Sha256, await ComputeSha256Async(sample.Path), ignoreCase: true);
    }

    private static R4Sample LoadKnownRealSample(string filename, long byteSize, string sha256, string? expectedIccSha256) =>
        new(TestSampleResolver.ResolveSample(filename), byteSize, sha256, expectedIccSha256);

    private static R4Sample LoadTenBitSyntheticHeic() =>
        new(TestSampleResolver.ResolveSyntheticFixture("tenbit-main10-sdr.heic"),
            TenBitSyntheticHeicByteSize, TenBitSyntheticHeicSha256, null);

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static async Task<string> ComputeRangeSha256Async(string path, long offset, long length)
    {
        Assert.True(offset >= 0);
        Assert.True(length > 0);
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.InRange(offset, 0, stream.Length - 1);
        Assert.InRange(length, 1, stream.Length - offset);
        stream.Position = offset;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
            Assert.True(read > 0, "The inspected Huawei primary range ended unexpectedly.");
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<string> CreateNclxOnlyPrimaryFixtureAsync(TestFixtureWorkspace workspace)
    {
        // Real 华为Mate80.heic carries a genuine ISO/IEC 21496-1 tmap HDR GainMap,
        // so construct an actual 8-bit non-GainMap HEIC with a real embedded ICC colr
        // box and replace that ICC colr with an NCLX colr box.
        string seedJpeg = workspace.AllocateFilePath("nclx-seed", ".jpg");
        using (var img = new ImageMagick.MagickImage(ImageMagick.MagickColors.CornflowerBlue, 64, 64))
        {
            img.SetProfile(ImageMagick.ColorProfiles.SRGB);
            img.Format = ImageMagick.MagickFormat.Jpeg;
            img.Write(seedJpeg);
        }
        string seedHeic = workspace.AllocateFilePath("nclx-seed", ".heic");
        await NativeMediaService.ConvertImageAsync(seedJpeg, seedHeic, ImageContainer.Heic, quality: 92);
        NativeHeicPrimaryDecodeInfo sourceFacts = await NativeMediaService.DecodeHeicPrimaryAsync(seedHeic);
        Assert.Equal(8u, sourceFacts.SourceBitDepth);

        byte[] primaryBytes = await File.ReadAllBytesAsync(seedHeic);
        byte[] fixtureBytes = ReplacePrimaryIccWithNclx(primaryBytes);
        Assert.Equal(new[] { "NCLX" }, ReadPrimaryColrKinds(fixtureBytes));

        string fixturePath = workspace.AllocateFilePath("nclx-only-primary", ".heic");
        await File.WriteAllBytesAsync(fixturePath, fixtureBytes);
        return fixturePath;
    }

    private static byte[] ReplacePrimaryIccWithNclx(byte[] data)
    {
        HeifPrimaryColorGraph graph = ParseHeifPrimaryColorGraph(data);
        if (graph.PrimaryColorProperties.Count != 1 || graph.PrimaryColorProperties[0].Kind != "ICC")
            throw new InvalidDataException("The deterministic negative fixture source must have one primary ICC property.");

        PreservationTestHelpers.HeifBoxHeader iccBox = graph.PrimaryColorProperties[0].Box;
        byte[] nclxBox = CreateNclxColrBox();
        int freeBoxLength = iccBox.BoxLength - nclxBox.Length;
        if (freeBoxLength < 8)
            throw new InvalidDataException("The source ICC property does not leave enough space for a valid NCLX replacement.");

        int suffixStart = iccBox.BoxStart + iccBox.BoxLength;
        int suffixLength = graph.IpcoBox.BodyStart + graph.IpcoBox.BodyLength - suffixStart;
        int prefixLength = iccBox.BoxStart - graph.IpcoBox.BodyStart;
        byte[] freeBox = new byte[freeBoxLength];
        BinaryPrimitives.WriteUInt32BigEndian(freeBox.AsSpan(0, 4), checked((uint)freeBoxLength));
        "free"u8.CopyTo(freeBox.AsSpan(4, 4));

        byte[] replacementBody = new byte[graph.IpcoBox.BodyLength];
        Buffer.BlockCopy(data, graph.IpcoBox.BodyStart, replacementBody, 0, prefixLength);
        Buffer.BlockCopy(nclxBox, 0, replacementBody, prefixLength, nclxBox.Length);
        Buffer.BlockCopy(data, suffixStart, replacementBody, prefixLength + nclxBox.Length, suffixLength);
        Buffer.BlockCopy(freeBox, 0, replacementBody, prefixLength + nclxBox.Length + suffixLength, freeBox.Length);
        if (replacementBody.Length != graph.IpcoBox.BodyLength)
            throw new InvalidDataException("The negative fixture changed the HEIF property-container length.");

        byte[] result = (byte[])data.Clone();
        Buffer.BlockCopy(replacementBody, 0, result, graph.IpcoBox.BodyStart, replacementBody.Length);
        return result;
    }

    private static byte[] CreateNclxColrBox()
    {
        byte[] box = new byte[19];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), checked((uint)box.Length));
        "colr"u8.CopyTo(box.AsSpan(4, 4));
        "nclx"u8.CopyTo(box.AsSpan(8, 4));
        BinaryPrimitives.WriteUInt16BigEndian(box.AsSpan(12, 2), 1); // BT.709 primaries
        BinaryPrimitives.WriteUInt16BigEndian(box.AsSpan(14, 2), 1); // BT.709 transfer
        BinaryPrimitives.WriteUInt16BigEndian(box.AsSpan(16, 2), 1); // BT.709 matrix
        box[18] = 0; // limited range; reserved bits are zero
        return box;
    }

    private static IReadOnlyList<string> ReadPrimaryColrKinds(byte[] data) =>
        ParseHeifPrimaryColorGraph(data).PrimaryColorProperties.Select(property => property.Kind).ToArray();

    private static HeifPrimaryColorGraph ParseHeifPrimaryColorGraph(byte[] data)
    {
        List<PreservationTestHelpers.HeifBoxHeader> top = PreservationTestHelpers.ParseSequentialBoxes(data, 0, data.Length)
            ?? throw new InvalidDataException("Could not parse HEIF top-level boxes.");
        PreservationTestHelpers.HeifBoxHeader meta = top.Single(box => box.Type == "meta");
        List<PreservationTestHelpers.HeifBoxHeader> metaChildren = PreservationTestHelpers.ParseSequentialBoxes(
            data, meta.BodyStart + 4, meta.BodyLength - 4)
            ?? throw new InvalidDataException("Could not parse HEIF meta children.");
        PreservationTestHelpers.HeifBoxHeader iprp = metaChildren.Single(box => box.Type == "iprp");
        List<PreservationTestHelpers.HeifBoxHeader> iprpChildren = PreservationTestHelpers.ParseSequentialBoxes(
            data, iprp.BodyStart, iprp.BodyLength)
            ?? throw new InvalidDataException("Could not parse HEIF iprp children.");
        PreservationTestHelpers.HeifBoxHeader ipco = iprpChildren.Single(box => box.Type == "ipco");
        PreservationTestHelpers.HeifBoxHeader ipma = iprpChildren.Single(box => box.Type == "ipma");
        List<PreservationTestHelpers.HeifBoxHeader> properties = PreservationTestHelpers.ParseSequentialBoxes(
            data, ipco.BodyStart, ipco.BodyLength)
            ?? throw new InvalidDataException("Could not parse HEIF ipco properties.");
        uint primaryId = PreservationTestHelpers.ExtractHeicPrimaryItemId(data)
            ?? throw new InvalidDataException("Could not resolve HEIF pitm primary item id.");

        var colorKinds = new Dictionary<int, (string Kind, PreservationTestHelpers.HeifBoxHeader Box)>();
        for (int index = 0; index < properties.Count; index++)
        {
            PreservationTestHelpers.HeifBoxHeader property = properties[index];
            if (property.Type != "colr") continue;
            if (property.BodyLength < 4)
                throw new InvalidDataException("HEIF colr property has a truncated color type.");
            ReadOnlySpan<byte> colorType = data.AsSpan(property.BodyStart, 4);
            string kind = colorType.SequenceEqual("prof"u8) || colorType.SequenceEqual("rICC"u8)
                ? "ICC"
                : colorType.SequenceEqual("nclx"u8) ? "NCLX" : "OTHER";
            colorKinds.Add(index + 1, (kind, property));
        }

        if (ipma.BodyLength < 8) throw new InvalidDataException("HEIF ipma box is truncated.");
        byte version = data[ipma.BodyStart];
        int flags = (data[ipma.BodyStart + 1] << 16) | (data[ipma.BodyStart + 2] << 8) | data[ipma.BodyStart + 3];
        if (version > 1 || (flags & ~1) != 0)
            throw new InvalidDataException("HEIF ipma version or flags are unsupported by the structural test reader.");
        bool wide = (flags & 1) != 0;
        int position = ipma.BodyStart + 4;
        int end = ipma.BodyStart + ipma.BodyLength;
        if (position + 4 > end) throw new InvalidDataException("HEIF ipma entry count is truncated.");
        uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
        position += 4;
        var primaryColors = new List<PrimaryColorProperty>();

        for (uint entry = 0; entry < entryCount; entry++)
        {
            int itemIdWidth = version == 0 ? 2 : 4;
            if (position + itemIdWidth + 1 > end) throw new InvalidDataException("HEIF ipma item entry is truncated.");
            uint itemId = version == 0
                ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position, 2))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position, 4));
            position += itemIdWidth;
            byte associationCount = data[position++];
            for (int association = 0; association < associationCount; association++)
            {
                int width = wide ? 2 : 1;
                if (position + width > end) throw new InvalidDataException("HEIF ipma property association is truncated.");
                int raw = wide
                    ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(position, 2))
                    : data[position];
                position += width;
                int propertyIndex = wide ? raw & 0x7FFF : raw & 0x7F;
                if (propertyIndex == 0) continue;
                if (propertyIndex > properties.Count)
                    throw new InvalidDataException("HEIF ipma refers to a property outside ipco.");
                if (itemId == primaryId && colorKinds.TryGetValue(propertyIndex, out var color))
                    primaryColors.Add(new PrimaryColorProperty(color.Kind, color.Box));
            }
        }
        if (position != end) throw new InvalidDataException("HEIF ipma has trailing bytes.");
        return new HeifPrimaryColorGraph(ipco, primaryColors);
    }

    private static byte[] DuplicatePrimaryColrAssociation(byte[] data)
    {
        List<PreservationTestHelpers.HeifBoxHeader> top =
            PreservationTestHelpers.ParseSequentialBoxes(data, 0, data.Length)
            ?? throw new InvalidDataException("Could not parse the neutral HEIF primary's top-level boxes.");
        PreservationTestHelpers.HeifBoxHeader meta = top.Single(box => box.Type == "meta");
        List<PreservationTestHelpers.HeifBoxHeader> metaChildren =
            PreservationTestHelpers.ParseSequentialBoxes(data, meta.BodyStart + 4, meta.BodyLength - 4)
            ?? throw new InvalidDataException("Could not parse the neutral HEIF meta box.");
        PreservationTestHelpers.HeifBoxHeader iprp = metaChildren.Single(box => box.Type == "iprp");
        List<PreservationTestHelpers.HeifBoxHeader> iprpChildren =
            PreservationTestHelpers.ParseSequentialBoxes(data, iprp.BodyStart, iprp.BodyLength)
            ?? throw new InvalidDataException("Could not parse the neutral HEIF iprp box.");
        PreservationTestHelpers.HeifBoxHeader ipco = iprpChildren.Single(box => box.Type == "ipco");
        PreservationTestHelpers.HeifBoxHeader ipma = iprpChildren.Single(box => box.Type == "ipma");
        List<PreservationTestHelpers.HeifBoxHeader> properties =
            PreservationTestHelpers.ParseSequentialBoxes(data, ipco.BodyStart, ipco.BodyLength)
            ?? throw new InvalidDataException("Could not parse the neutral HEIF ipco box.");
        int colorPropertyIndex = properties
            .Select((property, index) => (property, index: index + 1))
            .Where(entry => entry.property.Type == "colr")
            .Where(entry => IsIccColorProperty(data, entry.property))
            .Select(entry => entry.index)
            .Single();
        uint primaryId = PreservationTestHelpers.ExtractHeicPrimaryItemId(data)
            ?? throw new InvalidDataException("Could not resolve the neutral HEIF primary item id.");

        byte version = data[ipma.BodyStart];
        int flags = (data[ipma.BodyStart + 1] << 16) | (data[ipma.BodyStart + 2] << 8) | data[ipma.BodyStart + 3];
        bool wide = (flags & 1) != 0;
        int p = ipma.BodyStart + 4;
        uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
        p += 4;
        int replacementOffset = -1;
        int replacementValue = -1;
        bool replacementWide = false;

        for (uint entry = 0; entry < entryCount; entry++)
        {
            uint itemId = version < 1
                ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            p += version < 1 ? 2 : 4;
            byte associationCount = data[p++];
            for (int association = 0; association < associationCount; association++)
            {
                int raw;
                int rawOffset = p;
                if (wide)
                {
                    raw = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                    p += 2;
                }
                else
                {
                    raw = data[p++];
                }

                if (itemId != primaryId) continue;
                int propertyIndex = wide ? raw & 0x7FFF : raw & 0x7F;
                if (propertyIndex == 0 || propertyIndex == colorPropertyIndex) continue;
                string propertyType = properties[propertyIndex - 1].Type;
                if (propertyType is "pasp" or "clap" or "irot" or "imir" or "pixi")
                {
                    replacementOffset = rawOffset;
                    replacementValue = raw;
                    replacementWide = wide;
                    break;
                }
                if (replacementOffset < 0 && propertyType is not "ispe" and not "hvcC" and not "auxC")
                {
                    replacementOffset = rawOffset;
                    replacementValue = raw;
                    replacementWide = wide;
                }
            }
            if (replacementOffset >= 0 && replacementValue >= 0 && itemId == primaryId) break;
        }

        if (replacementOffset < 0 || replacementValue < 0)
            throw new InvalidDataException("No replaceable primary property association was available for the duplicate-colr adversarial fixture.");

        byte[] mutated = (byte[])data.Clone();
        if (replacementWide)
        {
            ushort raw = (ushort)((replacementValue & 0x8000) | colorPropertyIndex);
            BinaryPrimitives.WriteUInt16BigEndian(mutated.AsSpan(replacementOffset, 2), raw);
        }
        else
        {
            mutated[replacementOffset] = (byte)((replacementValue & 0x80) | colorPropertyIndex);
        }
        return mutated;
    }

    private static bool IsIccColorProperty(byte[] data, PreservationTestHelpers.HeifBoxHeader property)
    {
        int payload = property.BodyStart;
        if (property.BodyLength < 4) return false;
        return data.AsSpan(payload, 4).SequenceEqual("rICC"u8) ||
            data.AsSpan(payload, 4).SequenceEqual("prof"u8);
    }

    private sealed record R4Sample(string Path, long ByteSize, string Sha256, string? ExpectedIccSha256);
    private sealed record PrimaryColorProperty(
        string Kind, PreservationTestHelpers.HeifBoxHeader Box);
    private sealed record HeifPrimaryColorGraph(
        PreservationTestHelpers.HeifBoxHeader IpcoBox, IReadOnlyList<PrimaryColorProperty> PrimaryColorProperties);
}
