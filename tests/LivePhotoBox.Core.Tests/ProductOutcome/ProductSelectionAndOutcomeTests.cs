using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P8CapabilityQueryTests.cs ====================

public sealed class P8CapabilityQueryTests
{
    [Fact]
    public void CopyRequest_DoesNotDependOnMfOrTranscodeCapability()
    {
        var result = ProductCapabilityQuery.Assess(Requirement(VideoCodec.Copy), Runtime(
            Identity(NativeRuntimeOperationClass.VideoRemux, true),
            Identity(NativeRuntimeOperationClass.VideoTranscodeSdrH264, false)));
        Assert.Equal(ProductCapabilityAvailability.Available, result.Availability);
        Assert.Equal(NativeRuntimeOperationClass.VideoRemux, Assert.Single(result.Components).Operation);
        Assert.True(result.RequiresRequestValidation);
    }

    [Fact]
    public void CoarseH264Unavailable_DoesNotRejectSupportedSubsetOrPassthrough()
    {
        var result = ProductCapabilityQuery.Assess(Requirement(VideoCodec.H264), Runtime(
            Identity(NativeRuntimeOperationClass.VideoTranscodeSdrH264, false)));
        Assert.Equal(ProductCapabilityAvailability.Unknown, result.Availability);
        Assert.Equal(ProductCapabilityAvailability.Unknown, Assert.Single(result.Components).Availability);
        Assert.True(result.RequiresRequestValidation);
    }

    [Fact]
    public void MissingIdentity_IsUnknownRatherThanAssumedSupported()
    {
        var result = ProductCapabilityQuery.Assess(Requirement(VideoCodec.H264), Runtime());
        Assert.Equal(ProductCapabilityAvailability.Unknown, result.Availability);
        Assert.Null(Assert.Single(result.Components).RuntimeIdentity);
    }

    [Fact]
    public void RuntimeUnavailable_IsExplicitAndRetainsDiagnostic()
    {
        var runtime = new NativeRuntimeInfo(false, 0, null, null, null, 0, [], "ABI or deployment unavailable");
        var result = ProductCapabilityQuery.Assess(Requirement(VideoCodec.Copy), runtime);
        Assert.Equal(ProductCapabilityAvailability.Unavailable, result.Availability);
        Assert.Equal("ABI or deployment unavailable", result.Diagnostic);
    }

    [Fact]
    public void AvailableMediaBackends_DoNotPromiseWriterOrPreservationSupport()
    {
        var profile = OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4);
        var result = ProductCapabilityQuery.Assess(profile.MediaRequirement, Runtime(
            Identity(NativeRuntimeOperationClass.HeicCodec, true),
            Identity(NativeRuntimeOperationClass.VideoRemux, true)), profile);
        Assert.Same(profile, result.OutputProfile);
        Assert.Equal(ProductCapabilityAvailability.Available, result.Availability);
        Assert.True(result.RequiresRequestValidation);
        Assert.Contains("writer validation still required", result.Diagnostic);
    }

    [Fact]
    public void MissingEncoder_DoesNotProhibitAlreadyCompatibleMedia()
    {
        var result = ProductCapabilityQuery.Assess(Requirement(VideoCodec.Hevc), Runtime(
            Identity(NativeRuntimeOperationClass.VideoTranscodeSdrHevc, false)));
        Assert.Equal(ProductCapabilityAvailability.Unavailable, Assert.Single(result.Components).Availability);
        Assert.Equal(ProductCapabilityAvailability.Unknown, result.Availability);
    }

    [Fact]
    public void Query_RejectsUnknownSplitSelectionBeforeNativeProbe() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ProductCapabilityQuery.Query((SplitMediaFormat)int.MaxValue));

    private static MediaFormatRequirement Requirement(VideoCodec codec) => new()
    {
        ImageContainer = ImageContainer.Unknown,
        VideoContainer = VideoContainer.Mp4,
        VideoCodec = codec
    };

    private static NativeRuntimeInfo Runtime(params NativeRuntimeCapabilityIdentity[] identities) =>
        new(true, NativeRuntime.SupportedAbiVersion, "synthetic-query", null, null, 0, identities, null);

    private static NativeRuntimeCapabilityIdentity Identity(NativeRuntimeOperationClass operation, bool available) =>
        new(operation, NativeRuntimeBackend.Unknown, NativeRuntimeCodec.Unknown, available, 0, false,
            "synthetic-query", "Observational capability; no conversion executed.");
}

// ==================== Merged from Media/P8ControlledFallbackDiagnosticsTests.cs ====================

public sealed class P8ControlledFallbackDiagnosticsTests
{
    [Theory]
    [InlineData("s1v", "H10.10.9.18.9.L", "A8.8.1.1.1.L", true)]
    [InlineData("s1c", "H10.10.9.18.9.L", "A8.8.1.1.1.L", false)]
    [InlineData("s1v", "H10.10.9.18.9.F", "A8.8.1.1.1.L", true)]
    [InlineData("s1v", "H10.10.9.18.9.L", "H10.10.9.18.9.L", false)]
    [InlineData("s1v", "H8.8.1.1.1.L", "A8.8.1.1.1.L", false)]
    public void HlgDegradationRequiresValidatedInputAndSdrOutput(string stage, string input, string output, bool degraded)
    {
        var actual = NativeMediaService.ProjectVideoDiagnostics(VideoBackend.MinimalLibav,
            VideoHardwareMode.SoftwareForced, false,
            $"{stage}|9.0.1|libx264|i{input}|o{output}", "Native color-managed conversion.");
        Assert.True(actual.IdentityValid);
        Assert.Equal(degraded, actual.HdrDegradedToSdr);
    }

    [Theory]
    [InlineData("s1s", "?", false)]
    [InlineData("s1c", "libx264", true)]
    [InlineData("s1v", "libx264", true)]
    public void SyntheticFallbackDiagnostics_RetainSelectionCandidateAndActualIdentity(
        string stage, string encoder, bool candidate)
    {
        string output = stage == "s1v" ? "A8.8.1.1.1.L" : "?";
        var actual = NativeMediaService.ProjectVideoDiagnostics(VideoBackend.MinimalLibav,
            VideoHardwareMode.SoftwareForced, true,
            $"{stage}|9.0.1|{encoder}|iA8.8.1.1.1.L|o{output}",
            "MFComponentMissing: controlled x264 route; Synthetic diagnostic projection.");
        Assert.True(actual.IdentityValid);
        Assert.True(actual.HardwareFallbackOccurred);
        Assert.True(actual.MinimalLibavSelected);
        Assert.Equal(candidate, actual.OutputCandidateObserved);
        Assert.Equal("9.0.1", actual.BackendVersion);
        Assert.Contains("MFComponentMissing", actual.HardwareFallbackReason, StringComparison.Ordinal);
        if (encoder == "libx264") Assert.Equal("minimal-libav/libx264", actual.SelectedEncoder);
        else Assert.Equal("minimal-libav/selected-encoder-unknown", actual.SelectedEncoder);
        Assert.Contains("H.264;lumaDepth=8", actual.InputProfile, StringComparison.Ordinal);
        Assert.Equal(stage != "s1v", actual.OutputProfile == "Unknown");
    }

    [Fact]
    public void SyntheticSemanticSidecarDiagnostics_DoNotInventFallback()
    {
        var actual = NativeMediaService.ProjectVideoDiagnostics(VideoBackend.MinimalLibav,
            VideoHardwareMode.SoftwareForced, false,
            "s1v|9.0.1|libx264|iH8.8.1.1.1.L|oA8.8.1.1.1.L", "Native source-profile route; no fallback.");
        Assert.True(actual.IdentityValid);
        Assert.False(actual.HardwareFallbackOccurred);
        Assert.Equal("minimal-libav/P7-R4-HEVC-v2/libx264", actual.SelectedEncoder);
    }

    [Fact]
    public void SyntheticInvalidIdentity_IsNotPromotedByFallbackFlag()
    {
        var actual = NativeMediaService.ProjectVideoDiagnostics(VideoBackend.MinimalLibav,
            VideoHardwareMode.SoftwareForced, true, "invalid", "MFComponentMissing: Synthetic.");
        Assert.False(actual.IdentityValid);
        Assert.False(actual.OutputCandidateObserved);
        Assert.Empty(actual.BackendVersion);
    }
}

// ==================== Merged from Media/P8ExplicitMediaPreparationTests.cs ====================

public sealed class P8ExplicitMediaPreparationTests
{
    [Theory]
    [InlineData(OutputMediaFormat.JpegMp4)]
    [InlineData(OutputMediaFormat.JpegMov)]
    [Trait("Category", "DerivedRealSamples")]
    public async Task ExplicitOrdinaryPair_PreparesNeutralAndPublishesWithoutInventingSourceLivePair(OutputMediaFormat format)
    {
        string inputs = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT")
            ?? throw new InvalidOperationException("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT must identify the frozen, derived non-live image/video inputs.");
        string image = Path.Combine(inputs, "image.jpg");
        string video = Path.Combine(inputs, "video.mp4");
        Assert.True(File.Exists(image));
        Assert.True(File.Exists(video));
        string imageBefore = Hash(image), videoBefore = Hash(video);
        var inspector = new SourceInspector();
        var source = await inspector.InspectAsync(image, video);
        Assert.Equal(SourceProtocol.NonLive, source.Protocol);
        Assert.Null(source.MotionVideo);
        Assert.Null(source.PairingIdentifier);
        var selection = await LivePhotoMergeScanService.PrepareExplicitMediaSelectionAsync(image, video, CancellationToken.None);
        Assert.NotNull(selection);
        Assert.Equal(LivePhotoBox.Models.LivePhotoProtocolType.Unknown, selection.Protocol);
        Assert.Equal(LivePhotoBox.Models.LivePhotoDetectionMethod.ExplicitMediaSelection, selection.DetectionMethod);
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, format);
        using var workspace = new MediaWorkspace();
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(image, video, workspace, profile.MediaRequirement);
        Assert.Equal(SourceProtocol.NonLive, bundle.SourceProvenance.Protocol);
        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(profile.MediaRequirement.VideoContainer, bundle.MotionVideo.VideoContainer);
        Assert.Equal(NeutralEvidenceState.NotApplicable, bundle.Semantics.Timing.EvidenceState);
        Assert.True(bundle.Semantics.Timing.DurationUs > 0);
        Assert.Contains(bundle.Manifest, row => row.Role == "MotionVideo" && row.ByteLength > 0 && row.Sha256.Length == 64);

        string output = Path.Combine(workspace.RootDirectory, "composed.jpg");
        var result = await LivePhotoMergeRunnerService.ProcessSinglePairAsync(image, video, "composed", 1,
            new LivePhotoMergeRunOptions { OutputDirectory = workspace.RootDirectory, OutputProfile = profile,
                OutputFilePath = output, OverwriteExisting = false }, workspace.RootDirectory, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Details);
        Assert.True(File.Exists(output));
        Assert.Equal(imageBefore, Hash(image));
        Assert.Equal(videoBefore, Hash(video));
    }

    [Fact]
    public async Task ExplicitOrdinaryPair_MalformedCompanionCannotBecomeSourceAuthorityOrPublish()
    {
        string inputs = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT")
            ?? throw new InvalidOperationException("Required derived inputs missing.");
        using var workspace = new MediaWorkspace();
        using var inputsWorkspace = new LivePhotoBox.Core.Tests.Support.TestFixtureWorkspace();
        string malformed = Path.Combine(inputsWorkspace.RootDirectory, "malformed.mp4");
        await File.WriteAllTextAsync(malformed, "not an MP4");
        string output = Path.Combine(workspace.RootDirectory, "must-not-exist.jpg");
        var result = await LivePhotoMergeRunnerService.ProcessSinglePairAsync(Path.Combine(inputs, "image.jpg"),
            malformed, "invalid", 1, new LivePhotoMergeRunOptions { OutputDirectory = workspace.RootDirectory,
                OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
                OutputFilePath = output }, workspace.RootDirectory, CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.False(File.Exists(output));
        Assert.Equal("not an MP4", await File.ReadAllTextAsync(malformed));
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}

// ==================== Merged from Media/P8ProductOutcomeTests.cs ====================

public sealed class P8ProductOutcomeTests
{
    [Fact]
    public void ProductBoundaryDistinguishesEnvironmentInternalIoAndCancellation()
    {
        Assert.Equal(ProductFailureCategory.Environment, ProductOutcomeCompletion.Failure(new DllNotFoundException("missing component"), ProductOperationStage.Inspection).Category);
        Assert.Equal(ProductFailureCategory.Internal, ProductOutcomeCompletion.Failure(new InvalidOperationException("internal invariant"), ProductOperationStage.Writer).Category);
        Assert.Equal(ProductFailureCategory.Io, ProductOutcomeCompletion.Failure(new UnauthorizedAccessException("denied"), ProductOperationStage.Extraction).Category);
        Assert.Equal(ProductFailureCategory.Cancelled, ProductOutcomeCompletion.Failure(new OperationCanceledException(), ProductOperationStage.Writer).Category);
    }

    [Fact]
    public async Task OrdinarySingleImageIsAClassifiedRefusalWithoutThrowingInspectionExceptions()
    {
        using var workspace = new TestFixtureWorkspace();
        var raised = new System.Collections.Concurrent.ConcurrentBag<SourceInspectionException>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer = (_, e) =>
        { if (e.Exception is SourceInspectionException inspection) raised.Add(inspection); };
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            string output = Path.Combine(workspace.RootDirectory, "no-output");
            var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                Image(), "", "ordinary", 1, Options(output), CancellationToken.None);
            Assert.Equal(ProductOperationStatus.Unsupported, result.Status);
            Assert.Contains("No motion video", result.Details);
            Assert.Empty(result.CommittedOutputs);
            Assert.False(Directory.Exists(output));
            Assert.Empty(raised);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
    }

    [Theory]
    [InlineData(SourceInspectionFailureCategory.Unsupported, "Unsupported")]
    [InlineData(SourceInspectionFailureCategory.Malformed, "Failed")]
    [InlineData(SourceInspectionFailureCategory.Io, "Failed")]
    public void TypedInspectorDiagnostic_PreservesRawCategoryAndStage(
        SourceInspectionFailureCategory category, string status)
    {
        var failure = new SourceInspectionException(category, SourceInspectionStage.Pairing, 1, "localized text has no routing authority");
        var diagnostic = ProductOutcomeCompletion.Failure(failure, ProductOperationStage.Unknown);
        Assert.Equal(category, diagnostic.InspectionCategory);
        Assert.Equal(SourceInspectionStage.Pairing, diagnostic.InspectionStage);
        Assert.Equal(ProductOperationStage.Inspection, diagnostic.Stage);
        Assert.Equal(status, ProductOutcomeCompletion.Status(failure, diagnostic).ToString());
        Assert.Equal(ProductTargetPreservation.Unknown, new ProductOperationOutcome().FinalTargetPreservation);
    }

    [Fact]
    [Trait("Category", "SyntheticWithRealInputs")]
    public async Task NeutralConverterFailure_RetainsActualReturnedRecordAndLegacyExceptionType()
    {
        // Resolve env-gated plain-pair inputs BEFORE Assert.ThrowsAsync<InvalidOperationException>,
        // otherwise missing LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT is swallowed as the expected exception type.
        string image = Image();
        string video = Video();
        using var workspace = new MediaWorkspace();
        var converter = new FailedVideoConverter();
        var service = new NeutralMediaService(videoConverter: converter);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateNeutralBundleAsync(
            image, video, workspace, new MediaFormatRequirement { ImageContainer = ImageContainer.Jpeg, VideoContainer = VideoContainer.Unknown }));
        Assert.True(NeutralPreparationDiagnostics.TryRead(failure, out var diagnostic));
        Assert.Equal(ProductOperationStage.VideoConversion, diagnostic.Stage);
        Assert.Same(converter.Record, Assert.Single(diagnostic.Execution.Videos));
        var projected = ProductOutcomeCompletion.Failure(failure, ProductOperationStage.Unknown);
        Assert.Equal(ConversionFailureCategory.Unsupported, projected.ConversionCategory);
        Assert.Equal(ProductOperationStatus.Unsupported, ProductOutcomeCompletion.Status(failure, projected));
        Assert.Contains("Synthetic", JsonSerializer.Serialize(diagnostic.Execution), StringComparison.Ordinal);
        Assert.Null(diagnostic.Execution.Image);
    }

    [Fact]
    [Trait("Category", "SyntheticWithRealInputs")]
    public async Task NeutralCancellation_AfterCompanionPreparationRetainsCompletedRecordAndSameOce()
    {
        using var workspace = new MediaWorkspace();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var original = new OperationCanceledException("Synthetic image-stage cancellation", cancellation.Token);
        var service = new NeutralMediaService(imageConverter: new CancelledImageConverter(original));
        // The token passed to preparation is live. Only the injected image
        // converter cancels, after the real companion display preparation completed.
        var failure = await Assert.ThrowsAsync<OperationCanceledException>(() => service.CreateNeutralBundleAsync(
            Image(), Video(), workspace, new MediaFormatRequirement { ImageContainer = ImageContainer.Heic, VideoContainer = VideoContainer.Unknown }));
        Assert.Same(original, failure);
        Assert.True(NeutralPreparationDiagnostics.TryRead(failure, out var diagnostic));
        Assert.Equal(ProductOperationStage.ImageConversion, diagnostic.Stage);
        Assert.Single(diagnostic.Execution.Videos);
        var completedCompanion = diagnostic.Execution.Videos[0];
        Assert.Equal(VideoBackend.MinimalLibav, completedCompanion.Backend);
        Assert.Equal(ConversionOperationKind.LossyReencode, completedCompanion.Truth.ActualOperationKind);
        Assert.Equal(VideoCodec.Hevc, completedCompanion.OutputCodec);
        Assert.Null(diagnostic.Execution.Image);
        Assert.Equal(ProductFailureCategory.Cancelled,
            ProductOutcomeCompletion.Failure(failure, ProductOperationStage.Unknown).Category);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task MergeCollision_ReportsOnlyActualCommittedSuffixAndUnknownTargetPreservation()
    {
        using var workspace = new TestFixtureWorkspace();
        // Default namingRuleIndex=0 retains the base name (suffix is rule1).
        string foreign = Path.Combine(workspace.RootDirectory, "plain.jpg");
        await File.WriteAllTextAsync(foreign, "foreign output");
        string inputHash = Hash(Image());
        string videoHash = Hash(Video());
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            Image(), Video(), "plain", 1, Options(workspace.RootDirectory), CancellationToken.None);
        Assert.True(outcome.IsSuccess, outcome.Details);
        var output = Assert.Single(outcome.CommittedOutputs);
        Assert.Equal("TargetLivePhoto", output.Role);
        Assert.NotEqual(foreign, output.Path);
        Assert.Equal(Path.Combine(workspace.RootDirectory, "plain (2).jpg"), output.Path);
        Assert.True(File.Exists(output.Path));
        Assert.Equal("foreign output", await File.ReadAllTextAsync(foreign));
        Assert.Equal(inputHash, Hash(Image()));
        Assert.Equal(videoHash, Hash(Video()));
        Assert.Equal(ProductTargetPreservation.Unknown, outcome.FinalTargetPreservation);
        Assert.Equal("PreparedNeutral", outcome.PreparationEvidenceScope);
        Assert.NotNull(outcome.PreparationSemantics);
        Assert.NotEmpty(outcome.PreparationExecution!.Videos);
        Assert.NotEqual(Guid.Empty, outcome.OperationId);
        Assert.True(outcome.CompletedUtc >= outcome.StartedUtc);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SplitSuccess_ReportsActualTwoOutputsAndRequiredVideoPreparation()
    {
        using var workspace = new TestFixtureWorkspace();
        // Original-source Split coverage is separate from the structured target round trip below.
        string source = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_SPLIT_LIVE_SAMPLE")
            ?? throw new InvalidOperationException("The frozen cached Honor Split input must be provided; no sample skip.");
        Assert.True(File.Exists(source));
        Assert.Equal("970658F835ADD139247694A67803E21A0CA0421290A3A2D269D52D970CABF759", Hash(source));
        string sourceHash = Hash(source);
        var split = await LivePhotoSplitService.SplitWithOutcomeAsync(source,
            Path.Combine(workspace.RootDirectory, "split"), SplitMediaFormat.KeepSource, CancellationToken.None,
            outputBaseName: "chosen");
        Assert.True(split.IsSuccess, split.Details);
        Assert.Equal(2, split.CommittedOutputs.Count);
        Assert.Equal(new[] { "PrimaryImage", "MotionVideo" }, split.CommittedOutputs.Select(item => item.Role));
        Assert.All(split.CommittedOutputs, output => Assert.True(File.Exists(output.Path)));
        Assert.All(split.CommittedOutputs, output => Assert.StartsWith("chosen", Path.GetFileName(output.Path), StringComparison.Ordinal));
        Assert.Equal(sourceHash, Hash(source));
        Assert.NotNull(split.PreparationExecution);
        Assert.Null(split.PreparationExecution.Image);
        var actualConversion = Assert.Single(split.PreparationExecution.Videos);
        Assert.Equal(VideoCodec.Hevc, actualConversion.InputCodec);
        Assert.Equal(VideoCodec.Hevc, actualConversion.OutputCodec);
        Assert.Equal(ConversionOperationKind.LossyReencode, actualConversion.Truth.ActualOperationKind);
        var outputVideo = await LivePhotoBox.Interop.NativeMediaService.TryProbeVideoAsync(split.CommittedOutputs.Single(o => o.Role == "MotionVideo").Path);
        Assert.True(outputVideo.Succeeded);
        Assert.Equal(0, outputVideo.Facts!.RotationDegrees);
        Assert.Equal(0U, outputVideo.Facts.Reflection);
        Assert.Equal(ProductTargetPreservation.Unknown, split.FinalTargetPreservation);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task StructuredWriterKeepsUniqueXmpAndAmbiguousSplitSavesOnlyUnconvertedOriginal()
    {
        using var workspace = new TestFixtureWorkspace();
        string imageHash = Hash(Image()), videoHash = Hash(Video());
        Assert.Equal(1, CountStandardXmpPackets(Image()));
        var merge = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            Image(), Video(), "duplicate-xmp", 1, Options(workspace.RootDirectory), CancellationToken.None);
        Assert.True(merge.IsSuccess, merge.Details);
        string committedMerge = Assert.Single(merge.CommittedOutputs).Path;
        Assert.True(File.Exists(committedMerge));
        Assert.Equal(1, CountStandardXmpPackets(committedMerge));
        Assert.Equal(ProductTargetPreservation.Unknown, merge.FinalTargetPreservation);
        string committedHash = Hash(committedMerge);
        var roundTrip = await LivePhotoSplitService.SplitWithOutcomeAsync(committedMerge,
            Path.Combine(workspace.RootDirectory, "round-trip"), SplitMediaFormat.KeepSource, CancellationToken.None);
        Assert.True(roundTrip.IsSuccess, roundTrip.Details);
        Assert.Equal(2, roundTrip.CommittedOutputs.Count);
        Assert.Equal(committedHash, Hash(committedMerge));

        string malformed = Path.Combine(workspace.RootDirectory, "explicit-duplicate.jpg");
        File.WriteAllBytes(malformed, P9TargetTestInputs.AddXmp(File.ReadAllBytes(committedMerge),
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\"/></rdf:RDF></x:xmpmeta>"));
        Assert.Equal(2, CountStandardXmpPackets(malformed));
        string splitOutput = Path.Combine(workspace.RootDirectory, "must-not-publish-split");

        var split = await LivePhotoSplitService.SplitWithOutcomeAsync(malformed, splitOutput,
            SplitMediaFormat.KeepSource, CancellationToken.None, outputBaseName: "rejected");
        Assert.Equal(ProductOperationStatus.Failed, split.Status);
        Assert.Equal(ProductCompletionKind.NoOutput, split.CompletionKind);
        Assert.Equal(ProductOperationStage.Inspection, split.Diagnostic.Stage);
        Assert.Equal(SourceInspectionStage.Metadata, split.Diagnostic.InspectionStage);
        Assert.Equal(SourceInspectionFailureCategory.Ambiguous, split.Diagnostic.InspectionCategory);
        Assert.Empty(split.CommittedOutputs);
        Assert.Null(split.IsolationDirectory);
        Assert.True(File.Exists(committedMerge)); // Merge already committed; Split does not undo it.
        Assert.Equal(committedHash, Hash(committedMerge));
        Assert.Equal(imageHash, Hash(Image()));
        Assert.Equal(videoHash, Hash(Video()));
        Assert.Equal(ProductTargetPreservation.Unknown, split.FinalTargetPreservation);
    }

    [Fact]
    public async Task FailedMerge_ForeignDestinationIsNotAnOutputOfThisOperation()
    {
        using var workspace = new TestFixtureWorkspace();
        string foreign = Path.Combine(workspace.RootDirectory, "foreign.jpg");
        await File.WriteAllTextAsync(foreign, "foreign retained");
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = workspace.RootDirectory,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
            OutputFilePath = foreign
        };
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            Path.Combine(workspace.RootDirectory, "missing.jpg"), Path.Combine(workspace.RootDirectory, "missing.mp4"),
            "invalid", 1, options, CancellationToken.None);
        Assert.False(outcome.IsSuccess);
        Assert.Empty(outcome.CommittedOutputs);
        Assert.Equal("foreign retained", await File.ReadAllTextAsync(foreign));
    }

    [Fact]
    public async Task TypedSingleCancellation_ReturnsOutcomeWhileLegacyStillThrows()
    {
        using var workspace = new TestFixtureWorkspace();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var options = Options(workspace.RootDirectory);
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync("missing.jpg", "missing.mp4",
            "cancel", 1, options, cancellation.Token);
        Assert.Equal(ProductOperationStatus.Cancelled, outcome.Status);
        Assert.Equal(130, outcome.ExitCode);
        Assert.Empty(outcome.CommittedOutputs);
        await Assert.ThrowsAsync<OperationCanceledException>(() => LivePhotoMergeRunnerService.ProcessSinglePairAsync(
            "missing.jpg", "missing.mp4", "cancel", 1, options, workspace.RootDirectory, cancellation.Token));
    }

    [Fact]
    public async Task TypedBatchCancellation_DeliversStartedOutcomeWithoutLegacyCountIncrement()
    {
        using var workspace = new TestFixtureWorkspace();
        using var cancellation = new CancellationTokenSource();
        using var pause = new ManualResetEventSlim(true);
        var outcomes = new List<ProductOperationOutcome>();
        var counts = new List<int>();
        IMergeTaskInfo[] tasks = [new QueueTask(1), new QueueTask(2)];
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            tasks, Options(workspace.RootDirectory), pause, cancellation.Token,
            _ => cancellation.Cancel(), (_, outcome, count) => { outcomes.Add(outcome); counts.Add(count); });
        Assert.Equal(ProductOperationStatus.Cancelled, Assert.Single(outcomes).Status);
        Assert.Equal(0, Assert.Single(counts));
        Assert.Empty(outcomes[0].CommittedOutputs);
    }

    private static string Inputs() => Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT")
        ?? throw new InvalidOperationException("Frozen R2 derived ordinary pair inputs are required; missing samples are not skipped.");
    private static string Image() => Path.Combine(Inputs(), "image.jpg");
    private static string Video() => Path.Combine(Inputs(), "video.mp4");
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static int CountStandardXmpPackets(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        Assert.True(data.Length >= 2 && data[0] == 0xFF && data[1] == 0xD8);
        ReadOnlySpan<byte> header = "http://ns.adobe.com/xap/1.0/\0"u8;
        int position = 2, count = 0;
        while (position < data.Length)
        {
            Assert.Equal(0xFF, data[position]);
            while (position < data.Length && data[position] == 0xFF) position++;
            Assert.True(position < data.Length);
            byte marker = data[position++];
            if (marker is 0xDA or 0xD9) break;
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            Assert.True(position + 2 <= data.Length);
            int length = (data[position] << 8) | data[position + 1];
            Assert.True(length >= 2 && length <= data.Length - position);
            if (marker == 0xE1 && data.AsSpan(position + 2, length - 2).StartsWith(header)) count++;
            position += length;
        }
        return count;
    }
    private static LivePhotoMergeRunOptions Options(string output) => new()
    {
        OutputDirectory = output, OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
        KeyPhotoTimestampUs = 0, // Explicitly complete the new target's cover selection for green-output tests.
        TaskStartInterval = TimeSpan.Zero, MaxDegreeOfParallelism = 1
    };

    private sealed record QueueTask(int Index) : IMergeTaskInfo
    {
        public string ImagePath => "missing.jpg";
        public string VideoPath => "missing.mp4";
        public string BaseName => "cancel";
        public ProcessStatus Status { get; set; }
        public string Details { get; set; } = string.Empty;
    }

    private sealed class CancelledImageConverter(OperationCanceledException exception) : IImageConverter
    {
        public Task<ImageConversionResult> ConvertAsync(ImageConversionRequest request, CancellationToken cancellationToken = default)
            => Task.FromException<ImageConversionResult>(exception);
    }

    private sealed class FailedVideoConverter : IVideoConverter
    {
        public VideoExecutionRecord Record { get; } = new()
        {
            InputContainer = VideoContainer.Mp4, InputCodec = VideoCodec.H264,
            RequestedContainer = VideoContainer.Mp4, RequestedCodec = VideoCodec.Copy,
            OutputContainer = VideoContainer.Unknown, OutputCodec = VideoCodec.Unknown,
            Backend = VideoBackend.MinimalLibav, SelectedEncoder = "minimal-libav/libx264",
            HardwareFallbackOccurred = true, HardwareFallbackReason = "Synthetic returned failure record",
            Truth = new() { FallbackAllowed = true, FallbackOccurred = true,
                BackendName = "minimal-libav", BackendVersion = "9.0.1",
                FallbackReason = "Synthetic returned failure record", FailureStage = ConversionFailureStage.PolicyRejection,
                FailureCategory = ConversionFailureCategory.Unsupported }
        };
        public Task<VideoFacts> ProbeAsync(string path, CancellationToken cancellationToken = default)
            => new VideoConverter().ProbeAsync(path, cancellationToken);
        public Task<VideoConversionResult> ConvertAsync(VideoConversionRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoConversionResult { Success = false, ExecutionRecord = Record, ErrorMessage = "Synthetic converter failure" });
    }
}

// ==================== Merged from Media/P8ProductOutputTests.cs ====================

public sealed class P8ProductOutputTests
{
    [Theory]
    [InlineData(1, "plainmotionphoto.jpg")]
    [InlineData(2, "plain_motionphoto_001.jpg")]
    [Trait("Category", "DerivedRealSamples")]
    public async Task MixedBatch_PreservesRelativeDirectoryNamingAndIndividualResults(int namingRule, string fileName)
    {
        string inputs = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT")
            ?? throw new InvalidOperationException("Frozen derived ordinary media inputs are required.");
        using var workspace = new TestFixtureWorkspace();
        string inputRoot = Path.Combine(workspace.RootDirectory, "input");
        string nested = Path.Combine(inputRoot, "nested");
        Directory.CreateDirectory(nested);
        string image = Path.Combine(nested, "plain.jpg"), video = Path.Combine(nested, "plain.mp4");
        File.Copy(Path.Combine(inputs, "image.jpg"), image);
        File.Copy(Path.Combine(inputs, "video.mp4"), video);
        byte[] imageHash = SHA256.HashData(await File.ReadAllBytesAsync(image));
        byte[] videoHash = SHA256.HashData(await File.ReadAllBytesAsync(video));
        string output = Path.Combine(workspace.RootDirectory, "output");
        IMergeTaskInfo[] tasks = [new QueueTask(1, image, video, "plain"),
            new QueueTask(2, Path.Combine(nested, "missing.jpg"), Path.Combine(nested, "missing.mp4"), "missing")];
        var results = new ConcurrentDictionary<int, bool>();
        var counts = new ConcurrentBag<int>();
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunAsync(tasks, new LivePhotoMergeRunOptions
        {
            OutputDirectory = output,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
            NamingRuleIndex = namingRule,
            CustomNamingPattern = "{name}_{protocol}_{counter:D3}",
            PreserveSubfolders = true,
            InputDirectory = inputRoot,
            MaxDegreeOfParallelism = 2
        }, pause, CancellationToken.None, null, (task, success, _, completed) =>
        {
            Assert.True(results.TryAdd(task.Index, success));
            counts.Add(completed);
            task.Status = success ? ProcessStatus.Success : ProcessStatus.Failed;
        });

        Assert.True(results[1]);
        Assert.False(results[2]);
        Assert.Equal(ProcessStatus.Success, tasks[0].Status);
        Assert.Equal(ProcessStatus.Failed, tasks[1].Status);
        Assert.Equal(new[] { 1, 2 }, counts.Order());
        string published = Path.Combine(output, "nested", fileName);
        Assert.Equal(new[] { published }, Directory.GetFiles(output, "*", SearchOption.AllDirectories));
        Assert.True(new FileInfo(published).Length > 0);
        Assert.Equal(imageHash, SHA256.HashData(await File.ReadAllBytesAsync(image)));
        Assert.Equal(videoHash, SHA256.HashData(await File.ReadAllBytesAsync(video)));
    }

    private sealed record QueueTask(int Index, string ImagePath, string VideoPath, string BaseName) : IMergeTaskInfo
    {
        public ProcessStatus Status { get; set; }
        public string Details { get; set; } = string.Empty;
    }
}

// ==================== Merged from Media/P8ProductSelectionTests.cs ====================

public sealed class P8ProductSelectionTests
{
    // Frozen persisted Windows/CLI selections, including the distinct split/merge ordinals.
    [Theory]
    [InlineData(1, 0, TargetProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy)]
    [InlineData(2, 1, TargetProtocol.GoogleMotionPhotoV2, ImageContainer.Jpeg, VideoContainer.Mov, VideoCodec.Copy)]
    [InlineData(2, 3, TargetProtocol.GoogleMotionPhotoV2, ImageContainer.Heic, VideoContainer.Mov, VideoCodec.Copy)]
    [InlineData(3, 0, TargetProtocol.OppoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy)]
    [InlineData(4, 0, TargetProtocol.VivoLivePhoto, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy)]
    [InlineData(5, 2, TargetProtocol.SamsungMotionPhoto, ImageContainer.Heic, VideoContainer.Mp4, VideoCodec.Copy)]
    [InlineData(6, 4, TargetProtocol.HuaweiMovingPhoto, ImageContainer.Heic, VideoContainer.Mp4, VideoCodec.Hevc)]
    public void PersistedMergeSelectionsRetainTheirMeaning(int target, int format, TargetProtocol expectedTarget,
        ImageContainer image, VideoContainer video, VideoCodec codec)
    {
        var profile = ProductSelectionAdapter.Merge(target, format);
        Assert.Equal(expectedTarget, profile.TargetProtocol);
        Assert.Equal(image, profile.MediaRequirement.ImageContainer);
        Assert.Equal(video, profile.MediaRequirement.VideoContainer);
        Assert.Equal(codec, profile.MediaRequirement.VideoCodec);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(7, 0)]
    [InlineData(2, -1)]
    [InlineData(2, 5)]
    [InlineData(3, 1)]
    [InlineData(4, 3)]
    [InlineData(5, 4)]
    [InlineData(6, 1)]
    public void UnknownOrIncompatibleMergeSelectionsNeverFallBack(int target, int format) =>
        Assert.ThrowsAny<ArgumentException>(() => ProductSelectionAdapter.Merge(target, format));

    [Theory]
    [InlineData(0, ImageContainer.Unknown, VideoContainer.Unknown, VideoCodec.Copy)]
    [InlineData(1, ImageContainer.Jpeg, VideoContainer.Mov, VideoCodec.Hevc)]
    [InlineData(2, ImageContainer.Heic, VideoContainer.Mov, VideoCodec.Hevc)]
    [InlineData(3, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.H264)]
    public void SplitSelectionsRetainProtocolFreeMediaMeaning(int format,
        ImageContainer image, VideoContainer video, VideoCodec codec)
    {
        var requirement = SplitMediaRequirements.Get(ProductSelectionAdapter.Split(0, format));
        Assert.Equal(image, requirement.ImageContainer);
        Assert.Equal(video, requirement.VideoContainer);
        Assert.Equal(codec, requirement.VideoCodec);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 3)]
    [InlineData(-1, 0)]
    public void SplitAdapterRejectsUnavailableTargetFormats(int target, int format) =>
        Assert.Throws<NotSupportedException>(() => ProductSelectionAdapter.Split(target, format));

    [Theory]
    [InlineData(1, 1, SplitMediaFormat.AppleJpegMov)]
    [InlineData(1, 2, SplitMediaFormat.AppleHeicMov)]
    [InlineData(2, 3, SplitMediaFormat.VivoJpegMp4)]
    public void SplitAdapterSelectsImplementedDualFileWriter(int target, int format, SplitMediaFormat expected) =>
        Assert.Equal(expected, ProductSelectionAdapter.Split(target, format));

    [Fact]
    public async Task InvalidTypedSplitRejectsBeforeReadingSourceOrCreatingOutput()
    {
        string path = Path.Combine(Path.GetTempPath(), "lpb-invalid-typed-selection");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LivePhotoSplitService.SplitAsync(
            Path.Combine(path, "missing.jpg"), path, (SplitMediaFormat)int.MaxValue, CancellationToken.None));
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void TypedProfileRejectsUndefinedEnumsAndCannotBeReconfiguredWithInvalidMedia()
    {
        Assert.Throws<ArgumentException>(() => OutputProfile.Create((TargetProtocol)int.MaxValue, OutputMediaFormat.JpegMp4));
        Assert.Throws<ArgumentException>(() => OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, (OutputMediaFormat)int.MaxValue));
        Assert.Throws<ArgumentException>(() => OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.HeicMov));
        var profile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.HeicMp4Hevc);
        var changedRequirement = profile.MediaRequirement with { ImageContainer = ImageContainer.Jpeg };
        Assert.NotEqual(changedRequirement, profile.MediaRequirement);
        Assert.Equal(ImageContainer.Heic, profile.MediaRequirement.ImageContainer);
    }

    [Fact]
    public async Task MergeRejectsMissingProfileBeforeCreatingOutputDirectory()
    {
        string output = Path.Combine(Path.GetTempPath(), "lpb-p8-null-profile-" + Guid.NewGuid().ToString("N"));
        var options = new LivePhotoMergeRunOptions { OutputDirectory = output, OutputProfile = null! };
        using var pause = new ManualResetEventSlim(true);
        await Assert.ThrowsAsync<ArgumentNullException>(() => LivePhotoMergeRunnerService.RunAsync(
            [], options, pause, CancellationToken.None, null, null));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task PrecancelledMergeDoesNotCreateOutputDirectory()
    {
        string output = Path.Combine(Path.GetTempPath(), "lpb-p8-cancelled-" + Guid.NewGuid().ToString("N"));
        var options = new LivePhotoMergeRunOptions { OutputDirectory = output,
            OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4) };
        using var pause = new ManualResetEventSlim(true);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => LivePhotoMergeRunnerService.RunAsync(
            [], options, pause, cancellation.Token, null, null));
        Assert.False(Directory.Exists(output));
    }
}

// ==================== Merged from Media/P9R8ProductIntegrationTests.cs ====================

public sealed class P9R8ProductIntegrationTests
{
    private static string Source => TestSampleResolver.ResolveSample("小米.jpg");
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static LivePhotoMergeRunOptions Options(string folder, string? destination = null, bool overwrite = false) => new()
    {
        OutputDirectory = folder, OutputFilePath = destination, OverwriteExisting = overwrite,
        OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
        StructuredOptions = new() { PreservationPolicy = PreservationPolicy.Strict }
    };

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PostPublicationCleanupFailureRetainsCommittedOutputReceipt()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(PostPublicationCleanupFailureRetainsCommittedOutputReceipt));
        string outputPath = Path.Combine(folder.Path, "target.jpg");
        // 小米.jpg has EXIF Orientation=0 (RotationEvidence=Unknown); ProductExportAssessment.cs:18-19
        // legitimately quarantines the published file under OutputDir_Quarantined\target.jpg.
        string isolatedOutputPath = Path.Combine(folder.Path, "OutputDir_Quarantined", "target.jpg");
        string? workspaceRoot = null;
        var previous = MediaWorkspace.TestCleanupHook.Value;
        bool injected = false;
        MediaWorkspace.TestCleanupHook.Value = (_, root) =>
        {
            if (injected || !File.Exists(isolatedOutputPath)) return;
            workspaceRoot = root;
            injected = true;
            throw new IOException("Test post-publication workspace cleanup failure");
        };
        try
        {
            var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(Source, "", "target", 1,
                Options(folder.Path, outputPath), CancellationToken.None);
            Assert.True(injected);
            // Aligned with 2a71d8f1 P2-04 (CleanupCompletion.cs:18-30 & MediaWorkspace.cs:385-388):
            // post-publication cleanup limitation does not downgrade the committed quarantined Warning status
            // to Failed; it records the cleanup warning and preserves both committed output receipt and workspace.
            Assert.Equal(ProductOperationStatus.Warning, result.Status);
            Assert.Null(result.SourceActionGuard);
            Assert.Contains(result.Warnings, w => w.Contains("Test post-publication workspace cleanup failure", StringComparison.Ordinal));
            Assert.Contains("临时文件未能完全清理：", result.Diagnostic.Message, StringComparison.Ordinal);
            Assert.Contains(isolatedOutputPath, result.Diagnostic.Message, StringComparison.Ordinal);
            var committed = Assert.Single(result.CommittedOutputs);
            Assert.Equal(isolatedOutputPath, committed.Path);
            Assert.False(File.Exists(outputPath));
            Assert.Equal(Hash(isolatedOutputPath), committed.Sha256);
            Assert.True(Directory.Exists(workspaceRoot));
        }
        finally
        {
            MediaWorkspace.TestCleanupHook.Value = previous;
            if (workspaceRoot is not null && Directory.Exists(workspaceRoot))
            {
                try { Directory.Delete(workspaceRoot, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task OriginalSingleFilePublishesStructuredTargetAndBindsActualOutput()
    {
        Assert.True(File.Exists(Source), "Required original Xiaomi sample missing.");
        string before = Hash(Source);
        using var folder = new P9TargetTestInputs.Folder(nameof(OriginalSingleFilePublishesStructuredTargetAndBindsActualOutput));
        var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(Source, "", "target", 1,
            Options(folder.Path), CancellationToken.None);
        // 小米.jpg has EXIF Orientation=0 (RotationEvidence=Unknown); ProductExportAssessment.cs:18-19
        // legitimately returns Warning with ProductWarning_UnknownDirection and isolates into OutputDir_Quarantined.
        Assert.Equal(ProductOperationStatus.Warning, result.Status);
        Assert.Contains("ProductWarning_UnknownDirection", result.Details);
        Assert.NotNull(result.IsolationDirectory);
        Assert.Equal(new[] { Source }, result.Inputs);
        var output = Assert.Single(result.CommittedOutputs);
        Assert.StartsWith(Path.GetFullPath(result.IsolationDirectory!) + Path.DirectorySeparatorChar,
            Path.GetFullPath(output.Path), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Hash(output.Path), output.Sha256);
        Assert.Equal(new FileInfo(output.Path).Length, output.ByteLength);
        Assert.NotEmpty(result.PreparationManifest);
        Assert.Equal(ProductTargetPreservation.Unknown, result.FinalTargetPreservation);
        Assert.Equal(before, Hash(Source));
        Assert.Empty(Directory.GetFiles(folder.Path));
        Assert.Single(Directory.GetFiles(result.IsolationDirectory!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "RealSamples")]
    public async Task SourcePathAndHardLinkCannotBeOverwritten(bool hardLink)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(SourcePathAndHardLinkCannotBeOverwritten) + hardLink);
        string original = Path.Combine(folder.Path, "original.jpg"), target = Path.Combine(folder.Path, "alias.jpg");
        File.Copy(Source, original);
        if (hardLink) Assert.True(CreateHardLinkW(target, original, IntPtr.Zero), Marshal.GetLastWin32Error().ToString());
        else target = original;
        string before = Hash(original);
        var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(original, "", "target", 1,
            Options(folder.Path, target, overwrite: true), CancellationToken.None);
        Assert.False(result.IsSuccess, result.Details);
        Assert.Empty(result.CommittedOutputs);
        Assert.Equal(before, Hash(original));
        Assert.Equal(before, Hash(target));
        Assert.Equal(hardLink ? 2 : 1, Directory.GetFiles(folder.Path).Length);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task RealDestinationShareLockFailsWithoutPublishingOrLeavingStage()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(RealDestinationShareLockFailsWithoutPublishingOrLeavingStage));
        string target = Path.Combine(folder.Path, "locked.jpg");
        File.WriteAllText(target, "foreign destination");
        string before = Hash(Source);
        using (var locked = File.Open(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(Source, "", "target", 1,
                Options(folder.Path, target, overwrite: true), CancellationToken.None);
            Assert.False(result.IsSuccess, result.Details);
            Assert.Empty(result.CommittedOutputs);
        }
        Assert.Equal("foreign destination", File.ReadAllText(target));
        Assert.Equal(before, Hash(Source));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task EarlierBatchOutputCannotOverwriteALaterTasksOriginal()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(EarlierBatchOutputCannotOverwriteALaterTasksOriginal));
        string a = Path.Combine(folder.Path, "a.jpg"), b = Path.Combine(folder.Path, "b.jpg");
        File.Copy(Source, a); File.Copy(Source, b);
        string before = Hash(a);
        var tasks = new[] { new InputTask(1, a), new InputTask(2, b) };
        var outcomes = new List<ProductOperationOutcome>();
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = folder.Path, OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
            NamingRuleIndex = 2, CustomNamingPattern = "b", OverwriteExisting = true,
            TaskStartInterval = TimeSpan.Zero, MaxDegreeOfParallelism = 1
        };
        using var pause = new ManualResetEventSlim(true);
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(tasks, options, pause, CancellationToken.None,
            null, (_, outcome, _) => outcomes.Add(outcome));
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, result => { Assert.False(result.IsSuccess); Assert.Empty(result.CommittedOutputs); });
        Assert.Equal(before, Hash(a)); Assert.Equal(before, Hash(b));
        Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
    }

    private sealed record InputTask(int Index, string ImagePath) : IMergeTaskInfo
    {
        public string VideoPath => "";
        public string BaseName => Path.GetFileNameWithoutExtension(ImagePath);
        public ProcessStatus Status { get; set; }
        public string Details { get; set; } = "";
    }

    [Fact]
    public async Task PrecancelledOperationDoesNotPublish()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(PrecancelledOperationDoesNotPublish));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(Source, "", "target", 1,
            Options(folder.Path), cancellation.Token);
        Assert.Equal(ProductOperationStatus.Cancelled, result.Status);
        Assert.Equal(130, result.ExitCode);
        Assert.Empty(result.CommittedOutputs);
        Assert.Empty(Directory.GetFiles(folder.Path));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr security);
}
