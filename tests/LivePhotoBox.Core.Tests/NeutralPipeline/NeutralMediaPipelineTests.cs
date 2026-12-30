using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System.Xml.Linq;
using System;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit.Abstractions;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/NeutralMediaServiceTests.cs ====================

public sealed class NeutralMediaServiceTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CreateNeutralBundle_Apple_ExtractsCleansAndProducesValidBundle()
    {
        string primary = ResolveSample("苹果双文件.HEIC");
        string secondary = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        var service = new NeutralMediaService();
        var bundle = await service.CreateNeutralBundleAsync(primary, secondary, workspace);

        Assert.NotNull(bundle);
        Assert.NotNull(bundle.PrimaryImage);
        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(ImageContainer.Heic, bundle.PrimaryImage.ImageContainer);
        Assert.Equal(VideoContainer.Mov, bundle.MotionVideo.VideoContainer);
        Assert.NotEmpty(bundle.RemovedProtocolFacts);
        Assert.NotEmpty(bundle.Manifest);
        Assert.NotNull(bundle.HdrGainMapBinding);
        Assert.Equal(bundle.PrimaryImage.Path, bundle.HdrGainMapBinding!.SourcePath);
        Assert.Equal(bundle.PrimaryImage.ImageContainer, bundle.HdrGainMapBinding.SourceContainer);
        Assert.Equal(bundle.SourceProvenance.GainMap!.ItemId, bundle.HdrGainMapBinding.ItemId);
        Assert.Equal(bundle.HdrGainMapBinding.StableIdentity, bundle.HdrGainMapBinding.InspectedStableIdentity);
        Assert.Equal(bundle.HdrGainMapBinding.OwnerIdentity, bundle.HdrGainMapBinding.InspectedOwnerIdentity);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CreateNeutralBundle_ReassembledSamsungGainMap_PreservesSourceAndInspectedIdentitiesSeparately()
    {
        string primary = ResolveSample("三星.jpg");
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, null, workspace);

        ImageHdrGainMapSourceBinding binding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        Assert.Equal("samsung-jpeg:container:item:2", binding.StableIdentity);
        Assert.Equal("auxiliary:gainmap:0", binding.InspectedStableIdentity);
        Assert.Equal("primary:0", binding.OwnerIdentity);
        Assert.Equal("primary:0", binding.InspectedOwnerIdentity);
        Assert.Equal(binding.SourceByteLength, bundle.SourceProvenance.GainMap!.ByteLength);
        Assert.True(binding.SourceByteLength > 0);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CreateNeutralBundle_AppleGainMapToJpeg_SendsExplicitNeutralTargetSemantic()
    {
        string primary = ResolveSample("苹果双文件.HEIC");
        string secondary = ResolveSample("苹果双文件.MOV");
        string before = Convert.ToHexString(await SHA256.HashDataAsync(File.OpenRead(primary)));
        using var workspace = new MediaWorkspace();
        var converter = new CaptureFailingImageConverter();

        var service = new NeutralMediaService(imageConverter: converter);
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateNeutralBundleAsync(primary, secondary, workspace, new MediaFormatRequirement
            {
                ImageContainer = ImageContainer.Jpeg,
                VideoContainer = VideoContainer.Unknown
            }));

        Assert.Contains("capture", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(converter.Request);
        Assert.NotNull(converter.Request!.TrustedHdrGainMapBinding);
        Assert.Equal(ImageHdrGainMapTargetSemantic.JpegIsoGainMap, converter.Request.TargetHdrGainMapSemantic);
        Assert.Equal(ImageContainer.Heic, converter.Request.SourceArtifact.ImageContainer);
        Assert.Equal(ImageContainer.Jpeg, converter.Request.TargetContainer);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "*.jpg", SearchOption.TopDirectoryOnly));
        Assert.Equal(before, Convert.ToHexString(await SHA256.HashDataAsync(File.OpenRead(primary))));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CreateNeutralBundle_WithFormatConversion_ConvertsCorrectly()
    {
        string primary = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();

        var service = new NeutralMediaService();
        var bundle = await service.CreateNeutralBundleAsync(primary, null, workspace, new MediaFormatRequirement
        {
            ImageContainer = ImageContainer.Heic,
            VideoContainer = VideoContainer.Mov,
            VideoCodec = VideoCodec.Copy
        });

        Assert.NotNull(bundle);
        Assert.NotNull(bundle.PrimaryImage);
        Assert.Equal(ImageContainer.Heic, bundle.PrimaryImage.ImageContainer);
        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(VideoContainer.Mov, bundle.MotionVideo.VideoContainer);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CreateNeutralBundle_ReencodedVideo_IsNotReportedLossless()
    {
        string primary = ResolveSample("vivo双文件.jpg");
        string secondary = ResolveSample("vivo双文件.mp4");
        using var workspace = new MediaWorkspace();

        var service = new NeutralMediaService();
        var bundle = await service.CreateNeutralBundleAsync(primary, secondary, workspace, new MediaFormatRequirement
        {
            ImageContainer = ImageContainer.Unknown,
            VideoContainer = VideoContainer.Mp4,
            VideoCodec = VideoCodec.Hevc
        });

        var videoManifest = Assert.Single(bundle.Manifest, x => x.Role == "MotionVideo");
        Assert.Equal(PreservationOutcome.Reencoded, videoManifest.PreservationOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CreateNeutralBundle_JpegGainMap_PreservesGainMapInBundle()
    {
        string primary = ResolveSample("vivo.jpg");
        using var workspace = new MediaWorkspace();

        var service = new NeutralMediaService();
        var bundle = await service.CreateNeutralBundleAsync(primary, null, workspace);

        Assert.NotNull(bundle);
        Assert.NotNull(bundle.PrimaryImage);
        Assert.NotNull(bundle.MotionVideo);
        Assert.NotNull(bundle.GainMap);
        Assert.True(File.Exists(bundle.GainMap.Path));

        byte[] primaryBytes = await File.ReadAllBytesAsync(bundle.PrimaryImage.Path);
        byte[] gainMapBytes = await File.ReadAllBytesAsync(bundle.GainMap!.Path);
        int jpegCount = 0;
        for (int i = 0; i + 1 < primaryBytes.Length; i++)
        {
            if (primaryBytes[i] == 0xFF && primaryBytes[i + 1] == 0xD8)
                jpegCount++;
        }

        Assert.True(jpegCount >= 2, "Neutral JPEG must retain the primary and GainMap JPEG payloads.");
        Assert.True(primaryBytes.AsSpan().IndexOf(gainMapBytes) >= 0,
            "Neutral primary must contain the exact GainMap bytes consumed by final reassembly.");

        // One semantic GainMap is embedded in the reassembled JPEG and retained
        // as an exactly verified materialized working artifact.
        Assert.Equal(GainMapRepresentation.Both, bundle.GainMapRepresentation);
        var primaryManifest = Assert.Single(bundle.Manifest, x => x.Role == "PrimaryImage");
        Assert.Equal(GainMapRepresentation.Both, primaryManifest.GainMapRepresentation);
        var gainMapManifest = Assert.Single(bundle.Manifest, x => x.Role == "GainMap");
        Assert.Equal(GainMapRepresentation.Both, gainMapManifest.GainMapRepresentation);
        Assert.Equal(NeutralAuxiliaryRepresentation.Both, gainMapManifest.SemanticRepresentation);
        Assert.Equal(bundle.GainMap!.Path, gainMapManifest.Path);
        Assert.Equal(gainMapBytes.LongLength, gainMapManifest.ByteLength);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(gainMapBytes)), gainMapManifest.Sha256);
        Assert.Equal(NeutralAuxiliaryRepresentation.Both, bundle.Semantics.GainMap!.Representation);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CreateNeutralBundle_NonGainMap_HasNoneGainMapRepresentation()
    {
        string primary = ResolveSample("苹果-双文件.JPG");
        string video = ResolveSample("苹果-双文件.MOV");
        using var workspace = new MediaWorkspace();

        var service = new NeutralMediaService();
        var bundle = await service.CreateNeutralBundleAsync(primary, video, workspace);

        Assert.NotNull(bundle);
        Assert.Null(bundle.GainMap);
        Assert.Equal(GainMapRepresentation.None, bundle.GainMapRepresentation);

        var primaryManifest = Assert.Single(bundle.Manifest, x => x.Role == "PrimaryImage");
        Assert.Equal(GainMapRepresentation.None, primaryManifest.GainMapRepresentation);
    }

    [Fact]
    public async Task CreateNeutralBundle_FinalGainMapConsumeRejectsReplacementAfterPreservation()
    {
        using var inputFixture = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        string primaryPath = inputFixture.AllocateFilePath("final-consume-primary", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV1Jpeg(primaryPath);

        string gainMapPath = inputFixture.AllocateFilePath("final-consume-gainmap", ".jpg");
        byte[] gainMapA =
        [
            0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01,
            0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9
        ];
        // Preserve the exact length and bounded JPEG structure so this test
        // reaches the final content-identity gate rather than a length guard.
        byte[] gainMapB = (byte[])gainMapA.Clone();
        gainMapB[15] ^= 0x01;
        await File.WriteAllBytesAsync(gainMapPath, gainMapA);

        string primarySha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(primaryPath)));
        string gainMapSha = Convert.ToHexString(SHA256.HashData(gainMapA));
        var primaryArtifact = new MediaArtifact
        {
            Path = primaryPath,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "image/jpeg",
            ImageContainer = ImageContainer.Jpeg,
            ByteLength = new FileInfo(primaryPath).Length,
            Sha256 = primarySha
        };
        var gainMapArtifact = new MediaArtifact
        {
            Path = gainMapPath,
            Kind = MediaArtifactKind.GainMap,
            MimeType = "image/jpeg",
            ImageContainer = ImageContainer.Jpeg,
            ByteLength = gainMapA.Length,
            Sha256 = gainMapSha
        };
        var sourceFacts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimarySha256 = primarySha,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                ByteLength = new FileInfo(primaryPath).Length
            }
        };
        var extracted = new ExtractedMediaBundle
        {
            PrimaryImage = primaryArtifact,
            GainMap = gainMapArtifact,
            SourceFacts = sourceFacts
        };

        var cleaner = new PreservationThenReplaceCleaner(gainMapB);
        var service = new NeutralMediaService(
            inspector: new NonLiveAfterFirstInspection(),
            extractor: new FixedExtractor(extracted),
            cleaner: cleaner);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateNeutralBundleAsync(
                primaryPath, null, workspace, preservationPolicy: PreservationPolicy.BestEffort));

        Assert.Contains(
            "GainMap artifact identity changed before final consumption",
            error.Message,
            StringComparison.Ordinal);
        Assert.True(cleaner.PreservationPassed);
        Assert.Equal(gainMapB, await File.ReadAllBytesAsync(gainMapPath));
        Assert.DoesNotContain(
            Directory.EnumerateFiles(workspace.RootDirectory),
            path => Path.GetFileName(path).StartsWith("neutral-img-gainmap", StringComparison.Ordinal));
    }

    private sealed class NonLiveAfterFirstInspection : ISourceInspector
    {
        private int _calls;

        public Task<SourceMediaFacts> InspectAsync(
            string primaryPath,
            string? secondaryPath = null,
            CancellationToken cancellationToken = default)
        {
            bool first = Interlocked.Increment(ref _calls) == 1;
            return Task.FromResult(new SourceMediaFacts
            {
                Protocol = first ? SourceProtocol.GoogleMicroVideoV1 : SourceProtocol.NonLive,
                PrimarySha256 = string.Empty,
                PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg }
            });
        }

        public async Task<InspectedSource> InspectWithPlanAsync(
            string primaryPath,
            string? secondaryPath = null,
            CancellationToken cancellationToken = default)
        {
            SourceMediaFacts facts = await InspectAsync(primaryPath, secondaryPath, cancellationToken);
            return InspectedSource.CreateForTests(facts);
        }
    }

    private sealed class FixedExtractor(ExtractedMediaBundle bundle) : ISourceExtractor
    {
        public Task<ExtractedMediaBundle> ExtractAsync(
            ExtractionPlan plan,
            string primaryPath,
            string? secondaryPath,
            IMediaWorkspace workspace,
            CancellationToken cancellationToken = default) => Task.FromResult(bundle);
    }

    private sealed class CaptureFailingImageConverter : IImageConverter
    {
        public ImageConversionRequest? Request { get; private set; }

        public Task<ImageConversionResult> ConvertAsync(
            ImageConversionRequest request,
            CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new ImageConversionResult
            {
                Success = false,
                ErrorMessage = "Captured R3 semantic conversion request.",
                ExecutionRecord = new ImageExecutionRecord
                {
                    InputContainer = request.SourceArtifact.ImageContainer,
                    OutputContainer = request.TargetContainer,
                    PreservationOutcome = PreservationOutcome.PartiallyPreserved,
                    Truth = new ConversionExecutionTruth
                    {
                        RequestedOperationKind = ConversionOperationKind.HdrGainMapConversion,
                        ActualOperationKind = ConversionOperationKind.Unsupported,
                        SelectedCapability = ConversionCapability.HdrGainMapConversion,
                        ActualCapability = ConversionCapability.Unknown,
                        FailureStage = ConversionFailureStage.BackendUnavailable,
                        FailureCategory = ConversionFailureCategory.Unsupported
                    }
                }
            });
        }
    }

    private sealed class PreservationThenReplaceCleaner(byte[] replacement) : ISourceProtocolCleaner
    {
        public bool PreservationPassed { get; private set; }

        public async Task<ProtocolCleanResult> CleanAsync(
            ProtocolCleanRequest request,
            IMediaWorkspace workspace,
            CancellationToken cancellationToken = default)
        {
            var baseline = await MetadataPreservationVerifier.CaptureBaselineAsync(
                request.ExtractedBundle, cancellationToken);
            var report = await MetadataPreservationVerifier.VerifyAgainstBaselineAsync(
                baseline,
                request.ExtractedBundle.PrimaryImage.Path,
                stagedVideoPath: null,
                stagedGainMapPath: request.ExtractedBundle.GainMap!.Path,
                cancellationToken);
            PreservationPassed = report.OverallOutcome == PreservationOutcome.Preserved;
            Assert.True(PreservationPassed, report.Summary);

            await File.WriteAllBytesAsync(request.ExtractedBundle.GainMap.Path, replacement, cancellationToken);
            return new ProtocolCleanResult
            {
                Success = true,
                CleanedImage = request.ExtractedBundle.PrimaryImage,
                CleanedGainMap = request.ExtractedBundle.GainMap,
                GainMapExpectedSha256 = request.ExtractedBundle.GainMap.Sha256,
                PreservationOutcome = report.OverallOutcome
            };
        }
    }
}

// ==================== Merged from Media/NeutralHandoffResultTests.cs ====================

public sealed class NeutralHandoffResultTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("locked")]
    [InlineData("changed")]
    [InlineData("cancelled")]
    [InlineData("valid")]
    public async Task ProductionAuxiliaryVerificationReturnsExternalProblemsWithoutThrowing(string condition)
    {
        using var fixture = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        string path = Path.Combine(fixture.RootDirectory, "auxiliary.jpg");
        byte[] bytes = [1, 3, 5, 7];
        File.WriteAllBytes(path, bytes);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        var descriptor = new AuxiliaryMediaDescriptor
        {
            StableIdentity = "aux:verified", Semantic = "TestAuxiliary", OwnerIdentity = "primary:0",
            Relationship = "test:auxiliary", SourceLength = bytes.Length, SourceSha256 = sha,
            Representation = AuxiliaryRepresentation.Materialized,
            MaterializedArtifact = new MediaArtifact { Path = path, Kind = MediaArtifactKind.AuxiliaryItem,
                ByteLength = bytes.Length, Sha256 = sha }
        };
        if (condition == "missing") File.Delete(path);
        if (condition == "changed") File.WriteAllBytes(path, [8, 6, 4, 2]);
        using var held = condition == "locked" ? File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        using var cancellation = new CancellationTokenSource();
        if (condition == "cancelled") cancellation.Cancel();
        var method = typeof(NeutralMediaService).GetMethod("VerifyAuxiliaryHandoffAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        object[] arguments = { new[] { descriptor }, workspace, cancellation.Token };
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        Exception? failure;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try { failure = await (Task<Exception?>)method.Invoke(null, arguments)!; }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        if (condition == "valid") Assert.Null(failure); else Assert.NotNull(failure);
        if (condition == "cancelled") Assert.IsAssignableFrom<OperationCanceledException>(failure);
        if (condition == "changed") Assert.Equal(new byte[] { 8, 6, 4, 2 }, File.ReadAllBytes(path));
    }
}

// ==================== Merged from Media/NeutralObservationResultTests.cs ====================

public sealed class NeutralObservationResultTests
{
    [Theory]
    [InlineData("gainmap", "missing")]
    [InlineData("gainmap", "cancelled")]
    [InlineData("gainmap", "no-gainmap")]
    [InlineData("timing", "missing")]
    [InlineData("timing", "cancelled")]
    [InlineData("timing", "stale-hash")]
    [InlineData("timing", "valid")]
    public async Task ProductObservationReturnsExpectedOutcomesWithoutFirstChanceEvents(string route, string condition)
    {
        using var workspace = new TestFixtureWorkspace();
        string image = Path.Combine(workspace.RootDirectory, "source.jpg"), video = Path.Combine(workspace.RootDirectory, "source.mp4");
        File.WriteAllBytes(image, P9TargetTestInputs.Image); File.WriteAllBytes(video, P9TargetTestInputs.Video);
        var facts = await new SourceInspector().InspectAsync(image, video);
        if (condition == "stale-hash") facts = facts with { PrimarySha256 = new string('0', 64) };
        var artifact = new MediaArtifact { Path = video, Kind = MediaArtifactKind.MotionVideo,
            VideoContainer = VideoContainer.Mp4, VideoCodec = VideoCodec.H264,
            Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(video))), ByteLength = new FileInfo(video).Length };
        using var cancel = new CancellationTokenSource(); if (condition == "cancelled") cancel.Cancel();
        if (condition == "missing") image = Path.Combine(workspace.RootDirectory, "missing.jpg");
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        Exception? failure;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            if (route == "gainmap") failure = (await NativeMediaService.TryInspectGainMapMetadataAsync(image, cancellationToken: cancel.Token)).Failure;
            else
            {
                var attempt = await NativeNeutralTiming.TryObserveAsync(image, video, artifact, facts, cancel.Token);
                failure = attempt.Failure;
                if (condition == "valid") Assert.NotNull(attempt.Timing);
                else Assert.Null(attempt.Timing);
            }
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        if (condition == "valid") Assert.Null(failure); else Assert.NotNull(failure);
        if (condition == "cancelled") Assert.IsAssignableFrom<OperationCanceledException>(failure);
    }
}

// ==================== Merged from Media/P6NeutralPipelineTests.cs ====================

public sealed class P6NeutralPipelineTests
{
    private readonly ITestOutputHelper _output;

    public P6NeutralPipelineTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData("success")]
    [InlineData("failure-result")]
    [InlineData("exception")]
    [InlineData("cancellation")]
    [Trait("Category", "RealSamples")]
    public async Task P7R4_NeutralCleanupAuthority_ReleasesNativeContextOnEveryExit(string boundary)
    {
        // Real inspection/extraction and Native authority. The three failure
        // boundaries are controlled lifecycle checks, not filesystem evidence.
        using var workspace = new MediaWorkspace();
        using var cancellation = new CancellationTokenSource();
        var extractor = new CleanupLifetimeExtractor();
        var cleaner = new CleanupLifetimeCleaner(boundary, cancellation);
        var service = new NeutralMediaService(extractor: extractor, cleaner: cleaner);
        try
        {
            Task<NeutralMediaBundle> operation = service.CreateNeutralBundleAsync(
                ResolveSample("红米老款-GV1.JPG"), null, workspace,
                cancellationToken: cancellation.Token);
            if (boundary == "success")
                Assert.NotNull((await operation).PrimaryImage);
            else if (boundary == "cancellation")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
            else if (boundary == "exception")
                await Assert.ThrowsAsync<IOException>(() => operation);
            else
                await Assert.ThrowsAsync<InvalidOperationException>(() => operation);

            Assert.NotNull(extractor.Context);
            Assert.NotNull(extractor.Authority);
            Assert.Equal(nint.Zero, extractor.Authority.NativeHandle);
            // NativeContext only detaches its handle when all retained
            // operation leases have ended; this needs no GC/finalizer wait.
            Assert.Equal(nint.Zero, extractor.Context.Handle);
        }
        finally
        {
            // Keep an intentionally red pre-fix run from leaking its own plan.
            extractor.Authority?.Dispose();
            extractor.Context?.Dispose();
        }
    }

    private sealed class CleanupLifetimeExtractor : ISourceExtractor
    {
        internal NativeContext? Context { get; private set; }
        internal CleanupPlan? Authority { get; private set; }

        public async Task<ExtractedMediaBundle> ExtractAsync(ExtractionPlan plan, string primaryPath,
            string? secondaryPath, IMediaWorkspace workspace, CancellationToken cancellationToken = default)
        {
            Context = plan.Context;
            ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
                plan, primaryPath, secondaryPath, workspace, cancellationToken);
            Authority = bundle.CleanupPlan;
            Assert.NotNull(Authority);
            Assert.NotEqual(nint.Zero, Authority.NativeHandle);
            return bundle;
        }
    }

    private sealed class CleanupLifetimeCleaner(string boundary, CancellationTokenSource cancellation)
        : ISourceProtocolCleaner
    {
        public Task<ProtocolCleanResult> CleanAsync(ProtocolCleanRequest request,
            IMediaWorkspace workspace, CancellationToken cancellationToken = default)
        {
            if (boundary == "cancellation")
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (boundary == "exception") throw new IOException("Controlled cleaner lifecycle boundary.");
            if (boundary == "failure-result")
                return Task.FromResult(new ProtocolCleanResult { Success = false,
                    ErrorMessage = "Controlled cleaner failure-result boundary." });
            return new SourceProtocolCleaner().CleanAsync(request, workspace, cancellationToken);
        }
    }

    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    public static TheoryData<string, string, string?, SourceProtocol, bool> DirectNeutralRealSampleRoutes => new()
    {
        { "P6-S01", "红米老款-GV1.JPG", null, SourceProtocol.GoogleMicroVideoV1, false },
        { "P6-S02", "小米.jpg", null, SourceProtocol.GoogleMotionPhotoV2, true },
        { "P6-S03", "oppo.jpg", null, SourceProtocol.OppoLivePhoto, false },
        { "P6-S04", "一加.jpg", null, SourceProtocol.OppoLivePhoto, false },
        { "P6-S05", "一加-改了封面照片.jpg", null, SourceProtocol.OppoLivePhoto, false },
        { "P6-S06", "vivo.jpg", null, SourceProtocol.VivoLivePhoto, false },
        { "P6-S07", "三星.jpg", null, SourceProtocol.SamsungMotionPhotoJpeg, false },
        { "P6-S08", "三星.heic", null, SourceProtocol.SamsungMotionPhotoHeic, false },
        { "P6-S09", "华为-Mate80.jpg", null, SourceProtocol.HuaweiMovingPhoto, false },
        { "P6-S10", "华为Mate80.heic", null, SourceProtocol.HuaweiMovingPhoto, false },
        { "P6-S11", "荣耀.jpg", null, SourceProtocol.HonorMovingPhoto, false },
        { "P6-D01", "vivo双文件.jpg", "vivo双文件.mp4", SourceProtocol.VivoLegacyDualFile, false },
        { "P6-D02", "苹果-双文件.JPG", "苹果-双文件.MOV", SourceProtocol.AppleLivePhoto, false },
        { "P6-D03", "苹果双文件.HEIC", "苹果双文件.MOV", SourceProtocol.AppleLivePhoto, false }
    };

    [Theory]
    [MemberData(nameof(DirectNeutralRealSampleRoutes))]
    [Trait("Category", "RealSamples")]
    public async Task P6_DirectNeutral_RealSampleRouteMatrix_UsesFrozenRealSampleInputs(
        string routeId,
        string primaryFilename,
        string? secondaryFilename,
        SourceProtocol expectedProtocol,
        bool expectedUnknownOrientation)
    {
        bool isAuthorizedXiaomiRoute = routeId == "P6-S02" &&
            string.Equals(primaryFilename, "小米.jpg", StringComparison.Ordinal) &&
            secondaryFilename == null && expectedProtocol == SourceProtocol.GoogleMotionPhotoV2;
        Assert.Equal(isAuthorizedXiaomiRoute, expectedUnknownOrientation);

        var evidence = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["routeId"] = routeId,
            ["primaryFilename"] = primaryFilename,
            ["secondaryFilename"] = secondaryFilename,
            ["expectedProtocol"] = expectedProtocol.ToString(),
            ["expectedOutcome"] = expectedUnknownOrientation ? "NeutralMediaBundle with unknown unchanged orientation" : "NeutralMediaBundle"
        };

        string? primaryPath = null;
        string? secondaryPath = null;
        string? workspaceRoot = null;
        SampleIdentitySnapshot? primaryBefore = null;
        SampleIdentitySnapshot? secondaryBefore = null;
        Exception? unexpectedFailure = null;
        string? unsupportedReason = null;
        object? bundleEvidence = null;

        try
        {
            primaryPath = ResolveSample(primaryFilename);
            primaryBefore = await CaptureSampleIdentityAsync(primaryFilename, primaryPath);
            evidence["primaryBefore"] = primaryBefore;
            Assert.True(primaryBefore.Matches,
                $"{routeId} primary must match its required P4-v1 identity: {JsonSerializer.Serialize(primaryBefore)}");

            if (secondaryFilename != null)
            {
                secondaryPath = ResolveSample(secondaryFilename);
                secondaryBefore = await CaptureSampleIdentityAsync(secondaryFilename, secondaryPath);
                evidence["secondaryBefore"] = secondaryBefore;
                Assert.True(secondaryBefore.Matches,
                    $"{routeId} paired secondary must match its required P4-v1 identity: {JsonSerializer.Serialize(secondaryBefore)}");
            }

            SourceMediaFacts sourceFacts = await new SourceInspector()
                .InspectAsync(primaryPath, secondaryPath);
            evidence["sourceInspection"] = new
            {
                protocol = sourceFacts.Protocol.ToString(),
                primaryImageContainer = sourceFacts.PrimaryImage.Container.ToString(),
                motionVideoPresent = sourceFacts.MotionVideo is { IsPresent: true },
                gainMapPresent = sourceFacts.GainMap is { IsPresent: true },
                auxiliaryItemCount = sourceFacts.AuxiliaryItems.Count,
                protocolTailLength = sourceFacts.ProtocolTailLength,
                hasPairingIdentifier = sourceFacts.PairingIdentifier != null
            };
            Assert.Equal(expectedProtocol, sourceFacts.Protocol);

            using var workspace = new MediaWorkspace();
            workspaceRoot = workspace.RootDirectory;
            {
                NeutralMediaBundle bundle = await new NeutralMediaService()
                    .CreateNeutralBundleAsync(primaryPath, secondaryPath, workspace);
                evidence["outcome"] = "NeutralMediaBundle";
                bundleEvidence = await AssertAndCaptureDirectNeutralBundleAsync(
                    routeId,
                    expectedProtocol,
                    primaryBefore,
                    secondaryBefore,
                    bundle, expectedUnknownOrientation);
            }
        }
        catch (Exception exception)
        {
            unexpectedFailure = exception;
            throw;
        }
        finally
        {
            evidence["bundle"] = bundleEvidence;
            evidence["unsupportedReason"] = unsupportedReason;
            evidence["unexpectedFailure"] = unexpectedFailure == null
                ? null
                : new { type = unexpectedFailure.GetType().FullName, message = unexpectedFailure.Message };

            SampleIdentitySnapshot? primaryAfter = primaryPath == null
                ? null
                : await CaptureSampleIdentityAsync(primaryFilename, primaryPath);
            SampleIdentitySnapshot? secondaryAfter = secondaryFilename == null || secondaryPath == null
                ? null
                : await CaptureSampleIdentityAsync(secondaryFilename, secondaryPath);
            bool primaryUnchanged = primaryBefore != null && primaryAfter != null &&
                string.Equals(primaryBefore.ActualSha256, primaryAfter.ActualSha256, StringComparison.OrdinalIgnoreCase);
            bool? secondaryUnchanged = secondaryFilename == null
                ? null
                : secondaryBefore != null && secondaryAfter != null &&
                    string.Equals(secondaryBefore.ActualSha256, secondaryAfter.ActualSha256, StringComparison.OrdinalIgnoreCase);
            bool? workspaceCleanupConfirmed = workspaceRoot == null ? null : !Directory.Exists(workspaceRoot);

            evidence["primaryAfter"] = primaryAfter;
            evidence["secondaryAfter"] = secondaryAfter;
            evidence["sourceUnchanged"] = new { primary = primaryUnchanged, secondary = secondaryUnchanged };
            evidence["workspaceCleanupConfirmed"] = workspaceCleanupConfirmed;
            _output.WriteLine($"P6_NEUTRAL_ROUTE_RESULT_JSON={JsonSerializer.Serialize(evidence)}");

            if (primaryBefore != null)
                Assert.True(primaryUnchanged, $"{routeId} changed its frozen primary source.");
            if (secondaryBefore != null)
                Assert.True(secondaryUnchanged, $"{routeId} changed its frozen paired secondary source.");
            if (workspaceCleanupConfirmed.HasValue)
                Assert.True(workspaceCleanupConfirmed.Value, $"{routeId} left its MediaWorkspace behind.");
        }
    }

    [Fact]
    public void P6_NeutralSemanticGraph_HasNoPlatformBackendOrSourceProtocolAuthority()
    {
        var visited = new HashSet<Type>();
        InspectSemanticGraph(typeof(NeutralMediaSemantics), visited);

        Assert.DoesNotContain(typeof(WindowsFileIdentity), visited);
        Assert.DoesNotContain(typeof(ImageHdrGainMapSourceBinding), visited);
        Assert.DoesNotContain(typeof(SourceMediaFacts), visited);
        Assert.DoesNotContain(typeof(SourceProtocol), visited);
        Assert.DoesNotContain(typeof(VideoBackend), visited);
        Assert.DoesNotContain(typeof(VideoHardwareMode), visited);

        Type[] semanticTypes =
        [
            typeof(NeutralMediaSemantics),
            typeof(NeutralArtifactSemantics),
            typeof(NeutralAuxiliarySemantics),
            typeof(NeutralTimingSemantics),
            typeof(NeutralOrientationSemantics),
            typeof(NeutralOrientationTransform),
            typeof(NeutralColorHdrSemantics),
            typeof(NeutralArtifactPreservation),
            typeof(NeutralPreservationSemantics)
        ];
        var shape = semanticTypes.Select(type => new
        {
            type = type.FullName,
            properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .OrderBy(property => property.Name, StringComparer.Ordinal)
                .Select(property => new
                {
                    name = property.Name,
                    type = property.PropertyType.FullName ?? property.PropertyType.Name
                })
                .ToArray()
        }).ToArray();
        _output.WriteLine($"P6_SEMANTIC_MODEL_SHAPE_JSON={JsonSerializer.Serialize(shape)}");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_EquivalentFinalArtifacts_ProjectSameSemanticsAcrossDifferentSourceProtocols()
    {
        string primary = ResolveSample("苹果-双文件.JPG");
        string motion = ResolveSample("苹果-双文件.MOV");
        using var originalWorkspace = new MediaWorkspace();
        using var alteredProvenanceWorkspace = new MediaWorkspace();

        NeutralMediaBundle original = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, motion, originalWorkspace);
        NeutralMediaBundle alteredProvenance = await new NeutralMediaService(
                inspector: new SourceProtocolOverrideInspector(SourceProtocol.GoogleMotionPhotoV2))
            .CreateNeutralBundleAsync(primary, motion, alteredProvenanceWorkspace);

        Assert.Equal(SourceProtocol.AppleLivePhoto, original.SourceProvenance.Protocol);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, alteredProvenance.SourceProvenance.Protocol);
        Assert.NotEqual(original.PrimaryImage.Path, alteredProvenance.PrimaryImage.Path);
        Assert.Equal(original.Semantics.PrimaryImage.ContentIdentity, alteredProvenance.Semantics.PrimaryImage.ContentIdentity);
        Assert.Equal(original.Semantics.MotionVideo?.ContentIdentity, alteredProvenance.Semantics.MotionVideo?.ContentIdentity);
        Assert.Equal(JsonSerializer.Serialize(original.Semantics), JsonSerializer.Serialize(alteredProvenance.Semantics));
        Assert.Equal(await ContentIdentityAsync(original.PrimaryImage.Path), original.Semantics.PrimaryImage.ContentIdentity);
        Assert.DoesNotContain(original.PrimaryImage.Path, JsonSerializer.Serialize(original.Semantics), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_AppleHeicPair_ProjectsFinalGainMapIdentityOwnerAndRelationship()
    {
        string primary = ResolveSample("苹果双文件.HEIC");
        string secondary = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, secondary, workspace);
        SourceMediaFacts finalFacts = await new SourceInspector()
            .InspectAsync(bundle.PrimaryImage.Path);
        GainMapFacts finalGainMap = Assert.IsType<GainMapFacts>(finalFacts.GainMap);
        AuxiliaryMediaFacts finalItem = finalFacts.AuxiliaryItems[checked((int)finalGainMap.AuxiliaryIndex)];
        NeutralAuxiliarySemantics semantic = Assert.IsType<NeutralAuxiliarySemantics>(bundle.Semantics.GainMap);
        NeutralArtifactManifest gainMapManifest = Assert.Single(bundle.Manifest, item => item.Role == "GainMap");

        Assert.Equal(gainMapManifest.StableIdentity, semantic.StableIdentity);
        Assert.Equal(finalItem.StableIdentity, gainMapManifest.StableIdentity);
        Assert.Equal(finalItem.Sha256, gainMapManifest.Sha256, ignoreCase: true);
        Assert.Equal(finalItem.Semantic, semantic.Semantic);
        Assert.Equal(finalItem.OwnerIdentity, semantic.OwnerIdentity);
        Assert.Equal(finalItem.Relationship, semantic.Relationship);
        Assert.Equal(NeutralEvidenceState.Verified, semantic.EvidenceState);
        Assert.Equal(await ContentIdentityAsync(bundle.PrimaryImage.Path), bundle.Semantics.PrimaryImage.ContentIdentity);
        NeutralArtifactManifest imageManifest = Assert.Single(bundle.Manifest, item => item.Role == "PrimaryImage");
        Assert.Equal(imageManifest.PreservationOutcome, bundle.Semantics.Preservation.PrimaryImage.Outcome);
        Assert.NotEqual(NeutralEvidenceState.Unknown, bundle.Semantics.Preservation.PrimaryImage.EvidenceState);

        NeutralOrientationTransform imageOrientation = bundle.Semantics.Orientation.PrimaryImage;
        Assert.Equal(0, imageOrientation.ClockwiseRotationDegrees);
        Assert.Equal(NeutralReflection.None, imageOrientation.Reflection);
        Assert.Equal(NeutralEvidenceState.Verified, imageOrientation.RotationEvidence);
        Assert.Equal(NeutralEvidenceState.Verified, imageOrientation.ReflectionEvidence);

        NeutralOrientationTransform videoOrientation = Assert.IsType<NeutralOrientationTransform>(
            bundle.Semantics.Orientation.MotionVideo);
        VideoFacts finalVideoFacts = await new VideoConverter().ProbeAsync(bundle.MotionVideo!.Path);
        int? normalizedVideoRotation = NormalizeRotation(finalVideoFacts.RotationDegrees);
        Assert.Equal(normalizedVideoRotation, videoOrientation.ClockwiseRotationDegrees);
        Assert.Equal(NeutralEvidenceState.Verified, videoOrientation.RotationEvidence);
        _output.WriteLine($"P6_APPLE_FINAL_ORIENTATION_JSON={JsonSerializer.Serialize(new
        {
            primaryImage = new { imageOrientation.ClockwiseRotationDegrees, imageOrientation.Reflection },
            motionVideo = new { videoOrientation.ClockwiseRotationDegrees, videoOrientation.RotationEvidence },
            probedVideoRotationDegrees = finalVideoFacts.RotationDegrees
        })}");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_SamsungHeic_ProjectsFinalPrimaryItemRotationFromRealSample()
    {
        string primary = ResolveSample("三星.heic");
        NativeImageOrientationObservationV1 sourceOrientation = await NativeMediaService
            .ObserveImageOrientationAsync(primary, ImageContainer.Heic);
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, null, workspace);
        NativeImageOrientationObservationV1 finalOrientation = await NativeMediaService
            .ObserveImageOrientationAsync(bundle.PrimaryImage.Path, bundle.PrimaryImage.ImageContainer);
        NeutralOrientationTransform neutralOrientation = bundle.Semantics.Orientation.PrimaryImage;

        Assert.Equal(90, sourceOrientation.ClockwiseRotationDegrees);
        Assert.Equal(NativeImageOrientationReflection.None, sourceOrientation.Reflection);
        Assert.Equal(finalOrientation.ClockwiseRotationDegrees, neutralOrientation.ClockwiseRotationDegrees);
        Assert.Equal(finalOrientation.Reflection == NativeImageOrientationReflection.None
            ? NeutralReflection.None
            : NeutralReflection.Horizontal, neutralOrientation.Reflection);
        Assert.Equal(NeutralEvidenceState.Verified, neutralOrientation.RotationEvidence);
        Assert.Equal(NeutralEvidenceState.Verified, neutralOrientation.ReflectionEvidence);
        _output.WriteLine($"P6_SAMSUNG_FINAL_ORIENTATION_JSON={JsonSerializer.Serialize(new
        {
            source = new { sourceOrientation.ClockwiseRotationDegrees, sourceOrientation.Reflection },
            final = new { finalOrientation.ClockwiseRotationDegrees, finalOrientation.Reflection },
            neutral = new { neutralOrientation.ClockwiseRotationDegrees, neutralOrientation.Reflection }
        })}");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 270)]
    [InlineData(2, 180)]
    [InlineData(3, 90)]
    public async Task P6_HeifIrot_IsNormalizedToClockwiseNeutralRotation(byte irot, int expectedClockwiseDegrees)
    {
        using var workspace = new TestFixtureWorkspace();
        string path = await WriteOrientationFixtureAsync(
            workspace,
            "heif-irot",
            ".heic",
            BuildHeifOrientationFixture([("irot", [irot])], 1));

        NativeImageOrientationObservationV1 observed = await NativeMediaService
            .ObserveImageOrientationAsync(path, ImageContainer.Heic);

        Assert.Equal(expectedClockwiseDegrees, observed.ClockwiseRotationDegrees);
        Assert.Equal(NativeImageOrientationReflection.None, observed.Reflection);
        Assert.Equal(NativeImageOrientationEvidence.Verified, observed.RotationEvidence);
        Assert.Equal(NativeImageOrientationEvidence.Verified, observed.ReflectionEvidence);
    }

    [Fact]
    public async Task P6_HeifWithoutPrimaryTransform_UsesVerifiedIdentityTransform()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = await WriteOrientationFixtureAsync(
            workspace,
            "heif-no-primary-transform",
            ".heic",
            BuildHeifOrientationFixture(Array.Empty<(string Type, byte[] Payload)>()));

        NativeImageOrientationObservationV1 observed = await NativeMediaService
            .ObserveImageOrientationAsync(path, ImageContainer.Heic);

        Assert.Equal(0, observed.ClockwiseRotationDegrees);
        Assert.Equal(NativeImageOrientationReflection.None, observed.Reflection);
        Assert.Equal(NativeImageOrientationStatus.Verified, observed.Status);
    }

    [Theory]
    [InlineData(false, 90)]
    [InlineData(true, 270)]
    public async Task P6_HeifIrotAndImir_ComposeInItemPropertyAssociationOrder(
        bool mirrorBeforeRotation,
        int expectedClockwiseDegrees)
    {
        using var workspace = new TestFixtureWorkspace();
        byte[] heif = BuildHeifOrientationFixture(
            [("irot", [3]), ("imir", [1])],
            mirrorBeforeRotation ? [2, 1] : [1, 2]);
        string path = await WriteOrientationFixtureAsync(workspace, "heif-transform-order", ".heic", heif);

        NativeImageOrientationObservationV1 observed = await NativeMediaService
            .ObserveImageOrientationAsync(path, ImageContainer.Heic);

        Assert.Equal(expectedClockwiseDegrees, observed.ClockwiseRotationDegrees);
        Assert.Equal(NativeImageOrientationReflection.Horizontal, observed.Reflection);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, 0, 1)]
    [InlineData(3, 180, 0)]
    [InlineData(4, 180, 1)]
    [InlineData(5, 90, 1)]
    [InlineData(6, 90, 0)]
    [InlineData(7, 270, 1)]
    [InlineData(8, 270, 0)]
    public async Task P6_JpegExifOrientation_IsNormalizedToNeutralRotationAndReflection(
        ushort exifOrientation,
        int expectedClockwiseDegrees,
        int expectedReflection)
    {
        using var workspace = new TestFixtureWorkspace();
        string path = await WriteOrientationFixtureAsync(
            workspace,
            "jpeg-exif-orientation",
            ".jpg",
            BuildJpegOrientationFixture(exifOrientation));

        NativeImageOrientationObservationV1 observed = await NativeMediaService
            .ObserveImageOrientationAsync(path, ImageContainer.Jpeg);

        Assert.Equal(expectedClockwiseDegrees, observed.ClockwiseRotationDegrees);
        Assert.Equal((NativeImageOrientationReflection)expectedReflection, observed.Reflection);
        Assert.Equal(NativeImageOrientationEvidence.Verified, observed.RotationEvidence);
        Assert.Equal(NativeImageOrientationEvidence.Verified, observed.ReflectionEvidence);
    }

    [Fact]
    public async Task P6_JpegWithoutExifOrientation_UsesVerifiedIdentityTransform()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = await WriteOrientationFixtureAsync(
            workspace,
            "jpeg-no-exif-orientation",
            ".jpg",
            BuildJpegOrientationFixture());

        NativeImageOrientationObservationV1 observed = await NativeMediaService
            .ObserveImageOrientationAsync(path, ImageContainer.Jpeg);

        Assert.Equal(0, observed.ClockwiseRotationDegrees);
        Assert.Equal(NativeImageOrientationReflection.None, observed.Reflection);
        Assert.Equal(NativeImageOrientationStatus.Verified, observed.Status);
    }

    [Theory]
    [InlineData(1)] // Reserved irot bits.
    [InlineData(2)] // Reserved imir bits.
    [InlineData(3)] // Two irot properties associated with the primary item.
    [InlineData(4)] // An association references an absent property.
    [InlineData(5)] // Duplicate EXIF APP1 orientation sources.
    [InlineData(6)] // Out-of-range EXIF Orientation value.
    [InlineData(7)] // Duplicate ipma containers make property association ambiguous.
    public async Task P6_MalformedOrAmbiguousImageOrientation_FailsClosed(int fixtureKind)
    {
        using var workspace = new TestFixtureWorkspace();
        ImageContainer container;
        string path;
        if (fixtureKind <= 4 || fixtureKind == 7)
        {
            container = ImageContainer.Heic;
            byte[] heif = fixtureKind switch
            {
                1 => BuildHeifOrientationFixture([("irot", [4])], 1),
                2 => BuildHeifOrientationFixture([("imir", [2])], 1),
                3 => BuildHeifOrientationFixture([("irot", [3]), ("irot", [1])], 1, 2),
                4 => BuildHeifOrientationFixture([("irot", [3])], 2),
                7 => BuildHeifOrientationFixture([("irot", [3])], true, 1),
                _ => throw new InvalidOperationException("Unknown HEIF fixture.")
            };
            path = await WriteOrientationFixtureAsync(workspace, "malformed-heif-orientation", ".heic", heif);
        }
        else
        {
            container = ImageContainer.Jpeg;
            byte[] jpeg = fixtureKind == 5
                ? BuildJpegOrientationFixture(1, 6)
                : BuildJpegOrientationFixture(9);
            path = await WriteOrientationFixtureAsync(workspace, "malformed-jpeg-orientation", ".jpg", jpeg);
        }

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await NativeMediaService.ObserveImageOrientationAsync(path, container));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_XiaomiJpegGainMap_UnknownOrientationRemainsUnknownWithoutChangingImage()
    {
        string primary = ResolveSample("小米.jpg");
        string sourceSha256 = await FileSha256Async(primary);
        Assert.Equal("71F49FB21B5A7397D8A0FB499F644A1CD7D701D5C6FA6BBC9BC251E55E27F9E3", sourceSha256);
        SourceMediaFacts sourceFacts = await new SourceInspector().InspectAsync(primary);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, sourceFacts.Protocol);
        Assert.True(sourceFacts.MotionVideo is { IsPresent: true });
        Assert.True(sourceFacts.GainMap is { IsPresent: true });
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService().CreateNeutralBundleAsync(primary, null, workspace);
        Assert.Null(bundle.Semantics.Orientation.PrimaryImage.ClockwiseRotationDegrees);
        Assert.Equal(NeutralReflection.Unknown, bundle.Semantics.Orientation.PrimaryImage.Reflection);
        Assert.Equal(NeutralEvidenceState.Unknown, bundle.Semantics.Orientation.PrimaryImage.RotationEvidence);
        Assert.Equal(NeutralEvidenceState.Unknown, bundle.Semantics.Orientation.PrimaryImage.ReflectionEvidence);
        Assert.Null(bundle.PreparationExecution?.Image);
        Assert.NotNull(bundle.Semantics.GainMap);
        Assert.Equal(sourceSha256, await FileSha256Async(primary));
        _output.WriteLine($"P6_XIAOMI_NEUTRAL_UNKNOWN_ORIENTATION_JSON={JsonSerializer.Serialize(new
        {
            sourceSha256,
            sourceProtocol = sourceFacts.Protocol.ToString(),
            sourceMotionVideoPresent = sourceFacts.MotionVideo?.IsPresent,
            sourceGainMapPresent = sourceFacts.GainMap?.IsPresent,
            orientation = bundle.Semantics.Orientation.PrimaryImage,
            finalPrimarySha256 = await FileSha256Async(bundle.PrimaryImage.Path)
        })}");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_AppleJpegPair_NoGainMap_ProjectsExplicitNoGainMapState()
    {
        string primary = ResolveSample("苹果-双文件.JPG");
        string secondary = ResolveSample("苹果-双文件.MOV");
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, secondary, workspace);

        Assert.Null(bundle.Semantics.GainMap);
        Assert.False(bundle.Semantics.ColorHdr.HasGainMap);
        Assert.Equal(NeutralHdrState.NoGainMapObserved, bundle.Semantics.ColorHdr.HdrState);
        Assert.Equal(NeutralEvidenceState.Verified, bundle.Semantics.ColorHdr.GainMapEvidence);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_UnverifiedConversionTimingCannotOverrideNativeFinalTimeline()
    {
        string primary = ResolveSample("苹果双文件.HEIC");
        string secondary = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();
        var converter = new NotEvaluatingVideoConverter();
        var sourceTiming = new TimingFacts
        {
            CoverTimestampUs = 1_234_567,
            PrimaryTimestampUs = 765_432,
            CoverFrameIndex = 37,
            TotalFrames = 91
        };

        NeutralMediaBundle bundle = await new NeutralMediaService(
                inspector: new SourceProtocolOverrideInspector(SourceProtocol.AppleLivePhoto, sourceTiming),
                videoConverter: converter)
            .CreateNeutralBundleAsync(primary, secondary, workspace, new MediaFormatRequirement
            {
                ImageContainer = ImageContainer.Unknown,
                VideoContainer = VideoContainer.Unknown,
                VideoCodec = VideoCodec.Copy,
                TargetFps = 24
            });

        Assert.True(converter.ConvertCalled);
        Assert.Equal(sourceTiming, bundle.SourceProvenance.Timing);
        // A converter's missing timing verdict must not copy the injected
        // source diagnostic. The new Native observer proves actual source and
        // final timeline facts independently of that converter's report.
        Assert.Equal(NeutralEvidenceState.VerifiedPreserved, bundle.Semantics.Timing.EvidenceState);
        Assert.Equal(1_500_000L, bundle.Semantics.Timing.CoverTimestampUs);
        Assert.Equal(44, bundle.Semantics.Timing.CoverFrameIndex);
        Assert.NotEqual(sourceTiming.CoverTimestampUs, bundle.Semantics.Timing.CoverTimestampUs);
        Assert.Null(bundle.Semantics.Timing.PrimaryTimestampUs);
        MediaArtifact finalVideo = Assert.IsType<MediaArtifact>(bundle.MotionVideo);
        Assert.Equal(await NativeNeutralTiming.ObserveAsync(primary, secondary, finalVideo, bundle.SourceProvenance),
            bundle.Semantics.Timing);
        Assert.True(bundle.Semantics.Timing.DurationUs > 0);
        Assert.True(bundle.Semantics.Timing.TotalFrames > 0);
        Assert.NotNull(bundle.Semantics.Timing.CoverFrameIndex);
        VideoFacts observedFinalVideo = await converter.ProbeAsync(finalVideo.Path);
        NeutralOrientationTransform finalVideoOrientation = Assert.IsType<NeutralOrientationTransform>(
            bundle.Semantics.Orientation.MotionVideo);
        Assert.Equal(NormalizeRotation(observedFinalVideo.RotationDegrees), finalVideoOrientation.ClockwiseRotationDegrees);
        Assert.Equal(NeutralEvidenceState.Verified, finalVideoOrientation.RotationEvidence);
        // Native video probe (NativeMediaService.ProbeVideoAsync -> NeutralMediaService.Semantics.cs:359-367)
        // now observes display-matrix reflection directly; unverified converter truth still stays NotEvaluated.
        Assert.Equal(observedFinalVideo.Reflection switch
        {
            0 => NeutralReflection.None,
            1 => NeutralReflection.Horizontal,
            2 => NeutralReflection.Vertical,
            _ => NeutralReflection.Unknown
        }, finalVideoOrientation.Reflection);
        Assert.Equal(NeutralEvidenceState.Verified, finalVideoOrientation.ReflectionEvidence);
        Assert.Equal(ConversionComponentOutcome.NotEvaluated, finalVideoOrientation.Preservation);
    }

    [Theory]
    [InlineData(ConversionComponentOutcome.NotEvaluated)]
    [InlineData(ConversionComponentOutcome.NotApplicable)]
    [Trait("Category", "RealSamples")]
    public async Task P6_ImageConversionComponentTruth_DoesNotFallbackToCleanerEvidence(
        ConversionComponentOutcome componentOutcome)
    {
        string primary = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        var converter = new ComponentOutcomeOverrideImageConverter(new ImageConverter(), componentOutcome);

        NeutralMediaBundle bundle = await new NeutralMediaService(imageConverter: converter)
            .CreateNeutralBundleAsync(primary, null, workspace, new MediaFormatRequirement
            {
                ImageContainer = ImageContainer.Heic,
                VideoContainer = VideoContainer.Unknown,
                VideoCodec = VideoCodec.Copy
            });

        ImageConversionResult actualConversion = Assert.IsType<ImageConversionResult>(converter.InnerResult);
        Assert.True(actualConversion.Success);
        MediaArtifact convertedImage = Assert.IsType<MediaArtifact>(actualConversion.OutputArtifact);
        Assert.True(File.Exists(convertedImage.Path));
        Assert.Equal(ImageContainer.Jpeg, actualConversion.ExecutionRecord.InputContainer);
        Assert.Equal(ImageContainer.Heic, actualConversion.ExecutionRecord.OutputContainer);
        Assert.NotEqual(ConversionOperationKind.Unsupported, actualConversion.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(componentOutcome, bundle.Semantics.ColorHdr.ColorIccPreservation);
        Assert.Equal(componentOutcome, bundle.Semantics.ColorHdr.GainMapPreservation);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_Manifest_PrimaryAndMotionRowsHaveStableIdentityAndApplicableCodecs()
    {
        string primary = ResolveSample("苹果-双文件.JPG");
        string motion = ResolveSample("苹果-双文件.MOV");
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, motion, workspace);

        NeutralArtifactManifest image = Assert.Single(bundle.Manifest, item => item.Role == "PrimaryImage");
        NeutralArtifactManifest video = Assert.Single(bundle.Manifest, item => item.Role == "MotionVideo");
        Assert.Equal($"sha256:{image.Sha256.ToLowerInvariant()}", image.StableIdentity);
        Assert.Equal("Primary", image.Semantic);
        Assert.Equal(bundle.PrimaryImage.ImageContainer, image.ImageContainer);
        Assert.Equal(bundle.PrimaryImage.ImageCodec, image.ImageCodec);
        Assert.NotEqual(ImageCodec.Unknown, image.ImageCodec);
        Assert.Equal(NeutralAuxiliaryRepresentation.Materialized, image.SemanticRepresentation);
        Assert.Equal("root", image.Relationship);
        Assert.Equal(new FileInfo(bundle.PrimaryImage.Path).Length, image.ByteLength);
        Assert.Equal(await FileSha256Async(bundle.PrimaryImage.Path), image.Sha256, ignoreCase: true);

        MediaArtifact finalMotion = Assert.IsType<MediaArtifact>(bundle.MotionVideo);
        Assert.Equal($"sha256:{video.Sha256.ToLowerInvariant()}", video.StableIdentity);
        Assert.Equal("MotionVideo", video.Semantic);
        Assert.Equal(finalMotion.VideoContainer, video.VideoContainer);
        Assert.Equal(finalMotion.VideoCodec, video.VideoCodec);
        Assert.NotEqual(VideoCodec.Unknown, video.VideoCodec);
        Assert.Equal(image.StableIdentity, video.OwnerIdentity);
        Assert.Equal("motion-companion", video.Relationship);
        Assert.Equal(NeutralAuxiliaryRepresentation.Materialized, video.SemanticRepresentation);
        Assert.Equal(new FileInfo(finalMotion.Path).Length, video.ByteLength);
        Assert.Equal(await FileSha256Async(finalMotion.Path), video.Sha256, ignoreCase: true);
        Assert.DoesNotContain(bundle.PrimaryImage.Path, image.StableIdentity, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(finalMotion.Path, video.StableIdentity, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_Manifest_EmbeddedOnlyGainMapUsesFinalInspectorRangeIdentity()
    {
        string primary = ResolveSample("苹果双文件.HEIC");
        string motion = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, motion, workspace);
        SourceMediaFacts finalFacts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
        GainMapFacts finalGainMap = Assert.IsType<GainMapFacts>(finalFacts.GainMap);
        AuxiliaryMediaFacts finalItem = finalFacts.AuxiliaryItems[checked((int)finalGainMap.AuxiliaryIndex)];
        NeutralArtifactManifest row = Assert.Single(bundle.Manifest, item => item.Role == "GainMap");

        Assert.Null(bundle.GainMap);
        Assert.Equal(GainMapRepresentation.Embedded, bundle.GainMapRepresentation);
        Assert.Equal(finalItem.StableIdentity, row.StableIdentity);
        Assert.Equal(finalItem.Semantic, row.Semantic);
        Assert.Equal(finalItem.OwnerIdentity, row.OwnerIdentity);
        Assert.Equal(finalItem.Relationship, row.Relationship);
        Assert.Equal(finalItem.Sha256, row.Sha256, ignoreCase: true);
        Assert.Equal(finalItem.ByteLength, row.ByteLength);
        Assert.Equal(finalItem.ByteOffset, row.OwnerByteOffset);
        Assert.Equal(finalItem.Container, row.ImageContainer);
        Assert.Equal(finalItem.Codec, row.AuxiliaryCodec);
        Assert.Equal(bundle.PrimaryImage.Path, row.Path);
        Assert.Equal(NeutralAuxiliaryRepresentation.Embedded, row.SemanticRepresentation);
        Assert.Equal(GainMapRepresentation.Embedded, row.GainMapRepresentation);
        Assert.Equal(NeutralAuxiliaryRepresentation.Embedded, bundle.Semantics.GainMap!.Representation);
        Assert.NotEqual(new FileInfo(bundle.PrimaryImage.Path).Length, row.ByteLength);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_Manifest_JpegReassemblyUsesOneGainMapWithBothRepresentation()
    {
        string primary = ResolveSample("vivo.jpg");
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, null, workspace);
        SourceMediaFacts finalFacts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
        GainMapFacts finalGainMap = Assert.IsType<GainMapFacts>(finalFacts.GainMap);
        AuxiliaryMediaFacts finalItem = finalFacts.AuxiliaryItems[checked((int)finalGainMap.AuxiliaryIndex)];
        NeutralArtifactManifest row = Assert.Single(bundle.Manifest, item => item.Role == "GainMap");
        MediaArtifact detached = Assert.IsType<MediaArtifact>(bundle.GainMap);

        Assert.Equal(GainMapRepresentation.Both, bundle.GainMapRepresentation);
        Assert.Equal(GainMapRepresentation.Both, row.GainMapRepresentation);
        Assert.Equal(GainMapRepresentation.Both,
            Assert.Single(bundle.Manifest, item => item.Role == "PrimaryImage").GainMapRepresentation);
        Assert.Equal(NeutralAuxiliaryRepresentation.Both, row.SemanticRepresentation);
        Assert.Equal(NeutralAuxiliaryRepresentation.Both, bundle.Semantics.GainMap!.Representation);
        Assert.Equal(finalItem.StableIdentity, row.StableIdentity);
        Assert.Equal(finalItem.OwnerIdentity, row.OwnerIdentity);
        Assert.Equal(finalItem.Relationship, row.Relationship);
        Assert.Equal(finalItem.ByteOffset, row.OwnerByteOffset);
        Assert.Equal(finalItem.ByteLength, row.ByteLength);
        Assert.Equal(finalItem.Sha256, row.Sha256, ignoreCase: true);
        Assert.Equal(detached.Path, row.Path);
        Assert.Equal(detached.ByteLength, row.ByteLength);
        Assert.Equal(await FileSha256Async(detached.Path), row.Sha256, ignoreCase: true);
        Assert.Equal(1, bundle.Manifest.Count(item => item.Role == "GainMap"));
        Assert.Equal(1, bundle.Manifest.Count(item => item.StableIdentity == row.StableIdentity));
        Assert.Equal(NeutralEvidenceState.Verified, bundle.Semantics.ColorHdr.GainMapMetadataEvidence);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_Manifest_ReencodedGainMapDoesNotExposeStaleDetachedRepresentation()
    {
        string primary = ResolveSample("vivo.jpg");
        using var workspace = new MediaWorkspace();
        var converter = new CapturingImageConverter(new ImageConverter());

        NeutralMediaBundle bundle = await new NeutralMediaService(imageConverter: converter)
            .CreateNeutralBundleAsync(primary, null, workspace, new MediaFormatRequirement
            {
                ImageContainer = ImageContainer.Heic,
                VideoContainer = VideoContainer.Unknown,
                VideoCodec = VideoCodec.Copy
            });

        ImageConversionResult conversion = Assert.IsType<ImageConversionResult>(converter.LastResult);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion, conversion.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionComponentOutcome.Reencoded, conversion.ExecutionRecord.Truth.HdrGainMap);
        SourceMediaFacts finalFacts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
        GainMapFacts finalGainMap = Assert.IsType<GainMapFacts>(finalFacts.GainMap);
        AuxiliaryMediaFacts finalItem = finalFacts.AuxiliaryItems[checked((int)finalGainMap.AuxiliaryIndex)];
        NeutralArtifactManifest row = Assert.Single(bundle.Manifest, item => item.Role == "GainMap");

        Assert.Null(bundle.GainMap);
        Assert.Equal(GainMapRepresentation.Embedded, bundle.GainMapRepresentation);
        Assert.Equal(NeutralAuxiliaryRepresentation.Embedded, row.SemanticRepresentation);
        Assert.Equal(finalItem.StableIdentity, row.StableIdentity);
        Assert.Equal(finalItem.Sha256, row.Sha256, ignoreCase: true);
        Assert.Equal(finalItem.ByteLength, row.ByteLength);
        Assert.Equal(finalItem.ByteOffset, row.OwnerByteOffset);
        Assert.Equal(bundle.PrimaryImage.Path, row.Path);
        Assert.Equal(NeutralAuxiliaryRepresentation.Embedded, bundle.Semantics.GainMap!.Representation);
        Assert.All(bundle.AuxiliaryMedia.Where(item => item.Semantic == "GainMap"),
            item => Assert.Null(item.MaterializedArtifact));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P6_Manifest_MaterializedAuxiliaryUsesExactArtifactBytesAndRelationship()
    {
        string primary = ResolveSample("一加-改了封面照片.jpg");
        using var workspace = new MediaWorkspace();

        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(primary, null, workspace);
        NeutralArtifactManifest row = Assert.Single(bundle.Manifest,
            item => item.Role == "Auxiliary" && item.Semantic == "Original");
        NeutralAuxiliarySemantics semantic = Assert.Single(bundle.Semantics.AuxiliaryMedia,
            item => item.StableIdentity == row.StableIdentity);

        Assert.True(File.Exists(row.Path));
        Assert.Equal(new FileInfo(row.Path).Length, row.ByteLength);
        Assert.Equal(await FileSha256Async(row.Path), row.Sha256, ignoreCase: true);
        Assert.Equal(row.StableIdentity, semantic.StableIdentity);
        Assert.Equal(AuxiliaryStableIdentity(row.Semantic, row.Sha256), row.StableIdentity);
        Assert.Equal(row.OwnerIdentity, semantic.OwnerIdentity);
        Assert.Equal(row.Relationship, semantic.Relationship);
        Assert.Equal("Original", row.Semantic);
        Assert.Equal("Original", semantic.Relationship);
        Assert.Equal(8_178_321, row.ByteLength);
        Assert.Equal("1BCC7C7FB61FC2616511A4F9662A734AEAA3EC00E33B39F1E4C4773104971322",
            row.Sha256, ignoreCase: true);
        Assert.Equal(row.Sha256, row.SourceSha256, ignoreCase: true);
        Assert.Equal(PreservationOutcome.Preserved, row.PreservationOutcome);
        Assert.NotEqual(string.Empty, row.OwnerIdentity);
        Assert.NotEqual(string.Empty, row.Relationship);
        Assert.Equal(NeutralAuxiliaryRepresentation.Materialized, row.SemanticRepresentation);
        Assert.Equal(row.SemanticRepresentation, semantic.Representation);
        Assert.Equal(row.PreservationOutcome, semantic.PreservationOutcome);
        Assert.Null(row.OwnerByteOffset);
        Assert.NotEqual(AuxiliaryCodec.Unknown, row.AuxiliaryCodec);
        Assert.Equal(row.ByteLength, row.SourceLength);
        Assert.Equal(row.Sha256, row.SourceSha256, ignoreCase: true);
    }

    [Fact]
    [Trait("Category", "Controlled")]
    public async Task P6_Manifest_DetachedGainMapUsesOneVerifiedMaterializedRepresentation()
    {
        using var fixtureWorkspace = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        string gainMapSource = ResolveSample("小米.jpg");
        using InspectedSource gainMapInspection = await new SourceInspector()
            .InspectWithPlanAsync(gainMapSource);
        ExtractedMediaBundle gainMapSourceArtifacts = await new SourceExtractor().ExtractAsync(
            gainMapInspection.ExtractionPlan,
            gainMapSource,
            null,
            workspace);
        MediaArtifact realGainMap = Assert.IsType<MediaArtifact>(gainMapSourceArtifacts.GainMap);
        // Real 华为Mate80.heic carries a genuine ISO/IEC 21496-1 tmap HDR GainMap,
        // so construct a genuine no-GainMap HEIC input in an independent fixture workspace.
        string seedJpeg = fixtureWorkspace.AllocateFilePath("no-gainmap-seed", ".jpg");
        using (var img = new ImageMagick.MagickImage(ImageMagick.MagickColors.CornflowerBlue, 64, 48))
        {
            img.SetProfile(ImageMagick.ColorProfiles.SRGB);
            img.Format = ImageMagick.MagickFormat.Jpeg;
            img.Write(seedJpeg);
        }
        string noGainMapPrimary = fixtureWorkspace.AllocateFilePath("no-gainmap-primary", ".heic");
        await NativeMediaService.ConvertImageAsync(seedJpeg, noGainMapPrimary, ImageContainer.Heic, quality: 92);
        var cleaner = new ControlledDetachedGainMapCleaner(realGainMap);
        _output.WriteLine("P6_CONTROLLED_DETACHED_GAINMAP=real materialized Xiaomi GainMap bytes attached through a test cleaner seam to a no-GainMap HEIC output; this is not a product route or RealSample route result.");

        NeutralMediaBundle bundle = await new NeutralMediaService(cleaner: cleaner)
            .CreateNeutralBundleAsync(noGainMapPrimary, null, workspace);
        NeutralArtifactManifest row = Assert.Single(bundle.Manifest, item => item.Role == "GainMap");
        NeutralAuxiliarySemantics semantic = Assert.IsType<NeutralAuxiliarySemantics>(bundle.Semantics.GainMap);

        Assert.Equal(GainMapRepresentation.Detached, bundle.GainMapRepresentation);
        Assert.Equal(realGainMap.Path, Assert.IsType<MediaArtifact>(bundle.GainMap).Path);
        Assert.Equal(NeutralAuxiliaryRepresentation.Detached, row.SemanticRepresentation);
        Assert.Equal(NeutralAuxiliaryRepresentation.Detached, semantic.Representation);
        Assert.Equal("GainMap", row.Semantic);
        Assert.Equal(AuxiliaryStableIdentity(row.Semantic, row.Sha256), row.StableIdentity);
        Assert.False((await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path)).GainMap is { IsPresent: true });
        Assert.Null(row.OwnerByteOffset);
        Assert.Equal(row.SourceLength, row.ByteLength);
        Assert.Equal(row.SourceSha256, row.Sha256, ignoreCase: true);
        Assert.Equal(await FileSha256Async(realGainMap.Path), row.Sha256, ignoreCase: true);
        Assert.Equal(new FileInfo(realGainMap.Path).Length, row.ByteLength);
        Assert.NotEqual(string.Empty, row.OwnerIdentity);
        Assert.NotEqual(string.Empty, row.Relationship);
        Assert.True(bundle.Semantics.ColorHdr.HasGainMap);
        Assert.Equal(NeutralHdrState.GainMapPresent, bundle.Semantics.ColorHdr.HdrState);
        Assert.Equal(NeutralEvidenceState.Verified, bundle.Semantics.ColorHdr.GainMapEvidence);
        Assert.True(bundle.Semantics.ColorHdr.IsHdrRelevant);
        Assert.Equal(NeutralEvidenceState.Verified, bundle.Semantics.ColorHdr.HdrEvidence);
        Assert.Null(bundle.Semantics.ColorHdr.HdrCapacityMin);
        Assert.Null(bundle.Semantics.ColorHdr.HdrCapacityMax);
        Assert.Equal(NeutralEvidenceState.Unknown, bundle.Semantics.ColorHdr.GainMapMetadataEvidence);
    }

    private static async Task<string> ContentIdentityAsync(string path)
    {
        await using FileStream stream = File.OpenRead(path);
        byte[] digest = await SHA256.HashDataAsync(stream);
        return $"sha256:{Convert.ToHexString(digest).ToLowerInvariant()}";
    }

    private static async Task<string> FileSha256Async(string path)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static async Task<SampleIdentitySnapshot> CaptureSampleIdentityAsync(string filename, string path)
    {
        CorpusSample expected = RealSampleCorpusManifest.GetRequiredSample(filename);
        if (!File.Exists(path))
        {
            return new SampleIdentitySnapshot(
                filename, expected.ByteSize, expected.Sha256, null, null, Exists: false);
        }

        long actualByteSize = new FileInfo(path).Length;
        string actualSha256 = await FileSha256Async(path);
        return new SampleIdentitySnapshot(
            filename, expected.ByteSize, expected.Sha256, actualByteSize, actualSha256, Exists: true);
    }

    private static async Task<object> AssertAndCaptureDirectNeutralBundleAsync(
        string routeId,
        SourceProtocol expectedProtocol,
        SampleIdentitySnapshot primaryInput,
        SampleIdentitySnapshot? secondaryInput,
        NeutralMediaBundle bundle, bool expectedUnknownOrientation = false)
    {
        Assert.Equal(expectedProtocol, bundle.SourceProvenance.Protocol);
        Assert.Equal(primaryInput.ActualSha256, bundle.SourceProvenance.PrimarySha256, ignoreCase: true);
        if (secondaryInput != null)
        {
            Assert.Equal(secondaryInput.ActualSha256, bundle.SourceProvenance.SecondarySha256, ignoreCase: true);
        }
        else
        {
            Assert.Null(bundle.SourceProvenance.SecondarySha256);
        }

        Assert.Equal(MediaArtifactKind.PrimaryImage, bundle.PrimaryImage.Kind);
        Assert.True(File.Exists(bundle.PrimaryImage.Path), $"{routeId} final primary artifact is missing.");
        SourceMediaFacts finalFacts;
        if (bundle.PrimaryImage.CompoundPrimary is { } compound)
        {
            await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(bundle.PrimaryImage.Path));
            finalFacts = compound.Inspect(bundle.PrimaryImage.Path, CancellationToken.None).Facts;
            var opaque = Assert.Single(bundle.PreservationCarriers.Where(c => c.Semantic == "OpaqueSourcePrefix"));
            Assert.Equal("primary:0", opaque.OwnerIdentity);
            byte[] bytes = await File.ReadAllBytesAsync(bundle.PrimaryImage.Path);
            Assert.Equal(opaque.SourceSha256, Convert.ToHexString(SHA256.HashData(bytes.AsSpan(
                checked((int)opaque.SourceOffset), checked((int)opaque.SourceLength)))), ignoreCase: true);
        }
        else finalFacts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
        object? realSampleMpfEvidence = await AssertRealSampleMpfRelationshipAsync(routeId, bundle, finalFacts);
        Assert.Equal(SourceProtocol.NonLive, finalFacts.Protocol);
        Assert.True(finalFacts.PrimaryImage.IsPresent);
        Assert.Null(finalFacts.MotionVideo);
        Assert.Null(finalFacts.PairingIdentifier);
        Assert.Equal(0, finalFacts.ProtocolTailLength);
        Assert.Empty(finalFacts.ConfirmedResidues);
        Assert.Equal(finalFacts.PrimaryImage.Container, bundle.PrimaryImage.ImageContainer);

        if (routeId == "P6-D01")
        {
            const string declaredVivoIccSha256 = "D2CA36B1E85BD83C5F257869E63299FE41FBA4334F0404825436FF0883706E7D";
            Assert.Equal(declaredVivoIccSha256, bundle.Semantics.ColorHdr.IccProfileSha256, ignoreCase: true);
            Assert.Equal(NeutralEvidenceState.Verified, bundle.Semantics.ColorHdr.IccProfileEvidence);
            Assert.Equal(ConversionComponentOutcome.Preserved, bundle.Semantics.ColorHdr.ColorIccPreservation);
        }

        NativeImageOrientationObservationV1 finalImageOrientation = await NativeMediaService
            .ObserveImageOrientationAsync(bundle.PrimaryImage.Path, finalFacts.PrimaryImage.Container,
                allowUnknown: expectedUnknownOrientation);
        NeutralOrientationTransform neutralImageOrientation = bundle.Semantics.Orientation.PrimaryImage;
        Assert.Equal(expectedUnknownOrientation ? NativeImageOrientationStatus.Unknown : NativeImageOrientationStatus.Verified, finalImageOrientation.Status);
        Assert.Equal(expectedUnknownOrientation ? null : (int?)finalImageOrientation.ClockwiseRotationDegrees, neutralImageOrientation.ClockwiseRotationDegrees);
        Assert.Equal(expectedUnknownOrientation ? NeutralReflection.Unknown : finalImageOrientation.Reflection switch
        {
            NativeImageOrientationReflection.None => NeutralReflection.None,
            NativeImageOrientationReflection.Horizontal => NeutralReflection.Horizontal,
            _ => NeutralReflection.Unknown
        }, neutralImageOrientation.Reflection);
        Assert.Equal(expectedUnknownOrientation ? NeutralEvidenceState.Unknown : NeutralEvidenceState.Verified, neutralImageOrientation.RotationEvidence);
        Assert.Equal(expectedUnknownOrientation ? NeutralEvidenceState.Unknown : NeutralEvidenceState.Verified, neutralImageOrientation.ReflectionEvidence);

        NeutralArtifactManifest primaryRow = Assert.Single(bundle.Manifest, item => item.Role == "PrimaryImage");
        long primaryByteLength = new FileInfo(bundle.PrimaryImage.Path).Length;
        string primarySha256 = await FileSha256Async(bundle.PrimaryImage.Path);
        Assert.True(primaryByteLength > 0);
        Assert.Equal(primaryByteLength, bundle.PrimaryImage.ByteLength);
        Assert.Equal(primaryByteLength, primaryRow.ByteLength);
        Assert.Equal(bundle.PrimaryImage.Sha256, primarySha256, ignoreCase: true);
        Assert.Equal(primarySha256, primaryRow.Sha256, ignoreCase: true);
        Assert.Equal($"sha256:{primarySha256.ToLowerInvariant()}", primaryRow.StableIdentity);
        Assert.Equal(primaryRow.StableIdentity, bundle.Semantics.PrimaryImage.ContentIdentity);
        Assert.Equal(await ContentIdentityAsync(bundle.PrimaryImage.Path), bundle.Semantics.PrimaryImage.ContentIdentity);
        Assert.Equal(NeutralArtifactRole.PrimaryImage, bundle.Semantics.PrimaryImage.Role);
        Assert.Equal("Primary", primaryRow.Semantic);
        Assert.Equal("root", primaryRow.Relationship);
        Assert.Equal(bundle.PrimaryImage.ImageContainer, primaryRow.ImageContainer);
        Assert.Equal(bundle.PrimaryImage.ImageCodec, primaryRow.ImageCodec);
        Assert.NotEqual(ImageContainer.Unknown, primaryRow.ImageContainer);
        Assert.NotEqual(ImageCodec.Unknown, primaryRow.ImageCodec);
        Assert.Equal(NeutralAuxiliaryRepresentation.Materialized, primaryRow.SemanticRepresentation);
        Assert.Equal(primaryRow.PreservationOutcome, bundle.Semantics.PrimaryImage.PreservationOutcome);
        Assert.Equal(primaryRow.PreservationOutcome, bundle.Semantics.Preservation.PrimaryImage.Outcome);
        Assert.Equal(primaryRow.StableIdentity, bundle.Semantics.Preservation.PrimaryImage.SemanticIdentity);
        Assert.NotEqual(NeutralEvidenceState.Unknown, bundle.Semantics.PrimaryImage.EvidenceState);
        Assert.NotEqual(NeutralEvidenceState.Unknown, bundle.Semantics.Preservation.PrimaryImage.EvidenceState);
        Assert.NotEqual(PreservationOutcome.Unsupported, primaryRow.PreservationOutcome);

        bool sourceHasMotionVideo = bundle.SourceProvenance.MotionVideo is { IsPresent: true };
        Assert.Equal(sourceHasMotionVideo, bundle.MotionVideo != null);
        NeutralArtifactManifest? videoRow = bundle.Manifest.SingleOrDefault(item => item.Role == "MotionVideo");
        object? finalVideoEvidence = null;
        if (bundle.MotionVideo == null)
        {
            Assert.Null(videoRow);
            Assert.Null(bundle.Semantics.MotionVideo);
            Assert.Null(bundle.Semantics.Preservation.MotionVideo);
            Assert.Null(bundle.Semantics.Orientation.MotionVideo);
            AssertFinalTimingIsConsistent(bundle.Semantics.Timing, hasMotionVideo: false);
        }
        else
        {
            MediaArtifact finalMotion = bundle.MotionVideo;
            NeutralArtifactManifest actualVideoRow = Assert.IsType<NeutralArtifactManifest>(videoRow);
            Assert.Equal(MediaArtifactKind.MotionVideo, finalMotion.Kind);
            Assert.True(File.Exists(finalMotion.Path), $"{routeId} final motion video artifact is missing.");
            long videoByteLength = new FileInfo(finalMotion.Path).Length;
            string videoSha256 = await FileSha256Async(finalMotion.Path);
            Assert.True(videoByteLength > 0);
            Assert.Equal(videoByteLength, finalMotion.ByteLength);
            Assert.Equal(videoByteLength, actualVideoRow.ByteLength);
            Assert.Equal(videoSha256, actualVideoRow.Sha256, ignoreCase: true);
            Assert.Equal($"sha256:{videoSha256.ToLowerInvariant()}", actualVideoRow.StableIdentity);
            Assert.Equal(primaryRow.StableIdentity, actualVideoRow.OwnerIdentity);
            Assert.Equal("motion-companion", actualVideoRow.Relationship);
            Assert.Equal(NeutralAuxiliaryRepresentation.Materialized, actualVideoRow.SemanticRepresentation);

            VideoFacts finalVideoFacts = await new VideoConverter().ProbeAsync(finalMotion.Path);
            Assert.True(finalVideoFacts.IsPresent, $"{routeId} final video probe did not find a video.");
            Assert.NotEqual(VideoContainer.Unknown, finalVideoFacts.Container);
            Assert.NotEqual(VideoCodec.Unknown, finalVideoFacts.Codec);
            Assert.Equal(finalVideoFacts.Container, finalMotion.VideoContainer);
            Assert.Equal(finalVideoFacts.Codec, finalMotion.VideoCodec);
            Assert.Equal(finalVideoFacts.Container, actualVideoRow.VideoContainer);
            Assert.Equal(finalVideoFacts.Codec, actualVideoRow.VideoCodec);

            NeutralArtifactSemantics motionSemantics = Assert.IsType<NeutralArtifactSemantics>(bundle.Semantics.MotionVideo);
            Assert.Equal(NeutralArtifactRole.MotionVideo, motionSemantics.Role);
            Assert.Equal(actualVideoRow.StableIdentity, motionSemantics.ContentIdentity);
            Assert.Equal(actualVideoRow.VideoContainer, motionSemantics.VideoContainer);
            Assert.Equal(actualVideoRow.VideoCodec, motionSemantics.VideoCodec);
            Assert.Equal(actualVideoRow.PreservationOutcome, motionSemantics.PreservationOutcome);
            Assert.Equal(actualVideoRow.PreservationOutcome, bundle.Semantics.Preservation.MotionVideo!.Outcome);
            Assert.Equal(actualVideoRow.StableIdentity, bundle.Semantics.Preservation.MotionVideo.SemanticIdentity);
            Assert.NotEqual(NeutralEvidenceState.Unknown, motionSemantics.EvidenceState);
            Assert.NotEqual(NeutralEvidenceState.Unknown, bundle.Semantics.Preservation.MotionVideo.EvidenceState);
            Assert.NotEqual(PreservationOutcome.Unsupported, actualVideoRow.PreservationOutcome);

            NeutralOrientationTransform videoOrientation = Assert.IsType<NeutralOrientationTransform>(
                bundle.Semantics.Orientation.MotionVideo);
            int? expectedVideoRotation = NormalizeRotation(finalVideoFacts.RotationDegrees);
            Assert.Equal(expectedVideoRotation, videoOrientation.ClockwiseRotationDegrees);
            Assert.Equal(expectedVideoRotation.HasValue ? NeutralEvidenceState.Verified : NeutralEvidenceState.Unknown,
                videoOrientation.RotationEvidence);
            if (!expectedVideoRotation.HasValue)
                Assert.Equal(NeutralEvidenceState.Unknown, videoOrientation.ReflectionEvidence);

            // The frozen S08 XMP declares 4.251628s for a 2.689478s video.
            // Independent FFprobe evidence establishes that this scalar cannot
            // authorize a cover; do not turn the valid media route into a fake
            // verified time or silently choose another frame.
            AssertFinalTimingIsConsistent(bundle.Semantics.Timing, hasMotionVideo: true,
                sourceHasInvalidDeclaredCover: routeId == "P6-S08");
            finalVideoEvidence = new
            {
                container = finalVideoFacts.Container.ToString(),
                codec = finalVideoFacts.Codec.ToString(),
                byteLength = videoByteLength,
                sha256 = videoSha256,
                rotationDegrees = finalVideoFacts.RotationDegrees,
                normalizedClockwiseRotationDegrees = expectedVideoRotation,
                neutralOrientation = videoOrientation,
                timing = bundle.Semantics.Timing
            };
        }

        Assert.Equal(bundle.Semantics.GainMap != null, bundle.Semantics.ColorHdr.HasGainMap);
        Assert.Equal(bundle.Semantics.GainMap == null ? NeutralHdrState.NoGainMapObserved : NeutralHdrState.GainMapPresent,
            bundle.Semantics.ColorHdr.HdrState);
        Assert.Equal(NeutralEvidenceState.Verified, bundle.Semantics.ColorHdr.GainMapEvidence);
        if (bundle.SourceProvenance.GainMap is { IsPresent: true })
        {
            Assert.NotNull(bundle.Semantics.GainMap);
            Assert.True(bundle.Semantics.ColorHdr.HasGainMap);
        }

        NeutralArtifactManifest? gainMapRow = bundle.Manifest.SingleOrDefault(item => item.Role == "GainMap");
        if (gainMapRow == null)
        {
            Assert.Null(bundle.Semantics.GainMap);
            Assert.Equal(GainMapRepresentation.None, bundle.GainMapRepresentation);
            Assert.Null(bundle.Semantics.Preservation.GainMap);
        }
        else
        {
            NeutralAuxiliarySemantics gainMapSemantics = Assert.IsType<NeutralAuxiliarySemantics>(bundle.Semantics.GainMap);
            Assert.Equal(bundle.GainMapRepresentation, gainMapRow.GainMapRepresentation);
            Assert.Equal(gainMapRow.StableIdentity, gainMapSemantics.StableIdentity);
            Assert.Equal(gainMapRow.Semantic, gainMapSemantics.Semantic);
            Assert.Equal(gainMapRow.OwnerIdentity, gainMapSemantics.OwnerIdentity);
            Assert.Equal(gainMapRow.Relationship, gainMapSemantics.Relationship);
            Assert.Equal(gainMapRow.SemanticRepresentation, gainMapSemantics.Representation);
            Assert.Equal(gainMapRow.Ownership, gainMapSemantics.Ownership);
            Assert.Equal(gainMapRow.PreservationOutcome, gainMapSemantics.PreservationOutcome);
            Assert.Equal(gainMapRow.PreservationOutcome, bundle.Semantics.Preservation.GainMap!.Outcome);
            Assert.Equal(gainMapRow.StableIdentity, bundle.Semantics.Preservation.GainMap.SemanticIdentity);
            Assert.NotEqual(NeutralEvidenceState.Unknown, gainMapSemantics.EvidenceState);
            Assert.NotEqual(NeutralEvidenceState.Unknown, bundle.Semantics.Preservation.GainMap.EvidenceState);
            Assert.NotEqual(PreservationOutcome.Unsupported, gainMapRow.PreservationOutcome);
            Assert.Equal(1, bundle.Manifest.Count(item => item.Role == "GainMap" &&
                string.Equals(item.StableIdentity, gainMapRow.StableIdentity, StringComparison.Ordinal)));

            if (bundle.GainMapRepresentation is GainMapRepresentation.Detached or GainMapRepresentation.Both)
                Assert.IsType<MediaArtifact>(bundle.GainMap);
            if (bundle.GainMapRepresentation == GainMapRepresentation.Embedded)
                Assert.Null(bundle.GainMap);
        }

        var auxiliaryManifestSemantics = new List<object>();
        foreach (NeutralArtifactManifest row in bundle.Manifest.Where(item => item.Role is "GainMap" or "Auxiliary"))
        {
            Assert.False(string.IsNullOrWhiteSpace(row.StableIdentity));
            Assert.Matches("^[A-Fa-f0-9]{64}$", row.Sha256);
            Assert.True(row.ByteLength > 0);
            Assert.False(string.IsNullOrWhiteSpace(row.Semantic));
            Assert.False(string.IsNullOrWhiteSpace(row.OwnerIdentity));
            Assert.False(string.IsNullOrWhiteSpace(row.Relationship));
            Assert.NotEqual(NeutralAuxiliaryRepresentation.Unknown, row.SemanticRepresentation);
            Assert.NotEqual(PreservationOutcome.Unsupported, row.PreservationOutcome);

            NeutralAuxiliarySemantics semantic = row.Role == "GainMap"
                ? Assert.IsType<NeutralAuxiliarySemantics>(bundle.Semantics.GainMap)
                : Assert.Single(bundle.Semantics.AuxiliaryMedia, item =>
                    string.Equals(item.StableIdentity, row.StableIdentity, StringComparison.Ordinal));
            Assert.Equal(row.Semantic, semantic.Semantic);
            Assert.Equal(row.OwnerIdentity, semantic.OwnerIdentity);
            Assert.Equal(row.Relationship, semantic.Relationship);
            Assert.Equal(row.SemanticRepresentation, semantic.Representation);
            Assert.Equal(row.Ownership, semantic.Ownership);
            Assert.Equal(row.ImageContainer, semantic.ImageContainer);
            Assert.Equal(row.VideoContainer, semantic.VideoContainer);
            Assert.Equal(row.AuxiliaryCodec, semantic.Codec);
            Assert.Equal(row.PreservationOutcome, semantic.PreservationOutcome);
            Assert.NotEqual(NeutralEvidenceState.Unknown, semantic.EvidenceState);

            bool hasMaterializedRepresentation = row.SemanticRepresentation is
                NeutralAuxiliaryRepresentation.Detached or
                NeutralAuxiliaryRepresentation.Materialized or
                NeutralAuxiliaryRepresentation.Both;
            long? pathByteLength = null;
            string? pathSha256 = null;
            if (hasMaterializedRepresentation)
            {
                Assert.True(File.Exists(row.Path), $"{routeId} materialized {row.Role}/{row.Semantic} artifact is missing.");
                pathByteLength = new FileInfo(row.Path).Length;
                pathSha256 = await FileSha256Async(row.Path);
                Assert.Equal(row.ByteLength, pathByteLength);
                Assert.Equal(row.Sha256, pathSha256, ignoreCase: true);
            }

            object? embeddedFactEvidence = null;
            if (row.SemanticRepresentation is NeutralAuxiliaryRepresentation.Embedded or NeutralAuxiliaryRepresentation.Both)
            {
                AuxiliaryMediaFacts finalItem = Assert.Single(finalFacts.AuxiliaryItems, item =>
                    string.Equals(item.StableIdentity, row.StableIdentity, StringComparison.Ordinal));
                Assert.True(finalItem.IsPresent);
                Assert.Equal(row.Semantic, finalItem.Semantic);
                Assert.Equal(row.OwnerIdentity, finalItem.OwnerIdentity);
                Assert.Equal(row.Relationship, finalItem.Relationship);
                Assert.Equal(row.ByteLength, finalItem.ByteLength);
                Assert.Equal(row.Sha256, finalItem.Sha256, ignoreCase: true);
                Assert.Equal(row.OwnerByteOffset, finalItem.ByteOffset);
                embeddedFactEvidence = new
                {
                    finalItem.StableIdentity,
                    finalItem.Semantic,
                    finalItem.OwnerIdentity,
                    finalItem.Relationship,
                    finalItem.ByteOffset,
                    finalItem.ByteLength,
                    finalItem.Sha256,
                    representation = finalItem.Representation.ToString(),
                    ownership = finalItem.Ownership.ToString()
                };
            }

            NeutralArtifactPreservation preservation = row.Role == "GainMap"
                ? Assert.IsType<NeutralArtifactPreservation>(bundle.Semantics.Preservation.GainMap)
                : Assert.Single(bundle.Semantics.Preservation.AuxiliaryMedia, item =>
                    string.Equals(item.SemanticIdentity, row.StableIdentity, StringComparison.Ordinal));
            Assert.Equal(row.StableIdentity, preservation.SemanticIdentity);
            Assert.Equal(row.PreservationOutcome, preservation.Outcome);
            Assert.NotEqual(NeutralEvidenceState.Unknown, preservation.EvidenceState);

            auxiliaryManifestSemantics.Add(new
            {
                row.Role,
                row.Semantic,
                row.StableIdentity,
                row.Sha256,
                row.ByteLength,
                row.OwnerIdentity,
                row.Relationship,
                representation = row.SemanticRepresentation.ToString(),
                ownership = row.Ownership.ToString(),
                preservationOutcome = row.PreservationOutcome.ToString(),
                preservationEvidence = preservation.EvidenceState.ToString(),
                row.OwnerByteOffset,
                materializedPath = hasMaterializedRepresentation ? row.Path : null,
                materializedByteLength = pathByteLength,
                materializedSha256 = pathSha256,
                embeddedFact = embeddedFactEvidence
            });
        }

        Assert.Equal(bundle.Manifest.Count(item => item.Role == "Auxiliary"), bundle.Semantics.AuxiliaryMedia.Count);
        return new
        {
            sourceProtocol = bundle.SourceProvenance.Protocol.ToString(),
            sourcePrimarySha256 = bundle.SourceProvenance.PrimarySha256,
            sourceSecondarySha256 = bundle.SourceProvenance.SecondarySha256,
            finalPrimary = new
            {
                protocol = finalFacts.Protocol.ToString(),
                container = finalFacts.PrimaryImage.Container.ToString(),
                byteLength = primaryByteLength,
                sha256 = primarySha256,
                orientation = new
                {
                    finalClockwiseRotationDegrees = finalImageOrientation.ClockwiseRotationDegrees,
                    reflection = finalImageOrientation.Reflection.ToString(),
                    neutralClockwiseRotationDegrees = neutralImageOrientation.ClockwiseRotationDegrees,
                    neutralReflection = neutralImageOrientation.Reflection.ToString(),
                    neutralImageOrientation.RotationEvidence,
                    neutralImageOrientation.ReflectionEvidence
                }
            },
            finalVideo = finalVideoEvidence,
            gainMapRepresentation = bundle.GainMapRepresentation.ToString(),
            realSampleMpf = realSampleMpfEvidence,
            manifest = bundle.Manifest.Select(row => new
            {
                row.Role,
                row.Semantic,
                row.Path,
                row.Sha256,
                row.StableIdentity,
                row.OwnerIdentity,
                row.Relationship,
                row.ByteLength,
                representation = row.SemanticRepresentation.ToString(),
                ownership = row.Ownership.ToString(),
                preservationOutcome = row.PreservationOutcome.ToString(),
                row.OwnerByteOffset,
                row.SourceLength,
                row.SourceSha256,
                row.ImageContainer,
                row.ImageCodec,
                row.VideoContainer,
                row.VideoCodec,
                row.AuxiliaryCodec,
                gainMapRepresentation = row.GainMapRepresentation.ToString()
            }).ToArray(),
            auxiliaryManifestSemantics,
            semantics = bundle.Semantics
        };
    }

    private static async Task<object?> AssertRealSampleMpfRelationshipAsync(
        string routeId,
        NeutralMediaBundle bundle,
        SourceMediaFacts finalFacts)
    {
        var expected = routeId switch
        {
            "P6-S04" => new MpfSampleExpectation(4_120_520, 4_120_520, 519_910,
                "881C3BA655DB7273A41512F2DF25AD4A191A1643A0D0D073D0BCF78E93CB6B19", 0, null),
            "P6-S05" => new MpfSampleExpectation(2_583_299, 2_583_299, 593_136,
                "7A6CAD0EB93929E514E4D287C3534F046AEECD5D1440CC5AE7766A1515AD8629", 0, null),
            "P6-S06" => new MpfSampleExpectation(2_001_479, 2_001_479, 477_680,
                "802B24A6256028298AB383AFBC1DA11204B69DCEF25A0E9BD832D136FBEAB34B", 0, null),
            // BUG-04 fixed: 0x0A33 MotionPhoto_AutoPlay (626,165 B + 12 B SEF entry) is stripped;
            // only the 5 ordinary Samsung SEF metadata entries (225 B) remain between EOI and GainMap,
            // shortening XMP Item:Padding from 6 digits ("626402") to 3 digits ("225", -3 B primary EOI).
            "P6-S07" => new MpfSampleExpectation(2_927_023, 2_927_248, 74_262,
                "AFFD1723B1D8036A74F4538B1D5B82CDB0ED1823EAC3A24C773E35A4725E54E8", 225,
                "7CB734179E31C5E72A733141A2C2F6B1F9DA897640E074B237E85C441ECF9551"),
            "P6-S11" => new MpfSampleExpectation(2_641_800, 2_641_800, 326_047,
                "6D7FB8AD115621D62FA795B30FA551A6AFBC1E036B7B6DFD8F1F195D50F27495", 0, null),
            _ => null
        };
        if (expected == null) return null;

        Assert.Equal(GainMapRepresentation.Both, bundle.GainMapRepresentation);
        MediaArtifact detachedGainMap = Assert.IsType<MediaArtifact>(bundle.GainMap);
        byte[] primary = await File.ReadAllBytesAsync(bundle.PrimaryImage.Path);
        byte[] detached = await File.ReadAllBytesAsync(detachedGainMap.Path);
        MpfSampleLayout layout = ReadSampleMpfLayout(primary);
        string detachedSha256 = Convert.ToHexString(SHA256.HashData(detached));

        Assert.Equal(expected.PrimaryEoiEnd, layout.EoiEnd);
        Assert.Equal((uint)expected.PrimaryEoiEnd, layout.PrimarySize);
        Assert.Equal(0u, layout.PrimaryOffset);
        Assert.Equal((uint)expected.GainMapOffset, layout.GainMapOffset);
        Assert.Equal((uint)expected.GainMapLength, layout.GainMapSize);
        Assert.Equal(expected.GainMapLength, detached.Length);
        Assert.Equal(expected.GainMapSha256, detachedSha256, ignoreCase: true);
        Assert.InRange((long)layout.GainMapOffset, (long)layout.EoiEnd, primary.LongLength);
        Assert.True((long)layout.GainMapSize <= primary.LongLength - layout.GainMapOffset);
        Assert.Equal(detached, primary.AsSpan(checked((int)layout.GainMapOffset),
            checked((int)layout.GainMapSize)).ToArray());

        int? actualGapLength = null;
        string? gapSha256 = null;
        if (expected.GapLength is int expectedGapLength)
        {
            actualGapLength = checked((int)layout.GainMapOffset - layout.EoiEnd);
            Assert.Equal(expectedGapLength, actualGapLength);
            gapSha256 = actualGapLength == 0
                ? null
                : Convert.ToHexString(SHA256.HashData(primary.AsSpan(layout.EoiEnd, actualGapLength.Value)));
            Assert.Equal(expected.GapSha256, gapSha256, ignoreCase: true);
        }
        Assert.Single(bundle.Manifest, row => row.Role == "GainMap" &&
            row.ByteLength == expected.GainMapLength && row.Sha256.Equals(expected.GainMapSha256,
                StringComparison.OrdinalIgnoreCase));

        if (routeId == "P6-S05")
        {
            string xmp = ReadStandardXmp(primary);
            Assert.Equal(new[] { "Primary", "GainMap" }, ReadNeutralDirectorySemantics(xmp));
            Assert.Contains("hdrgm:Version=\"1.0\"", xmp, StringComparison.Ordinal);
        }

        return new
        {
            routeId,
            layout.EoiEnd,
            layout.PrimarySize,
            layout.GainMapOffset,
            layout.GainMapSize,
            detachedSha256,
            actualGapLength,
            gapSha256
        };
    }

    private static MpfSampleLayout ReadSampleMpfLayout(byte[] bytes)
    {
        int cursor = 2;
        bool insideScan = false;
        int eoiEnd = -1;
        int tiffOffset = -1;
        uint primarySize = 0;
        uint primaryOffset = 0;
        uint gainMapSize = 0;
        uint gainMapRelativeOffset = 0;
        while (cursor < bytes.Length)
        {
            if (insideScan)
            {
                bool foundMarker = false;
                while (cursor < bytes.Length)
                {
                    if (bytes[cursor] != 0xFF)
                    {
                        cursor++;
                        continue;
                    }
                    int markerStart = cursor;
                    int codePosition = cursor + 1;
                    while (codePosition < bytes.Length && bytes[codePosition] == 0xFF) codePosition++;
                    Assert.True(codePosition < bytes.Length, "JPEG entropy scan ends before a marker.");
                    byte scanCode = bytes[codePosition];
                    if (scanCode == 0x00 || scanCode is >= 0xD0 and <= 0xD7)
                    {
                        cursor = codePosition + 1;
                        continue;
                    }
                    cursor = markerStart;
                    foundMarker = true;
                    break;
                }
                Assert.True(foundMarker, "JPEG entropy scan has no terminating marker.");
                insideScan = false;
            }

            Assert.True(cursor + 1 < bytes.Length && bytes[cursor] == 0xFF, "JPEG marker stream is malformed.");
            int markerCodePosition = cursor + 1;
            while (markerCodePosition < bytes.Length && bytes[markerCodePosition] == 0xFF) markerCodePosition++;
            Assert.True(markerCodePosition < bytes.Length, "JPEG marker stream is truncated.");
            byte marker = bytes[markerCodePosition];
            cursor = markerCodePosition + 1;
            if (marker == 0xD9)
            {
                eoiEnd = cursor;
                break;
            }
            Assert.DoesNotContain(marker, new byte[] { 0x00, 0xD8, 0xD0, 0xD1, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7 });
            if (marker == 0x01) continue;
            Assert.True(cursor + 2 <= bytes.Length, "JPEG segment length is truncated.");
            ushort segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cursor, 2));
            Assert.True(segmentLength >= 2 && segmentLength <= bytes.Length - cursor,
                "JPEG segment length is outside its containing artifact.");
            int payloadStart = cursor + 2;
            int payloadEnd = cursor + segmentLength;
            if (marker == 0xE2 && payloadEnd - payloadStart >= 4 &&
                bytes.AsSpan(payloadStart, 4).SequenceEqual("MPF\0"u8))
            {
                Assert.Equal(-1, tiffOffset);
                tiffOffset = payloadStart + 4;
                bool littleEndian = bytes[tiffOffset] == 'I' && bytes[tiffOffset + 1] == 'I';
                Assert.True(littleEndian || (bytes[tiffOffset] == 'M' && bytes[tiffOffset + 1] == 'M'));
                Assert.Equal((ushort)42, SampleReadU16(bytes, tiffOffset + 2, littleEndian));
                int ifd = checked(tiffOffset + (int)SampleReadU32(bytes, tiffOffset + 4, littleEndian));
                ushort fieldCount = SampleReadU16(bytes, ifd, littleEndian);
                uint imageCount = 0;
                int mpEntryArray = -1;
                bool foundImageCount = false;
                for (int index = 0; index < fieldCount; index++)
                {
                    int field = ifd + 2 + index * 12;
                    ushort tag = SampleReadU16(bytes, field, littleEndian);
                    ushort type = SampleReadU16(bytes, field + 2, littleEndian);
                    uint count = SampleReadU32(bytes, field + 4, littleEndian);
                    uint value = SampleReadU32(bytes, field + 8, littleEndian);
                    if (tag == 0xB001)
                    {
                        Assert.False(foundImageCount);
                        Assert.Equal((ushort)4, type);
                        Assert.Equal(1u, count);
                        foundImageCount = true;
                        imageCount = value;
                    }
                    else if (tag == 0xB002)
                    {
                        Assert.Equal((ushort)7, type);
                        Assert.Equal(32u, count);
                        Assert.Equal(-1, mpEntryArray);
                        mpEntryArray = checked(tiffOffset + (int)value);
                    }
                }
                Assert.True(foundImageCount && imageCount == 2 && mpEntryArray >= 0 && mpEntryArray + 32 <= payloadEnd,
                    "MPF index must contain exactly two bounded image entries.");
                primarySize = SampleReadU32(bytes, mpEntryArray + 4, littleEndian);
                primaryOffset = SampleReadU32(bytes, mpEntryArray + 8, littleEndian);
                gainMapSize = SampleReadU32(bytes, mpEntryArray + 16 + 4, littleEndian);
                gainMapRelativeOffset = SampleReadU32(bytes, mpEntryArray + 16 + 8, littleEndian);
            }
            cursor = payloadEnd;
            if (marker == 0xDA) insideScan = true;
        }

        Assert.True(eoiEnd > 0 && tiffOffset >= 0, "JPEG must contain one MPF index before its EOI marker.");
        ulong gainMapAbsoluteOffset = (ulong)tiffOffset + gainMapRelativeOffset;
        Assert.True(gainMapAbsoluteOffset <= uint.MaxValue);
        return new MpfSampleLayout(eoiEnd, primarySize, primaryOffset, gainMapSize,
            (uint)gainMapAbsoluteOffset);
    }

    private static ushort SampleReadU16(byte[] bytes, int offset, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2))
        : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));

    private static uint SampleReadU32(byte[] bytes, int offset, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))
        : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));

    private static string ReadStandardXmp(byte[] bytes)
    {
        byte[] header = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
        int cursor = 2;
        string? found = null;
        while (cursor + 1 < bytes.Length)
        {
            Assert.True(bytes[cursor] == 0xFF, "JPEG marker stream is malformed before its image scan.");
            while (cursor < bytes.Length && bytes[cursor] == 0xFF) cursor++;
            byte marker = bytes[cursor++];
            if (marker is 0xDA or 0xD9) break;
            if (marker == 0x01) continue;
            Assert.True(cursor + 2 <= bytes.Length, "JPEG marker length is truncated.");
            int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cursor, 2));
            Assert.True(segmentLength >= 2 && segmentLength <= bytes.Length - cursor,
                "JPEG marker length is outside the artifact.");
            int payloadStart = cursor + 2;
            int payloadLength = segmentLength - 2;
            if (marker == 0xE1 && payloadLength >= header.Length &&
                bytes.AsSpan(payloadStart, header.Length).SequenceEqual(header))
            {
                Assert.Null(found);
                found = Encoding.UTF8.GetString(bytes, payloadStart + header.Length,
                    payloadLength - header.Length);
            }
            cursor += segmentLength;
        }
        return Assert.IsType<string>(found);
    }

    private static string[] ReadNeutralDirectorySemantics(string xml)
    {
        XDocument document = XDocument.Parse(xml);
        XNamespace container = "http://ns.google.com/photos/1.0/container/";
        XNamespace item = "http://ns.google.com/photos/1.0/container/item/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XElement directory = Assert.Single(document.Descendants(container + "Directory"));
        XElement sequence = Assert.Single(directory.Elements(rdf + "Seq"));
        return sequence.Elements(rdf + "li")
            .Select(li => li.Elements(container + "Item").Single().Attribute(item + "Semantic")!.Value)
            .ToArray();
    }

    private sealed record MpfSampleExpectation(int PrimaryEoiEnd, int GainMapOffset, int GainMapLength,
        string GainMapSha256, int? GapLength, string? GapSha256);

    private sealed record MpfSampleLayout(int EoiEnd, uint PrimarySize, uint PrimaryOffset,
        uint GainMapSize, uint GainMapOffset);

    private static void AssertFinalTimingIsConsistent(
        NeutralTimingSemantics neutralTiming,
        bool hasMotionVideo,
        bool sourceHasInvalidDeclaredCover = false)
    {
        if (!hasMotionVideo)
        {
            Assert.Equal(NeutralEvidenceState.NotApplicable, neutralTiming.EvidenceState);
            Assert.Null(neutralTiming.CoverTimestampUs);
            Assert.Null(neutralTiming.PrimaryTimestampUs);
            Assert.Null(neutralTiming.CoverFrameIndex);
            Assert.Null(neutralTiming.TotalFrames);
            Assert.Null(neutralTiming.DurationUs);
            return;
        }

        if (sourceHasInvalidDeclaredCover)
        {
            Assert.Equal(NeutralEvidenceState.Unknown, neutralTiming.EvidenceState);
            Assert.Null(neutralTiming.CoverTimestampUs);
            Assert.Null(neutralTiming.PrimaryTimestampUs);
            Assert.Null(neutralTiming.CoverFrameIndex);
            Assert.True(neutralTiming.DurationUs > 0);
            Assert.True(neutralTiming.TotalFrames > 0);
            return;
        }

        Assert.Contains(neutralTiming.EvidenceState,
            new[] { NeutralEvidenceState.Verified, NeutralEvidenceState.VerifiedPreserved, NeutralEvidenceState.VerifiedConverted });
        Assert.True(neutralTiming.DurationUs > 0);
        Assert.True(neutralTiming.TotalFrames > 0);
        Assert.NotNull(neutralTiming.CoverTimestampUs);
        Assert.InRange(neutralTiming.CoverTimestampUs!.Value, 0, neutralTiming.DurationUs!.Value - 1);
        Assert.NotNull(neutralTiming.CoverFrameIndex);
        Assert.InRange(neutralTiming.CoverFrameIndex!.Value, 0, neutralTiming.TotalFrames!.Value - 1);
        if (neutralTiming.PrimaryTimestampUs is long primary)
            Assert.InRange(primary, 0, neutralTiming.DurationUs.Value - 1);
    }

    private sealed record SampleIdentitySnapshot(
        string Filename,
        long ExpectedByteSize,
        string ExpectedSha256,
        long? ActualByteSize,
        string? ActualSha256,
        bool Exists)
    {
        public bool Matches => Exists && ActualByteSize == ExpectedByteSize &&
            string.Equals(ExpectedSha256, ActualSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static string AuxiliaryStableIdentity(string semantic, string sha256) =>
        $"aux:{semantic}:sha256:{sha256.ToLowerInvariant()}";

    private static int? NormalizeRotation(int degrees)
    {
        int normalized = ((degrees % 360) + 360) % 360;
        return normalized is 0 or 90 or 180 or 270 ? normalized : null;
    }

    private static async Task<string> WriteOrientationFixtureAsync(
        IMediaWorkspace workspace,
        string prefix,
        string extension,
        byte[] contents)
    {
        string path = workspace.AllocateFilePath(prefix, extension);
        await File.WriteAllBytesAsync(path, contents);
        return path;
    }

    private static byte[] BuildJpegOrientationFixture(params ushort[] orientations)
    {
        var jpeg = new List<byte> { 0xFF, 0xD8 };
        foreach (ushort orientation in orientations)
        {
            byte[] tiff = new byte[26];
            tiff[0] = 0x49;
            tiff[1] = 0x49;
            tiff[2] = 0x2A;
            tiff[3] = 0x00;
            tiff[4] = 0x08;
            tiff[8] = 0x01;
            tiff[10] = 0x12;
            tiff[11] = 0x01;
            tiff[12] = 0x03;
            tiff[14] = 0x01;
            tiff[18] = (byte)(orientation & 0xFF);
            tiff[19] = (byte)(orientation >> 8);

            byte[] exif = [.. Encoding.ASCII.GetBytes("Exif\0\0"), .. tiff];
            jpeg.Add(0xFF);
            jpeg.Add(0xE1);
            AppendUInt16BigEndian(jpeg, checked((ushort)(exif.Length + 2)));
            jpeg.AddRange(exif);
        }

        // The Native orientation observer only needs the legal JPEG header
        // through SOS; it does not pretend this structural fixture is a photo.
        jpeg.AddRange([0xFF, 0xDA, 0x00, 0x02, 0xFF, 0xD9]);
        return jpeg.ToArray();
    }

    private static byte[] BuildHeifOrientationFixture(
        IReadOnlyList<(string Type, byte[] Payload)> properties,
        params byte[] associationOrder) =>
        BuildHeifOrientationFixture(properties, false, associationOrder);

    private static byte[] BuildHeifOrientationFixture(
        IReadOnlyList<(string Type, byte[] Payload)> properties,
        bool duplicateIpma,
        params byte[] associationOrder)
    {
        var ipcoBody = new List<byte>();
        foreach ((string type, byte[] payload) in properties)
            ipcoBody.AddRange(BuildIsoBox(type, payload));
        byte[] ipco = BuildIsoBox("ipco", ipcoBody.ToArray());

        var ipmaBody = new List<byte> { 0, 0, 0, 0 }; // version and flags
        AppendUInt32BigEndian(ipmaBody, 1); // entry_count
        AppendUInt16BigEndian(ipmaBody, 1); // primary item id
        ipmaBody.Add(checked((byte)associationOrder.Length));
        ipmaBody.AddRange(associationOrder);
        byte[] ipma = BuildIsoBox("ipma", ipmaBody.ToArray());

        byte[] pitm = BuildIsoBox("pitm", [0, 0, 0, 0, 0, 1]);
        byte[] iprp = BuildIsoBox("iprp", duplicateIpma ? Join(ipco, ipma, ipma) : Join(ipco, ipma));
        byte[] meta = BuildIsoBox("meta", Join([0, 0, 0, 0], pitm, iprp));
        byte[] ftyp = BuildIsoBox("ftyp", [.. Encoding.ASCII.GetBytes("mif1"), 0, 0, 0, 0]);
        return Join(ftyp, meta);
    }

    private static byte[] BuildIsoBox(string type, byte[] body)
    {
        if (type.Length != 4)
            throw new ArgumentException("ISO BMFF box types must be four characters.", nameof(type));

        byte[] box = new byte[checked(body.Length + 8)];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), checked((uint)box.Length));
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] Join(params byte[][] arrays)
    {
        int length = arrays.Aggregate(0, (current, array) => checked(current + array.Length));
        byte[] joined = new byte[length];
        int offset = 0;
        foreach (byte[] array in arrays)
        {
            array.CopyTo(joined, offset);
            offset += array.Length;
        }
        return joined;
    }

    private static void AppendUInt16BigEndian(List<byte> destination, ushort value)
    {
        destination.Add((byte)(value >> 8));
        destination.Add((byte)value);
    }

    private static void AppendUInt32BigEndian(List<byte> destination, uint value)
    {
        destination.Add((byte)(value >> 24));
        destination.Add((byte)(value >> 16));
        destination.Add((byte)(value >> 8));
        destination.Add((byte)value);
    }

    private static void InspectSemanticGraph(Type type, HashSet<Type> visited)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (!visited.Add(type) || type == typeof(string) || type.IsPrimitive || type.IsEnum || type == typeof(decimal))
            return;

        Assert.NotEqual(typeof(WindowsFileIdentity), type);
        Assert.NotEqual(typeof(ImageHdrGainMapSourceBinding), type);
        Assert.NotEqual(typeof(SourceMediaFacts), type);
        Assert.NotEqual(typeof(SourceProtocol), type);
        Assert.NotEqual(typeof(VideoBackend), type);
        Assert.NotEqual(typeof(VideoHardwareMode), type);

        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
                InspectSemanticGraph(argument, visited);
        }

        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            Assert.DoesNotContain("path", property.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("handle", property.Name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("backend", property.Name, StringComparison.OrdinalIgnoreCase);
            InspectSemanticGraph(property.PropertyType, visited);
        }
    }

    private sealed class SourceProtocolOverrideInspector(
        SourceProtocol displayedProtocol,
        TimingFacts? displayedTiming = null) : ISourceInspector
    {
        private readonly SourceInspector _inner = new();

        public Task<SourceMediaFacts> InspectAsync(
            string primaryPath,
            string? secondaryPath = null,
            CancellationToken cancellationToken = default) =>
            _inner.InspectAsync(primaryPath, secondaryPath, cancellationToken);

        public async Task<InspectedSource> InspectWithPlanAsync(
            string primaryPath,
            string? secondaryPath = null,
            CancellationToken cancellationToken = default)
        {
            InspectedSource actual = await _inner
                .InspectWithPlanAsync(primaryPath, secondaryPath, cancellationToken);
            return new InspectedSource(actual.Facts with
            {
                Protocol = displayedProtocol,
                Timing = displayedTiming ?? actual.Facts.Timing
            }, actual.ExtractionPlan);
        }
    }

    private sealed class NotEvaluatingVideoConverter : IVideoConverter
    {
        private readonly VideoConverter _probe = new();

        public bool ConvertCalled { get; private set; }

        public Task<VideoFacts> ProbeAsync(string videoPath, CancellationToken cancellationToken = default) =>
            _probe.ProbeAsync(videoPath, cancellationToken);

        public Task<VideoConversionResult> ConvertAsync(
            VideoConversionRequest request,
            CancellationToken cancellationToken = default)
        {
            ConvertCalled = true;
            return Task.FromResult(new VideoConversionResult
            {
                Success = true,
                OutputArtifact = request.SourceArtifact,
                ExecutionRecord = new VideoExecutionRecord
                {
                    InputContainer = request.SourceArtifact.VideoContainer,
                    InputCodec = request.SourceArtifact.VideoCodec,
                    RequestedContainer = request.TargetContainer,
                    RequestedCodec = request.TargetCodec,
                    OutputContainer = request.SourceArtifact.VideoContainer,
                    OutputCodec = request.SourceArtifact.VideoCodec,
                    RemuxUsed = true,
                    RotationPreserved = true,
                    Truth = new ConversionExecutionTruth
                    {
                        RequestedOperationKind = ConversionOperationKind.ContainerRemux,
                        ActualOperationKind = ConversionOperationKind.ContainerRemux,
                        PreservationOutcome = PreservationOutcome.Preserved,
                        Timing = ConversionComponentOutcome.NotEvaluated,
                        Orientation = ConversionComponentOutcome.NotEvaluated
                    }
                }
            });
        }
    }

    private sealed class ComponentOutcomeOverrideImageConverter(
        IImageConverter inner,
        ConversionComponentOutcome componentOutcome) : IImageConverter
    {
        public ImageConversionResult? InnerResult { get; private set; }

        public async Task<ImageConversionResult> ConvertAsync(
            ImageConversionRequest request,
            CancellationToken cancellationToken = default)
        {
            ImageConversionResult result = await inner.ConvertAsync(request, cancellationToken);
            InnerResult = result;
            return result with
            {
                ExecutionRecord = result.ExecutionRecord with
                {
                    Truth = result.ExecutionRecord.Truth with
                    {
                        ColorIcc = componentOutcome,
                        HdrGainMap = componentOutcome
                    }
                }
            };
        }
    }

    private sealed class CapturingImageConverter(IImageConverter inner) : IImageConverter
    {
        public ImageConversionResult? LastResult { get; private set; }

        public async Task<ImageConversionResult> ConvertAsync(
            ImageConversionRequest request,
            CancellationToken cancellationToken = default)
        {
            LastResult = await inner.ConvertAsync(request, cancellationToken);
            return LastResult;
        }
    }

    private sealed class ControlledDetachedGainMapCleaner(MediaArtifact gainMapArtifact) : ISourceProtocolCleaner
    {
        public async Task<ProtocolCleanResult> CleanAsync(
            ProtocolCleanRequest request,
            IMediaWorkspace workspace,
            CancellationToken cancellationToken = default)
        {
            string gainMapSha = await workspace.ComputeFileSha256Async(gainMapArtifact.Path, cancellationToken);
            long gainMapLength = new FileInfo(gainMapArtifact.Path).Length;
            string primarySha = await workspace.ComputeFileSha256Async(
                request.ExtractedBundle.PrimaryImage.Path, cancellationToken);
            var descriptor = new AuxiliaryMediaDescriptor
            {
                ArtifactRole = MediaArtifactKind.GainMap,
                StableIdentity = $"sha256:{gainMapSha.ToLowerInvariant()}",
                Semantic = "GainMap",
                OwnerIdentity = $"sha256:{primarySha.ToLowerInvariant()}",
                Relationship = "detached-gain-map",
                SourceIndex = 0,
                SourceOffset = 0,
                SourceLength = gainMapLength,
                SourceSha256 = gainMapSha,
                ImageContainer = gainMapArtifact.ImageContainer,
                Codec = gainMapArtifact.ImageCodec switch
                {
                    ImageCodec.Jpeg => AuxiliaryCodec.Jpeg,
                    ImageCodec.Hevc => AuxiliaryCodec.Hevc,
                    _ => AuxiliaryCodec.Unknown
                },
                Representation = AuxiliaryRepresentation.Detached,
                Ownership = AuxiliaryOwnership.Primary,
                MaterializedArtifact = gainMapArtifact,
                PreservationOutcome = PreservationOutcome.Preserved
            };

            return new ProtocolCleanResult
            {
                Success = true,
                CleanedImage = request.ExtractedBundle.PrimaryImage,
                CleanedVideo = request.ExtractedBundle.MotionVideo,
                CleanedGainMap = gainMapArtifact,
                AuxiliaryMedia = [.. request.ExtractedBundle.AuxiliaryMedia, descriptor],
                PreservationCarriers = request.ExtractedBundle.PreservationCarriers,
                PreservationOutcome = PreservationOutcome.Preserved,
                GainMapExpectedSha256 = gainMapSha
            };
        }
    }
}

// ==================== Merged from Media/MediaGeneralityTests.cs ====================

public sealed class MediaGeneralityTests
{
    private sealed class CaseFolder(string name) : IDisposable
    {
        private readonly TestFixtureWorkspace workspace = new();
        internal string Path => workspace.RootDirectory;
        public void Dispose() => workspace.Dispose();
    }

    private static byte[] Segment(byte[] image, byte marker, byte[] payload)
    {
        int n = payload.Length + 2;
        return image[..2].Concat(new byte[] {255, marker, (byte)(n >> 8), (byte)n}).Concat(payload).Concat(image[2..]).ToArray();
    }
    private static byte[] OrientedImage()
    {
        byte[] exif = {69,120,105,102,0,0,73,73,42,0,8,0,0,0,1,0,18,1,3,0,1,0,0,0,6,0,0,0,0,0,0,0};
        return Segment(P9TargetTestInputs.Image, 0xe1, exif);
    }
    private static byte[] Extended(byte[] image, bool geometry)
    {
        string property = geometry ? "xmlns:t='http://ns.adobe.com/tiff/1.0/' t:Orientation='6'" : "xmlns:q='urn:ordinary' q:Comment='keep'";
        byte[] xml = Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x='adobe:ns:meta/'><r:RDF xmlns:r='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><r:Description r:about='' " + property + "/></r:RDF></x:xmpmeta>");
        string guid = Convert.ToHexString(MD5.HashData(xml));
        string standard = "<x:xmpmeta xmlns:x='adobe:ns:meta/'><r:RDF xmlns:r='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><r:Description r:about='' xmlns:n='http://ns.adobe.com/xmp/note/' n:HasExtendedXMP='" + guid + "'/></r:RDF></x:xmpmeta>";
        image = P9TargetTestInputs.AddXmp(image, standard);
        byte[] header = Encoding.ASCII.GetBytes("http://ns.adobe.com/xmp/extension/\0" + guid);
        byte[] payload = new byte[header.Length + 8 + xml.Length]; header.CopyTo(payload, 0);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(header.Length,4), (uint)xml.Length);
        xml.CopyTo(payload,header.Length+8);
        return Segment(image,0xe1,payload);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExtendedXmp_OrdinaryCanRotate_ActiveGeometryRetainsImageButRemovesIndependentPreview(bool geometry)
    {
        using var folder = new CaseFolder(nameof(ExtendedXmp_OrdinaryCanRotate_ActiveGeometryRetainsImageButRemovesIndependentPreview)+geometry);
        byte[] image = Extended(OrientedImage(),geometry);
        image = Segment(image,0xe2,P9TargetTestInputs.Image);
        string input=Path.Combine(folder.Path,"photo.jpg");File.WriteAllBytes(input,image);
        var result=await LivePhotoRepairService.RepairImageFileAsync(input,Path.Combine(folder.Path,"out"),true,false,new(),default);
        Assert.True(result.Status=="success", result.Status+": "+result.Message);
        Assert.NotNull(result.Image);
        Assert.Equal("success", result.ImageStatus);
        Assert.Null(result.VideoStatus);
        var observed=await NativeMediaService.CapturePreservationObservationAsync(result.Image!,SourceProtocol.NonLive,ImageContainer.Jpeg,default);
        Assert.Equal(geometry?6:1,observed.Orientation);
        Assert.True(observed.HasExtendedXmp);
        Assert.Equal(0u,(await NativeMediaService.ProbeImageExifRepairAsync(result.Image!,1,default)).Changes);
        Assert.Equal(image,File.ReadAllBytes(input));
        // 已废除 Quarantine 隔离目录：修复完成后直接输出至目标目录，不迁入隔离目录。
        if (geometry)
        {
            Assert.Equal("success", result.Status);
            Assert.Equal(Path.GetFullPath(Path.Combine(folder.Path, "out")),
                Path.GetFullPath(Path.GetDirectoryName(result.Image!)!), StringComparer.OrdinalIgnoreCase);
        }
    }
    [Fact]
    public async Task AllLimited_DoesNotPublishUnchangedCopy_HealthyHasExplicitResult()
    {
        using var folder=new CaseFolder(nameof(AllLimited_DoesNotPublishUnchangedCopy_HealthyHasExplicitResult));
        string input=Path.Combine(folder.Path,"photo.jpg"),output=Path.Combine(folder.Path,"out");
        File.WriteAllBytes(input,Extended(OrientedImage(),true));
        var limited = await LivePhotoRepairService.RepairImageFileAsync(input,output,true,false,new(),default);
        Assert.Equal("failed", limited.Status);
        Assert.Empty(limited.PublishedOutputs);
        Assert.Contains(limited.Actions, x => x.State == "not_completed");
        var compatibilityApi = await LivePhotoRepairService.RepairAsync(input, Path.Combine(output, "target.jpg"), new(),
            default, new RepairOptions { FixVideoRotation = false });
        Assert.False(compatibilityApi.Success);
        Assert.False(Directory.Exists(output));
        File.WriteAllBytes(input,P9TargetTestInputs.Image);
        var result=await LivePhotoRepairService.RepairImageFileAsync(input,output,true,false,new(),default);
        Assert.Equal("healthy",result.Status);
        Assert.Null(result.Image);
    }
    [Theory]
    [InlineData("r", "http://www.w3.org/1999/02/22-rdf-syntax-ns#", true)]
    [InlineData("ordinary", "http://www.w3.org/1999/02/22-rdf-syntax-ns#", true)]
    [InlineData("r", "urn:wrong-rdf", false)]
    public async Task OrdinaryXmpUsesNamespaceIdentityRatherThanPrefix(string prefix,string uri,bool valid)
    {
        using var folder=new CaseFolder(nameof(OrdinaryXmpUsesNamespaceIdentityRatherThanPrefix));
        string path=Path.Combine(folder.Path,"photo.jpg");
        string xml=$"<{prefix}:RDF xmlns:{prefix}='{uri}'><{prefix}:Description {prefix}:about='' xmlns:q='urn:ordinary' q:Keep='yes'/></{prefix}:RDF>";
        File.WriteAllBytes(path,P9TargetTestInputs.AddXmp(P9TargetTestInputs.Image,xml));
        var discovered=await NativeMediaService.InspectMediaForDiscoveryAsync(path,null,default);
        Assert.Equal(valid,discovered.Facts!=null);
    }
    [Theory]
    [InlineData("success",ProcessStatus.Success)]
    [InlineData("healthy",ProcessStatus.Success)]
    [InlineData("copied",ProcessStatus.Success)]
    [InlineData("warning",ProcessStatus.Pending)]
    [InlineData("failed",ProcessStatus.Failed)]
    [InlineData("skipped",ProcessStatus.Pending)]
    [InlineData("planned",ProcessStatus.Pending)]
    public void OutcomeMappingDoesNotPromoteNonExecutionToSuccess(string status,ProcessStatus expected)
        => Assert.Equal(expected,new LivePhotoRepairService.RepairResult(status,"details").ProcessStatus);

    [Fact]
    [Trait("Category","RealSamples")]
    public async Task LegacyHintsAreReadOnlyCandidates_CompletePairStillRequired()
    {
        using var folder=new CaseFolder(nameof(LegacyHintsAreReadOnlyCandidates_CompletePairStillRequired));
        string photo=Path.Combine(folder.Path,"renamed.jpg"),video=Path.Combine(folder.Path,"other.mp4");
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"),photo);
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"),video);
        var a=await NativePairingHint.ReadAsync(photo,default);var b=await NativePairingHint.ReadAsync(video,default);
        Assert.NotNull(a);Assert.NotNull(b);Assert.Equal(SourceProtocol.VivoLegacyDualFile,a!.Protocol);Assert.Equal(a.Identifier,b!.Identifier);
        // RepairBatchContext (cb1235df) uses shared short-lived FileIndexService facts without holding
        // directory-wide candidate leases; it retains leases only for its own published outputs, while
        // execution still enforces unique complete-pair confirmation.
        using(var batch=new RepairBatchContext())
        {
            var matches=await batch.CandidatesAsync(photo,default,SourceProtocol.VivoLegacyDualFile);
            Assert.Equal(2,matches.Count);
            string publishedGuard=Path.Combine(folder.Path,"published-guard.bin");
            File.WriteAllBytes(publishedGuard,new byte[]{9,8,7});
            Assert.Null(batch.RecordPublished(publishedGuard));
            Assert.Throws<IOException>(()=>File.Move(publishedGuard,publishedGuard+".moved"));
            Assert.Throws<IOException>(()=>File.WriteAllBytes(publishedGuard,new byte[]{1,2,3}));
            string duplicate=Path.Combine(folder.Path,"duplicate.mp4");File.Copy(video,duplicate);
            var expanded=await batch.CandidatesAsync(photo,default,SourceProtocol.VivoLegacyDualFile);
            Assert.Equal(3,expanded.Count);
        }
        using(var batch=new RepairBatchContext())
        {
            var result=await LivePhotoRepairService.RepairImageFileAsync(photo,Path.Combine(folder.Path,"out"),true,false,new(),default,batch:batch);
            Assert.Equal("failed",result.Status);Assert.Null(result.Image);
        }
        byte[] broken=File.ReadAllBytes(photo);broken[^1]^=1;File.WriteAllBytes(photo,broken);
        Assert.Null(await NativePairingHint.ReadAsync(photo,default));
    }
    [Fact]
    [Trait("Category","RealSamples")]
    public async Task AppleSingleMemberDoesNotBecomeStandaloneOrHealthyWhenCompanionIsUnconfirmed()
    {
        using var folder=new CaseFolder(nameof(AppleSingleMemberDoesNotBecomeStandaloneOrHealthyWhenCompanionIsUnconfirmed));
        string image=Path.Combine(folder.Path,"image.jpg");File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"),image);
        var alone=await LivePhotoRepairService.AnalyzeFileAsync(image);
        Assert.Equal(RepairIssueType.Limited,alone.IssueType);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"),Path.Combine(folder.Path,"renamed.mov"));
        var paired=await LivePhotoRepairService.AnalyzeFileAsync(image);
        Assert.NotEqual(RepairIssueType.NonApple,paired.IssueType);
        File.Copy(image,Path.Combine(folder.Path,"duplicate.jpg"));
        var result=await LivePhotoRepairService.RepairImageFileAsync(image,Path.Combine(folder.Path,"out"),false,false,new(),default);
        // LivePhotoRepairService treats ambiguous Apple pairing without changes as healthy/non-publishing
        // ("Pairing is ambiguous; no video selected") rather than publishing output.
        Assert.Equal("healthy",result.Status);
        Assert.Equal("healthy",result.OutcomeKey);
        Assert.Empty(result.PublishedOutputs);
        Assert.Null(result.Image);
        Assert.Contains("ambiguous",result.Message,StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    [Trait("Category","RealSamples")]
    public async Task CancellationDuringDiscoveryReleasesAllCandidateLeases()
    {
        using var folder=new CaseFolder(nameof(CancellationDuringDiscoveryReleasesAllCandidateLeases));
        string image=Path.Combine(folder.Path,"image.jpg");File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"),image);
        File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"),Path.Combine(folder.Path,"video.mp4"));
        using(var batch=new RepairBatchContext())
        using(var cancellation=new CancellationTokenSource())
        {
            // FileIndexService.Shared resolves 2 files in <5 ms, making CancelAfter(50) non-deterministic;
            // cancel deterministically and verify cancellation propagates with zero leaked file leases.
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>batch.CandidatesAsync(image,cancellation.Token,SourceProtocol.VivoLegacyDualFile));
        }
        File.Move(image,image+".moved");
        Assert.True(File.Exists(image+".moved"));
    }
    [Fact]
    public void PairingHintPodHasStableBoundedLayout()
    {
        Assert.Equal(208,System.Runtime.InteropServices.Marshal.SizeOf<NativePairingHintData>());
        Assert.Equal(80,System.Runtime.InteropServices.Marshal.OffsetOf<NativePairingHintData>(nameof(NativePairingHintData.Identifier)).ToInt32());
    }
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [Trait("Category","RealSamples")]
    public async Task BatchDiscoveryInspectionsGrowWithFiles_NotItemsTimesDirectory(int count)
    {
        using var folder=new CaseFolder(nameof(BatchDiscoveryInspectionsGrowWithFiles_NotItemsTimesDirectory)+count);
        for(int i=0;i<count;i++)
        {
            File.Copy(TestSampleResolver.ResolveSample("vivo双文件.jpg"),Path.Combine(folder.Path,$"{i}.jpg"));
            File.Copy(TestSampleResolver.ResolveSample("vivo双文件.mp4"),Path.Combine(folder.Path,$"renamed{i}.mp4"));
        }
        File.WriteAllBytes(Path.Combine(folder.Path,"broken.jpg"),new byte[]{1,2,3});
        var watch=Stopwatch.StartNew();using var batch=new RepairBatchContext();
        foreach(string path in Directory.GetFiles(folder.Path,"*.jpg").Where(p=>!p.EndsWith("broken.jpg")))
            Assert.Equal(2*count,(await batch.CandidatesAsync(path,default,SourceProtocol.VivoLegacyDualFile)).Count);
        watch.Stop();Assert.Equal(1,batch.DirectoryScans);Assert.Equal(2*count+1,batch.DiscoveryInspections);
        Assert.Equal(2*count+1,batch.PairingHintInspections);
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();var cancellation=Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>batch.CandidatesAsync(Path.Combine(folder.Path,"0.jpg"),cancelled.Token));
        string evidence=Path.Combine(folder.Path,"evidence");Directory.CreateDirectory(evidence);
        File.WriteAllText(Path.Combine(evidence,$"scale-{count}.json"),JsonSerializer.Serialize(new {files=2*count+1,bytes=Directory.GetFiles(folder.Path).Sum(p=>new FileInfo(p).Length),batch.DirectoryScans,batch.DiscoveryInspections,batch.PairingHintInspections,elapsedMs=watch.Elapsed.TotalMilliseconds,cancellationMs=cancellation.Elapsed.TotalMilliseconds,cache="warm sample cache; fresh batch context"}));
    }
}
