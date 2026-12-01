using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/ExtractorAuthorityTests.cs ====================

public sealed class ExtractorAuthorityTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string P2WorkspaceRoot()
    {
        string path = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p2-w1");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string P2CacheRoot()
    {
        string path = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p2-w1-cache");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string P2RepairWorkspaceRoot()
    {
        string path = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p2-w1-repair");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CacheSample(string sourceName, string cacheName)
    {
        string sourcePath = ResolveSample(sourceName);
        string cachePath = Path.Combine(P2CacheRoot(), cacheName);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        File.Copy(sourcePath, cachePath, overwrite: true);
        return cachePath;
    }

    private static (string Image, string Video, string AlternateImage) PrepareAppleDualCache() =>
        (
            CacheSample("苹果双文件.HEIC", "p2-apple-dual.HEIC"),
            CacheSample("苹果双文件.MOV", "p2-apple-dual.MOV"),
            CacheSample("苹果-双文件.JPG", "p2-apple-alternate.JPG"));

    private static void ResetEvidenceDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }

        Directory.CreateDirectory(path);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task InspectorIssuedPlan_ExtractsAppleDualFile_AndLeavesSourcesUnchanged()
    {
        string originalImagePath = ResolveSample("苹果双文件.HEIC");
        string originalVideoPath = ResolveSample("苹果双文件.MOV");
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        string imageShaBefore = Sha256(originalImagePath);
        string videoShaBefore = Sha256(originalVideoPath);

        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        Assert.Equal(SourceProtocol.AppleLivePhoto, inspected.Facts.Protocol);
        Assert.NotEmpty(inspected.Facts.PrimarySha256);
        Assert.False(string.IsNullOrEmpty(inspected.Facts.SecondarySha256));
        Assert.NotNull(inspected.Facts.MotionVideo);

        using var workspace = new MediaWorkspace();
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            workspace);

        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(imageShaBefore, Sha256(originalImagePath));
        Assert.Equal(videoShaBefore, Sha256(originalVideoPath));
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task InspectorIssuedPlan_DiagnosticsSerializeButCannotAuthorizeExtraction()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        var inspector = new SourceInspector();

        using var inspected = await inspector.InspectWithPlanAsync(imagePath, videoPath);
        string serialized = JsonSerializer.Serialize(inspected.Facts);
        SourceMediaFacts? deserialized = JsonSerializer.Deserialize<SourceMediaFacts>(serialized);

        Assert.NotNull(deserialized);
        Assert.Equal(inspected.Facts.Protocol, deserialized!.Protocol);
        Assert.Equal(inspected.Facts.PrimarySha256, deserialized.PrimarySha256);
        Assert.Equal(inspected.Facts.SecondarySha256, deserialized.SecondarySha256);
        Assert.Equal(inspected.Facts.PrimaryImage, deserialized.PrimaryImage);
        Assert.Equal(inspected.Facts.MotionVideo, deserialized.MotionVideo);
        Assert.Equal(inspected.Facts.ConfirmedResidues.Count, deserialized.ConfirmedResidues.Count);

        // There is intentionally no production overload accepting
        // SourceMediaFacts. Only the still-live Inspector-issued plan can be
        // passed to the production extractor, and it remains single-use.
        using var workspace = new MediaWorkspace();
        await new SourceExtractor().ExtractAsync(inspected.ExtractionPlan, imagePath, videoPath, workspace);
        ExtractionException replay = await Assert.ThrowsAsync<ExtractionException>(() =>
            NativeMediaService.ExtractMediaAsync(inspected.ExtractionPlan, imagePath, videoPath, null, null, null));
        Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public void HarnessPlanToken_IsNotTheAuthoritativeRegistryRecordAddress()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var context = TestNativeContext.Create();
        (nint token, ulong generation, nuint recordAddress) = context.InspectPlanToken(imagePath, videoPath);

        Assert.NotEqual(nint.Zero, token);
        Assert.NotEqual(0UL, generation);
        Assert.NotEqual(0U, recordAddress);
        Assert.NotEqual((nuint)token, recordAddress);
        Assert.NotEqual((nuint)0x12345678, (nuint)token);
        context.ReleasePlan(token);
        context.ReleasePlan(token);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public void ProductionManagedAssembly_HasNoRawFactsExtractionImportOrSurface()
    {
        string assemblyPath = typeof(NativeMediaService).Assembly.Location;
        byte[] assemblyBytes = File.ReadAllBytes(assemblyPath);
        string ascii = Encoding.ASCII.GetString(assemblyBytes);
        string unicode = Encoding.Unicode.GetString(assemblyBytes);

        foreach (string forbidden in new[]
        {
            "lpb_test_extract_media_from_facts",
            "TestExtractMediaFromFacts",
            "ExtractMediaForTestsAsync"
        })
        {
            Assert.DoesNotContain(forbidden, ascii, StringComparison.Ordinal);
            Assert.DoesNotContain(forbidden, unicode, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task DiagnosticMutation_DoesNotReplaceInspectorAuthority()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        SourceMediaFacts diagnostic = inspected.Facts;
        SourceMediaFacts tampered = diagnostic with
        {
            PrimaryImage = diagnostic.PrimaryImage with { ByteOffset = diagnostic.PrimaryImage.ByteOffset + 1 },
            MotionVideo = diagnostic.MotionVideo is null ? null : diagnostic.MotionVideo with
            {
                SourceIndex = diagnostic.MotionVideo.SourceIndex == 0 ? 1 : 0,
                ByteOffset = diagnostic.MotionVideo.ByteOffset + 1
            },
            GainMap = diagnostic.GainMap is null ? null : diagnostic.GainMap with
            {
                ByteOffset = diagnostic.GainMap.ByteOffset + 1,
                Relationship = diagnostic.GainMap.Relationship + "-tampered",
                Ownership = diagnostic.GainMap.Ownership == AuxiliaryOwnership.Primary
                    ? AuxiliaryOwnership.Auxiliary
                    : AuxiliaryOwnership.Primary
            },
            PairingIdentifier = "tampered-pairing",
            AuxiliaryItems = diagnostic.AuxiliaryItems.Count == 0
                ? [new AuxiliaryMediaFacts { IsPresent = true, ItemId = 0xDEAD, Relationship = "tampered" }]
                : new[] { diagnostic.AuxiliaryItems[0] }.Concat(diagnostic.AuxiliaryItems).ToArray()
        };

        Assert.NotEqual(diagnostic.PrimaryImage.ByteOffset, tampered.PrimaryImage.ByteOffset);
        Assert.NotEqual(diagnostic.PairingIdentifier, tampered.PairingIdentifier);
        if (diagnostic.AuxiliaryItems is System.Collections.Generic.IList<AuxiliaryMediaFacts> mutableAuxiliary)
        {
            mutableAuxiliary.Clear();
            mutableAuxiliary.Add(new AuxiliaryMediaFacts
            {
                IsPresent = true,
                ItemId = 0xBEEF,
                Relationship = "diagnostic-only-mutation"
            });
        }
        using var workspace = new MediaWorkspace();
        await new SourceExtractor().ExtractAsync(inspected.ExtractionPlan, imagePath, videoPath, workspace);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public void FabricatedFactsWithCurrentSha_CannotAuthorizeExtraction()
    {
        string imagePath = CacheSample("苹果双文件.HEIC", "p2-fabricated-primary.HEIC");
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.NonLive,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Heic,
                ByteOffset = 0,
                ByteLength = new FileInfo(imagePath).Length
            },
            PrimarySha256 = Sha256(imagePath)
        };

        (NativeResult result, string? error) = InvokeRawFactsAbi(imagePath, null, facts);

        Assert.Equal(NativeResult.AuthorityViolation, result);
        Assert.StartsWith("[AuthorityViolation]", error);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task CallerFactsTampering_CannotUseTheProductionFactsAbi()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        (NativeResult result, string? error) = InvokeTamperedFactsAbi(imagePath, videoPath, inspected.Facts);

        Assert.Equal(NativeResult.AuthorityViolation, result);
        Assert.StartsWith("[AuthorityViolation]", error);
    }

    private static (NativeResult Result, string? Error) InvokeTamperedFactsAbi(
        string imagePath,
        string videoPath,
        SourceMediaFacts facts)
    {
        unsafe
        {
            NativeSourceMediaFacts tampered = NativeMediaService.MapToNativeFacts(facts);
            tampered.PrimaryImage.FileRange.Offset++;
            if (tampered.MotionVideo.IsPresent != 0)
                tampered.MotionVideo.SourceIndex = tampered.MotionVideo.SourceIndex == 0 ? 1 : 0;
            NativeGainMapItemFacts gainMap = tampered.GainMap;
            gainMap.Relationship[0] ^= 0x01;
            tampered.GainMap = gainMap;

            return InvokeRawFactsAbi(tampered, imagePath, videoPath);
        }
    }

    private static (NativeResult Result, string? Error) InvokeRawFactsAbi(
        string imagePath,
        string? videoPath,
        SourceMediaFacts facts)
    {
        unsafe
        {
            NativeSourceMediaFacts nativeFacts = NativeMediaService.MapToNativeFacts(facts);
            return InvokeRawFactsAbi(nativeFacts, imagePath, videoPath);
        }
    }

    private static unsafe (NativeResult Result, string? Error) InvokeRawFactsAbi(
        NativeSourceMediaFacts nativeFacts,
        string imagePath,
        string? videoPath)
    {
        // The raw-facts ABI is exercised from the test-only harness, so its
        // context must be created and read by that same DLL. Passing a C++
        // context allocated by the production DLL across module boundaries
        // makes its mutex/lifetime state undefined and can hang the test host.
        using var context = TestNativeContext.Create();
        NativeResult result = TestNativeMethods.ExtractMediaLegacy(
                context.Handle,
                imagePath,
                videoPath,
                in nativeFacts,
                null,
                null,
                null);
        return (result, context.GetLastError());
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task FabricatedOrCrossContextPlanHandles_FailClosed()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        NativeContext owner = inspected.ExtractionPlan.Context!;

        using var other = NativeContext.Create();
        NativeResult crossContext = NativeMethods.ExtractMediaWithPlan(
            other.Handle,
            inspected.ExtractionPlan.NativeHandle,
            imagePath,
            videoPath,
            null,
            null,
            null);
        Assert.Equal(NativeResult.AuthorityViolation, crossContext);

        NativeResult fabricated = NativeMethods.ExtractMediaWithPlan(
            owner.Handle,
            (nint)0x12345678,
            imagePath,
            videoPath,
            null,
            null,
            null);
        Assert.Equal(NativeResult.AuthorityViolation, fabricated);

        nint guessed = new nint(inspected.ExtractionPlan.NativeHandle.ToInt64() ^ 0x5A5A5A5A);
        NativeResult guessedResult = NativeMethods.ExtractMediaWithPlan(
            owner.Handle,
            guessed,
            imagePath,
            videoPath,
            null,
            null,
            null);
        Assert.Equal(NativeResult.AuthorityViolation, guessedResult);

        NativeResult wrongGeneration = NativeMethods.ClaimExtractionPlan(
            owner.Handle,
            inspected.ExtractionPlan.NativeHandle,
            inspected.ExtractionPlan.Generation + 1);
        Assert.Equal(NativeResult.AuthorityViolation, wrongGeneration);

        NativeResult claim = NativeMethods.ClaimExtractionPlan(
            owner.Handle,
            inspected.ExtractionPlan.NativeHandle,
            inspected.ExtractionPlan.Generation);
        Assert.Equal(NativeResult.Ok, claim);
        Assert.Equal(NativeResult.Ok, NativeMethods.ReleaseExtractionPlan(owner.Handle, inspected.ExtractionPlan.NativeHandle));
        NativeResult releasedReplay = NativeMethods.ExtractMediaWithPlan(
            owner.Handle,
            inspected.ExtractionPlan.NativeHandle,
            imagePath,
            videoPath,
            null,
            null,
            null);
        Assert.Equal(NativeResult.PlanReplayed, releasedReplay);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task WrongSecondarySource_FailsWithTypedSourceChanged()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        string wrongVideoPath = CacheSample("vivo双文件.mp4", "p2-vivo-dual.mp4");
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);

        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            NativeMediaService.ExtractMediaAsync(
                inspected.ExtractionPlan,
                imagePath,
                wrongVideoPath,
                null,
                null,
                null));

        Assert.Equal(ExtractionFailureCategory.SourceChanged, exception.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task ReplacedSecondaryAtSamePath_FailsSourceChanged_WithNoPublishedArtifacts()
    {
        string originalDesignPrimary = ResolveSample("苹果双文件.HEIC");
        string originalDesignSecondary = ResolveSample("苹果双文件.MOV");
        string primaryPath = CacheSample("苹果双文件.HEIC", "p2-secondary-replacement-primary.HEIC");
        string originalSecondary = CacheSample("苹果双文件.MOV", "p2-secondary-replacement-original.MOV");
        string alternateSecondary = CacheSample("苹果-双文件.MOV", "p2-secondary-replacement-alternate.MOV");
        string alternateImage = CacheSample("苹果-双文件.JPG", "p2-secondary-replacement-alternate.JPG");
        string evidenceRoot = Path.Combine(P2RepairWorkspaceRoot(), "secondary-replacement");
        string outputRoot = Path.Combine(evidenceRoot, "outputs");
        string evidencePath = Path.Combine(evidenceRoot, "evidence.txt");
        ResetEvidenceDirectory(evidenceRoot);
        Directory.CreateDirectory(outputRoot);

        // Prove that the replacement is another valid Apple dual-file media
        // sample before it is installed at the unchanged secondary path.
        using (InspectedSource alternateInspection = await new SourceInspector()
            .InspectWithPlanAsync(alternateImage, alternateSecondary))
        {
            Assert.Equal(SourceProtocol.AppleLivePhoto, alternateInspection.Facts.Protocol);
            Assert.NotNull(alternateInspection.Facts.MotionVideo);
        }

        string secondaryPath = Path.Combine(evidenceRoot, "same-path-secondary.MOV");
        File.Copy(originalSecondary, secondaryPath, overwrite: true);
        string primaryShaBefore = Sha256(primaryPath);
        string secondaryShaBeforeInspection = Sha256(secondaryPath);
        string originalDesignPrimaryShaBefore = Sha256(originalDesignPrimary);
        string originalDesignSecondaryShaBefore = Sha256(originalDesignSecondary);

        using var inspected = await new SourceInspector().InspectWithPlanAsync(primaryPath, secondaryPath);
        Assert.Equal(SourceProtocol.AppleLivePhoto, inspected.Facts.Protocol);
        Assert.Equal(secondaryShaBeforeInspection, inspected.Facts.SecondarySha256);
        string inspectorSecondarySha = inspected.Facts.SecondarySha256!;

        // Keep the exact path string unchanged while replacing its valid media
        // contents with a different valid Apple MOV.
        string pathBeforeReplacement = secondaryPath;
        File.Copy(alternateSecondary, secondaryPath, overwrite: true);
        string secondaryShaAfterReplacement = Sha256(secondaryPath);
        Assert.Equal(pathBeforeReplacement, secondaryPath);
        Assert.NotEqual(inspectorSecondarySha, secondaryShaAfterReplacement);

        string outputImagePath = Path.Combine(outputRoot, "primary.heic");
        string outputVideoPath = Path.Combine(outputRoot, "motion.mov");
        string outputBefore = DescribeDirectory(outputRoot);
        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            NativeMediaService.ExtractMediaAsync(
                inspected.ExtractionPlan,
                primaryPath,
                secondaryPath,
                outputImagePath,
                outputVideoPath,
                null));
        string secondaryShaAfterExtraction = Sha256(secondaryPath);
        string outputAfter = DescribeDirectory(outputRoot);

        Assert.Equal(ExtractionFailureCategory.SourceChanged, exception.Category);
        Assert.False(File.Exists(outputImagePath));
        Assert.False(File.Exists(outputVideoPath));
        Assert.Equal(outputBefore, outputAfter);
        string primaryShaAfterExtraction = Sha256(primaryPath);
        Assert.Equal(primaryShaBefore, primaryShaAfterExtraction);
        Assert.Equal(secondaryShaAfterReplacement, secondaryShaAfterExtraction);
        Assert.Equal(originalDesignPrimaryShaBefore, Sha256(originalDesignPrimary));
        Assert.Equal(originalDesignSecondaryShaBefore, Sha256(originalDesignSecondary));

        File.WriteAllText(
            evidencePath,
            string.Join(
                Environment.NewLine,
                "case=ReplacedSecondaryAtSamePath_FailsSourceChanged_WithNoPublishedArtifacts",
                $"primary.path={primaryPath}",
                $"secondary.path={secondaryPath}",
                $"secondary.path.before={pathBeforeReplacement}",
                $"secondary.path.after={secondaryPath}",
                $"primary.sha.before={primaryShaBefore}",
                $"inspector.primary.sha={inspected.Facts.PrimarySha256}",
                $"primary.sha.after-extraction={primaryShaAfterExtraction}",
                $"inspector.secondary.sha={inspectorSecondarySha}",
                $"secondary.sha.after-replacement={secondaryShaAfterReplacement}",
                $"secondary.sha.after-extraction={secondaryShaAfterExtraction}",
                $"design.primary.sha.before={originalDesignPrimaryShaBefore}",
                $"design.primary.sha.after={Sha256(originalDesignPrimary)}",
                $"design.secondary.sha.before={originalDesignSecondaryShaBefore}",
                $"design.secondary.sha.after={Sha256(originalDesignSecondary)}",
                "extraction.result=SourceChanged",
                "output.before=" + outputBefore,
                "output.after=" + outputAfter));
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task ReplacedPrimarySourceAtSamePath_FailsWithTypedSourceChanged()
    {
        (string originalImagePath, string videoPath, string alternateImagePath) = PrepareAppleDualCache();
        string replacementPath = Path.Combine(P2WorkspaceRoot(), "authority-replaced-primary.heic");
        Directory.CreateDirectory(Path.GetDirectoryName(replacementPath)!);
        File.Copy(originalImagePath, replacementPath, overwrite: true);

        using var inspected = await new SourceInspector().InspectWithPlanAsync(replacementPath, videoPath);
        File.Copy(alternateImagePath, replacementPath, overwrite: true);

        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            NativeMediaService.ExtractMediaAsync(
                inspected.ExtractionPlan,
                replacementPath,
                videoPath,
                null,
                null,
                null));

        Assert.Equal(ExtractionFailureCategory.SourceChanged, exception.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task ConsumedPlan_CannotBeReplayedAfterARealExtraction()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        using var workspace = new MediaWorkspace();

        await new SourceExtractor().ExtractAsync(inspected.ExtractionPlan, imagePath, videoPath, workspace);

        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            NativeMediaService.ExtractMediaAsync(
                inspected.ExtractionPlan,
                imagePath,
                videoPath,
                null,
                null,
                null));

        Assert.Equal(ExtractionFailureCategory.PlanReplay, exception.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task CancelAndRelease_AreIdempotentAndDoNotPermitReplay()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        NativeContext context = inspected.ExtractionPlan.Context!;
        nint handle = inspected.ExtractionPlan.NativeHandle;

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => NativeMediaService.ExtractMediaAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            null,
            null,
            null,
            cancellation.Token));

        Assert.Equal(NativeResult.Ok, NativeMethods.ReleaseExtractionPlan(context.Handle, handle));
        Assert.Equal(NativeResult.Ok, NativeMethods.ReleaseExtractionPlan(context.Handle, handle));
        NativeResult replay = NativeMethods.ExtractMediaWithPlan(
            context.Handle,
            handle,
            imagePath,
            videoPath,
            null,
            null,
            null);
        Assert.Equal(NativeResult.PlanReplayed, replay);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task PreCancelledAttempt_ConsumesPlanBeforeCancellationAndCannotReplay()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => NativeMediaService.ExtractMediaAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            null,
            null,
            null,
            cancellation.Token));

        ExtractionException replay = await Assert.ThrowsAsync<ExtractionException>(() => NativeMediaService.ExtractMediaAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            null,
            null,
            null));
        Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task ManagedPreflightFailure_ConsumesPlanBeforeWorkspaceAndCannotReplay()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);

        await Assert.ThrowsAsync<ArgumentNullException>(() => new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            null!));

        ExtractionException replay = await Assert.ThrowsAsync<ExtractionException>(() => NativeMediaService.ExtractMediaAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            null,
            null,
            null));
        Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task WorkspaceAllocationFailure_ConsumesPlanBeforeAllocationAndCannotReplay()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        using var workspace = new ThrowingAllocationWorkspace();

        await Assert.ThrowsAsync<IOException>(() => new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            workspace));

        ExtractionException replay = await Assert.ThrowsAsync<ExtractionException>(() => NativeMediaService.ExtractMediaAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            null,
            null,
            null));
        Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task NativeFailure_ConsumesPlanAndCannotReplay()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        using var workspace = new MediaWorkspace();

        ExtractionException failure = await Assert.ThrowsAsync<ExtractionException>(() => new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            workspace,
            context => TestNativeHarness.SetExtractorFault(context, NativeExtractorFault.WriteFail, targetArtifact: 0)));
        Assert.Equal(ExtractionFailureCategory.OutputWriteFailed, failure.Category);

        ExtractionException replay = await Assert.ThrowsAsync<ExtractionException>(() => NativeMediaService.ExtractMediaAsync(
            inspected.ExtractionPlan,
            imagePath,
            videoPath,
            null,
            null,
            null));
        Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task ConcurrentAttempts_OnlyOnePlanClaimSucceeds()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        using var firstWorkspace = new MediaWorkspace();
        using var secondWorkspace = new MediaWorkspace();
        using var start = new ManualResetEventSlim(false);

        static async Task<Exception?> Attempt(
            ManualResetEventSlim start,
            ExtractionPlan plan,
            string image,
            string video,
            IMediaWorkspace workspace)
        {
            start.Wait();
            try
            {
                await new SourceExtractor().ExtractAsync(plan, image, video, workspace);
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        Task<Exception?> first = Task.Run(() => Attempt(start, inspected.ExtractionPlan, imagePath, videoPath, firstWorkspace));
        Task<Exception?> second = Task.Run(() => Attempt(start, inspected.ExtractionPlan, imagePath, videoPath, secondWorkspace));
        start.Set();
        Exception?[] results = await Task.WhenAll(first, second);

        Assert.Contains(results, exception => exception is null);
        ExtractionException replay = Assert.IsType<ExtractionException>(
            Assert.Single(results, exception => exception is not null));
        Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
    }

    private static ManualResetEventSlim? s_lifecycleEntered;
    private static ManualResetEventSlim? s_lifecycleContinue;
    private static CancellationTokenSource? s_productionCancellation;
    private static int s_productionCancellationCallbackInvoked;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void BlockLifecycleStep(nint userData, int targetArtifact, ulong bytesProcessed)
    {
        if (bytesProcessed > 0)
        {
            s_lifecycleEntered?.Set();
            s_lifecycleContinue?.Wait();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CancelProductionExtractionStep(nint userData, int targetArtifact, ulong bytesProcessed)
    {
        if (bytesProcessed > 0)
        {
            Interlocked.Increment(ref s_productionCancellationCallbackInvoked);
            s_productionCancellation?.Cancel();
        }
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task InFlightCancellation_UsesBoundPlanTokenAndConsumesPlan()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        using var workspace = new MediaWorkspace();
        using var cancellation = new CancellationTokenSource();
        s_productionCancellation = cancellation;
        s_productionCancellationCallbackInvoked = 0;

        try
        {
            nint callback;
            unsafe
            {
                delegate* unmanaged[Cdecl]<nint, int, ulong, void> callbackPointer = &CancelProductionExtractionStep;
                callback = (nint)callbackPointer;
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                imagePath,
                videoPath,
                workspace,
                context => TestNativeHarness.SetExtractorFault(context,
                    NativeExtractorFault.None,
                    targetArtifact: 0,
                    triggerAfterBytes: 0,
                    callback,
                    nint.Zero),
                cancellation.Token));

            Assert.True(Volatile.Read(ref s_productionCancellationCallbackInvoked) > 0,
                "The production plan extraction callback did not observe written bytes.");
            ExtractionException replay = await Assert.ThrowsAsync<ExtractionException>(() => NativeMediaService.ExtractMediaAsync(
                inspected.ExtractionPlan,
                imagePath,
                videoPath,
                null,
                null,
                null));
            Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
        }
        finally
        {
            s_productionCancellation = null;
        }
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task DisposeDuringActiveExtraction_DefersContextDestroyUntilLeaseCompletes()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(imagePath, videoPath);
        NativeContext context = inspected.ExtractionPlan.Context!;
        using var workspace = new MediaWorkspace();
        using var entered = new ManualResetEventSlim(false);
        using var continueSignal = new ManualResetEventSlim(false);
        s_lifecycleEntered = entered;
        s_lifecycleContinue = continueSignal;

        try
        {
            nint callback;
            unsafe
            {
                delegate* unmanaged[Cdecl]<nint, int, ulong, void> callbackPointer = &BlockLifecycleStep;
                callback = (nint)callbackPointer;
            }

            Task<ExtractedMediaBundle> extraction = new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                imagePath,
                videoPath,
                workspace,
                context => TestNativeHarness.SetExtractorFault(context,
                    NativeExtractorFault.None,
                    targetArtifact: 0,
                    triggerAfterBytes: 0,
                    callback,
                    nint.Zero));

            Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(10))), "Native extraction did not reach the deterministic lease barrier.");
            inspected.Dispose();
            Assert.Equal(nint.Zero, inspected.ExtractionPlan.NativeHandle);

            continueSignal.Set();
            ExtractedMediaBundle extracted = await extraction;
            // P3 handoff now owns a retained context lease. Once the caller
            // is done with the returned bundle's destructive authority, its
            // disposal releases the final lease and permits context teardown.
            Assert.NotNull(extracted.CleanupPlan);
            extracted.CleanupPlan!.Dispose();
            Assert.Equal(nint.Zero, context.Handle);
            Assert.Throws<ObjectDisposedException>(() => context.AcquireOperationLease());

            ExtractionException replay = await Assert.ThrowsAsync<ExtractionException>(() => NativeMediaService.ExtractMediaAsync(
                inspected.ExtractionPlan,
                imagePath,
                videoPath,
                null,
                null,
                null));
            Assert.Equal(ExtractionFailureCategory.PlanReplay, replay.Category);
            inspected.Dispose();
        }
        finally
        {
            continueSignal.Set();
            s_lifecycleEntered = null;
            s_lifecycleContinue = null;
        }
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public void ContextDestruction_ReleasesMultipleOutstandingPlans_WithoutUsingFreedPointers()
    {
        (string imagePath, string videoPath, _) = PrepareAppleDualCache();
        using var context = TestNativeContext.Create();
        ulong contextId = TestNativeHarness.GetContextId(context.Handle);
        Assert.NotEqual(0UL, contextId);

        (nint Token, ulong Generation, nuint RecordAddress)[] plans = Enumerable.Range(0, 3)
            .Select(_ => context.InspectPlanToken(imagePath, videoPath))
            .ToArray();
        Assert.Equal(3, plans.Length);
        Assert.All(plans, plan =>
        {
            Assert.NotEqual(nint.Zero, plan.Token);
            Assert.NotEqual(0UL, plan.Generation);
            Assert.NotEqual(0U, plan.RecordAddress);
        });

        NativePlanAccounting issued = TestNativeHarness.GetLivePlanAccounting(context.Handle);
        Assert.Equal(contextId, issued.ContextId);
        Assert.Equal(3UL, issued.Issued);
        Assert.Equal(0UL, issued.Claimed);
        Assert.Equal(0UL, issued.Consumed);
        Assert.Equal(0UL, issued.Released);
        Assert.Equal(3UL, issued.LivePlanCount);
        Assert.Equal(3UL, issued.RegistryRecordCount);
        Assert.Equal(0U, issued.ContextDestroyed);

        // Dispose destroys the native context only after all active operation
        // leases complete. The safe post-destruction probe accepts only the
        // archived context id and integer token; it never receives a freed
        // lpb_context* or lpb_extraction_plan* pointer.
        context.Dispose();

        NativePlanAccounting destroyed = TestNativeHarness.GetDestroyedPlanAccounting(contextId);
        Assert.Equal(contextId, destroyed.ContextId);
        Assert.Equal(3UL, destroyed.Issued);
        Assert.Equal(0UL, destroyed.Claimed);
        Assert.Equal(0UL, destroyed.Consumed);
        Assert.Equal(3UL, destroyed.Released);
        Assert.Equal(3UL, destroyed.ReleasedOnContextDestroy);
        Assert.Equal(0UL, destroyed.LivePlanCount);
        Assert.Equal(0UL, destroyed.RegistryRecordCount);
        Assert.Equal(1U, destroyed.ContextDestroyed);

        NativeResult[] probeResults = new NativeResult[plans.Length];
        string[] planTokens = new string[plans.Length];
        for (int i = 0; i < plans.Length; i++)
        {
            planTokens[i] = $"0x{plans[i].Token.ToInt64():X16}";
            probeResults[i] = TestNativeHarness.ProbeDestroyedPlan(
                contextId,
                unchecked((ulong)plans[i].Token.ToInt64()));
            Assert.Equal(NativeResult.PlanReplayed, probeResults[i]);
        }

        string accountingEvidencePath = Path.Combine(P2RepairWorkspaceRoot(), "context-destruction-accounting.txt");
        Directory.CreateDirectory(P2RepairWorkspaceRoot());
        File.WriteAllText(
            accountingEvidencePath,
            string.Join(
                Environment.NewLine,
                "case=ContextDestruction_ReleasesMultipleOutstandingPlans_WithoutUsingFreedPointers",
                $"context.id={contextId}",
                $"issued.context-destroyed={issued.ContextDestroyed}",
                $"issued.issued={issued.Issued}",
                $"issued.claimed={issued.Claimed}",
                $"issued.consumed={issued.Consumed}",
                $"issued.released={issued.Released}",
                $"issued.live-plan-count={issued.LivePlanCount}",
                $"issued.registry-record-count={issued.RegistryRecordCount}",
                $"destroyed.context-destroyed={destroyed.ContextDestroyed}",
                $"destroyed.issued={destroyed.Issued}",
                $"destroyed.claimed={destroyed.Claimed}",
                $"destroyed.consumed={destroyed.Consumed}",
                $"destroyed.released={destroyed.Released}",
                $"destroyed.released-on-context-destroy={destroyed.ReleasedOnContextDestroy}",
                $"destroyed.live-plan-count={destroyed.LivePlanCount}",
                $"destroyed.registry-record-count={destroyed.RegistryRecordCount}",
                $"plan.tokens={string.Join(",", planTokens)}",
                $"post-destroy.probes={string.Join(",", probeResults)}",
                "post-destroy.pointer-inputs=none"));

    }

    private sealed class ThrowingAllocationWorkspace : IMediaWorkspace
    {
        private readonly MediaWorkspace _inner = new();

        public string RootDirectory => Path.GetTempPath();

        public string AllocateFilePath(string prefix, string extension) =>
            throw new IOException("Deterministic test workspace allocation failure.");

        public Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default) =>
            _inner.ComputeFileSha256Async(filePath, cancellationToken);

        public Task AssertSourceUnmodifiedAsync(string sourcePath, string expectedSha256, CancellationToken cancellationToken = default) =>
            _inner.AssertSourceUnmodifiedAsync(sourcePath, expectedSha256, cancellationToken);

        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private static string DescribeDirectory(string path)
    {
        string[] entries = Directory
            .EnumerateFileSystemEntries(path)
            .Select(entry => Path.GetRelativePath(path, entry))
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToArray();
        return entries.Length == 0 ? "<empty>" : string.Join("|", entries);
    }

    [Theory]
    [InlineData(6, ExtractionFailureCategory.AuthorityViolation)]
    [InlineData(7, ExtractionFailureCategory.PlanReplay)]
    [InlineData(8, ExtractionFailureCategory.SourceChanged)]
    [Trait("Category", "Extractor")]
    public void NativeTypedFailureCodes_MapToTypedManagedExceptions(
        int result,
        ExtractionFailureCategory expectedCategory)
    {
        using var context = NativeContext.Create();
        ExtractionException exception = Assert.Throws<ExtractionException>(() => context.ThrowIfFailed((NativeResult)result));
        Assert.Equal(expectedCategory, exception.Category);
    }
}

// ==================== Merged from Media/ExtractorW4AdversarialTests.cs ====================

/// <summary>
/// W4 tests use real Windows filesystem operations in the fixed .ai-tmp/workspace/P2/W4
/// workspace.  Synthetic source bytes are used only where the attack is on
/// transaction ownership rather than media parsing; the final test exercises
/// the Inspector-issued production plan with a cached Apple sample.
/// </summary>
public sealed class ExtractorW4AdversarialTests
{
    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "W4")]
    public async Task TempReplacementAfterFlushBeforePublish_FailsAndPreservesThirdPartyFile()
    {
        using var workspace = new W4EvidenceWorkspace("temp-replacement-before-publish");
        (string sourcePath, SourceMediaFacts facts, byte[] sourceBytes) = await CreateSyntheticInputAsync(workspace);
        var state = new BarrierState(workspace.RootDirectory, [0xFA, 0xCE, 0x01, 0x02]);
        nint callback = TempPublishCallback();
        GCHandle stateHandle = GCHandle.Alloc(state);

        ExtractionException exception;
        try
        {
            exception = await Assert.ThrowsAsync<ExtractionException>(() =>
                TestFactsExtractor.ExtractAsync(
                    facts,
                    sourcePath,
                    null,
                    workspace,
                    context => TestNativeHarness.SetExtractorFault(context,
                        NativeExtractorFault.TempPublishBarrier,
                        targetArtifact: 0,
                        triggerAfterBytes: 0,
                        callback,
                        GCHandle.ToIntPtr(stateHandle))));
        }
        finally
        {
            stateHandle.Free();
        }

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, exception.Category);
        Assert.Null(state.CallbackError);
        Assert.True(state.CallbackInvoked > 0, "The post-flush deterministic barrier did not run.");
        Assert.NotNull(state.OriginalTempPath);
        Assert.NotNull(state.ReplacementPath);
        Assert.True(File.Exists(state.OriginalTempPath), "The third-party replacement at the old temp path was deleted.");
        Assert.Equal(state.Sentinel, await File.ReadAllBytesAsync(state.OriginalTempPath));
        Assert.False(File.Exists(state.ReplacementPath), "The transaction-owned moved temp file was not removed by handle disposition.");
        AssertNoPublishedArtifactsExcept(workspace.RootDirectory, state.OriginalTempPath);
        Assert.Equal(Sha(sourceBytes), Sha(await File.ReadAllBytesAsync(sourcePath)));

        WriteEvidence(workspace, "result.json", new
        {
            test = nameof(TempReplacementAfterFlushBeforePublish_FailsAndPreservesThirdPartyFile),
            classification = "real-filesystem deterministic barrier",
            result = exception.Category.ToString(),
            error = exception.Message,
            source = DescribeFile(sourcePath),
            originalTempPath = state.OriginalTempPath,
            replacementPath = state.ReplacementPath,
            outputFiles = ListFiles(workspace.RootDirectory),
            sentinelSha256 = Sha(state.Sentinel)
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "W4")]
    public async Task DestinationCreatedAfterPreflight_IsRejectedAndPreserved()
    {
        using var workspace = new W4EvidenceWorkspace("destination-race");
        (string sourcePath, SourceMediaFacts facts, _) = await CreateSyntheticInputAsync(workspace);
        string destinationPath = string.Empty;
        var state = new BarrierState(workspace.RootDirectory, [0xDE, 0xAD, 0xBE, 0xEF]);

        workspace.OnAllocated = (prefix, path) =>
        {
            if (prefix.Equals("motion", StringComparison.OrdinalIgnoreCase))
            {
                destinationPath = path;
            }
        };

        nint callback = DestinationRaceCallback();
        GCHandle stateHandle = GCHandle.Alloc(state);
        ExtractionException exception;
        try
        {
            exception = await Assert.ThrowsAsync<ExtractionException>(() =>
                TestFactsExtractor.ExtractAsync(
                    facts,
                    sourcePath,
                    null,
                    workspace,
                    context =>
                    {
                        state.DestinationPath = destinationPath;
                        TestNativeHarness.SetExtractorFault(context,
                            NativeExtractorFault.None,
                            targetArtifact: 0,
                            triggerAfterBytes: 0,
                            callback,
                            GCHandle.ToIntPtr(stateHandle));
                    }));
        }
        finally
        {
            stateHandle.Free();
        }

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, exception.Category);
        Assert.Null(state.CallbackError);
        Assert.True(state.CallbackInvoked > 0);
        Assert.True(File.Exists(destinationPath));
        Assert.Equal(state.Sentinel, await File.ReadAllBytesAsync(destinationPath));
        Assert.False(File.Exists(Path.Combine(workspace.RootDirectory, "primary.jpg")));
        AssertNoTemporaryOrPublishedArtifacts(workspace.RootDirectory, destinationPath);

        WriteEvidence(workspace, "result.json", new
        {
            test = nameof(DestinationCreatedAfterPreflight_IsRejectedAndPreserved),
            classification = "real-filesystem deterministic destination race",
            result = exception.Category.ToString(),
            destination = DescribeFile(destinationPath),
            outputFiles = ListFiles(workspace.RootDirectory)
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "W4")]
    public async Task PostPublishReplacement_FailsIdentityAndHashValidationAndPreservesReplacement()
    {
        using var workspace = new W4EvidenceWorkspace("post-publish-replacement");
        (string sourcePath, SourceMediaFacts facts, _) = await CreateSyntheticInputAsync(workspace);
        var state = new BarrierState(workspace.RootDirectory, [0xBA, 0xAD, 0xF0, 0x0D]);
        nint callback = PostPublishCallback();
        GCHandle stateHandle = GCHandle.Alloc(state);

        ExtractionException exception;
        try
        {
            exception = await Assert.ThrowsAsync<ExtractionException>(() =>
                TestFactsExtractor.ExtractAsync(
                    facts,
                    sourcePath,
                    null,
                    workspace,
                    context =>
                    {
                        state.DestinationPath = workspace.AllocatedPaths["primary"];
                        TestNativeHarness.SetExtractorFault(context,
                            NativeExtractorFault.PostPublishBarrier,
                            targetArtifact: 0,
                            triggerAfterBytes: 0,
                            callback,
                            GCHandle.ToIntPtr(stateHandle));
                    }));
        }
        finally
        {
            stateHandle.Free();
        }

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, exception.Category);
        Assert.Null(state.CallbackError);
        Assert.True(state.CallbackInvoked > 0);
        Assert.NotNull(state.OriginalPublishedPath);
        Assert.NotNull(state.ReplacementPath);
        Assert.True(File.Exists(state.ReplacementPath));
        Assert.Equal(state.Sentinel, await File.ReadAllBytesAsync(state.ReplacementPath));
        Assert.False(File.Exists(state.OriginalPublishedPath), "The owned published object was not removed by its handle.");
        AssertNoPublishedArtifactsExcept(workspace.RootDirectory, state.ReplacementPath);

        WriteEvidence(workspace, "result.json", new
        {
            test = nameof(PostPublishReplacement_FailsIdentityAndHashValidationAndPreservesReplacement),
            classification = "real-filesystem post-publish identity/hash race",
            result = exception.Category.ToString(),
            error = exception.Message,
            movedOwnedPath = state.OriginalPublishedPath,
            replacement = DescribeFile(state.ReplacementPath),
            outputFiles = ListFiles(workspace.RootDirectory),
            replacementSha256 = Sha(state.Sentinel)
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "W4")]
    public async Task HardlinkSourceDestinationAlias_IsRejectedWithoutMutation()
    {
        using var workspace = new W4EvidenceWorkspace("hardlink-alias");
        (string sourcePath, SourceMediaFacts facts, byte[] sourceBytes) = await CreateSyntheticInputAsync(workspace);
        string hardlinkPath = Path.Combine(workspace.RootDirectory, "hardlink-output.jpg");
        bool created = NativeFileSystem.CreateHardLink(hardlinkPath, sourcePath, out int error);
        if (!created)
        {
            WriteEvidence(workspace, "result.json", new
            {
                test = nameof(HardlinkSourceDestinationAlias_IsRejectedWithoutMutation),
                classification = "real-filesystem hardlink alias",
                environmentFailure = $"CreateHardLinkW failed with Win32 error {error}.",
                source = DescribeFile(sourcePath)
            });
        }
        Assert.True(created, $"Hardlink construction failed with Win32 error {error}; this is an environment failure, not a skip.");

        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractNativeAsync(
                sourcePath,
                null,
                facts,
                hardlinkPath,
                null,
                null));

        Assert.Equal(ExtractionFailureCategory.InvalidAlias, exception.Category);
        Assert.Equal(Sha(sourceBytes), Sha(await File.ReadAllBytesAsync(sourcePath)));
        Assert.Equal(Sha(sourceBytes), Sha(await File.ReadAllBytesAsync(hardlinkPath)));

        WriteEvidence(workspace, "result.json", new
        {
            test = nameof(HardlinkSourceDestinationAlias_IsRejectedWithoutMutation),
            classification = "real-filesystem hardlink alias",
            result = exception.Category.ToString(),
            source = DescribeFile(sourcePath),
            alias = DescribeFile(hardlinkPath)
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "W4")]
    public async Task JunctionDestination_IsRejectedAsReparsePoint()
    {
        using var workspace = new W4EvidenceWorkspace("junction-reparse");
        (string sourcePath, SourceMediaFacts facts, _) = await CreateSyntheticInputAsync(workspace);
        string targetDirectory = Path.Combine(workspace.RootDirectory, "junction-target");
        string junctionPath = Path.Combine(workspace.RootDirectory, "junction-output");
        Directory.CreateDirectory(targetDirectory);
        (bool created, int exitCode, string output) = CreateJunction(junctionPath, targetDirectory);
        if (!created)
        {
            WriteEvidence(workspace, "result.json", new
            {
                test = nameof(JunctionDestination_IsRejectedAsReparsePoint),
                classification = "real-filesystem junction/reparse",
                environmentFailure = $"mklink /J failed with exit code {exitCode}: {output}"
            });
        }
        Assert.True(created, $"Junction construction failed with exit code {exitCode}: {output}; this is an environment failure, not a skip.");

        string outputPath = Path.Combine(junctionPath, "primary.jpg");
        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractNativeAsync(sourcePath, null, facts, outputPath, null, null));

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, exception.Category);
        Assert.Empty(Directory.GetFiles(targetDirectory, "*", SearchOption.AllDirectories));

        WriteEvidence(workspace, "result.json", new
        {
            test = nameof(JunctionDestination_IsRejectedAsReparsePoint),
            classification = "real-filesystem junction/reparse",
            result = exception.Category.ToString(),
            junction = junctionPath,
            targetDirectory,
            outputFiles = ListFiles(workspace.RootDirectory)
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "W4")]
    public async Task SymlinkDestination_IsRejectedAndTargetIsPreserved()
    {
        using var workspace = new W4EvidenceWorkspace("symlink-reparse");
        (string sourcePath, SourceMediaFacts facts, _) = await CreateSyntheticInputAsync(workspace);
        string targetPath = Path.Combine(workspace.RootDirectory, "foreign-target.jpg");
        string symlinkPath = Path.Combine(workspace.RootDirectory, "symlink-output.jpg");
        byte[] sentinel = [0x11, 0x22, 0x33, 0x44];
        await File.WriteAllBytesAsync(targetPath, sentinel);
        (bool created, int exitCode, string output) = CreateSymbolicFileLink(symlinkPath, targetPath);
        if (!created)
        {
            WriteEvidence(workspace, "result.json", new
            {
                test = nameof(SymlinkDestination_IsRejectedAndTargetIsPreserved),
                classification = "real-filesystem symbolic-link/reparse",
                environmentFailure = $"mklink failed with exit code {exitCode}: {output}",
                target = DescribeFile(targetPath)
            });
        }
        Assert.True(created, $"Symbolic-link construction failed with exit code {exitCode}: {output}; this is an environment failure, not a skip.");
        Assert.True(
            (File.GetAttributes(symlinkPath) & FileAttributes.ReparsePoint) != 0,
            "The filesystem did not expose the constructed destination as a reparse point.");

        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractNativeAsync(sourcePath, null, facts, symlinkPath, null, null));

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, exception.Category);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(targetPath));
        Assert.True(File.Exists(symlinkPath));

        WriteEvidence(workspace, "result.json", new
        {
            test = nameof(SymlinkDestination_IsRejectedAndTargetIsPreserved),
            classification = "real-filesystem symbolic-link/reparse",
            result = exception.Category.ToString(),
            target = DescribeFile(targetPath),
            link = symlinkPath
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "W4")]
    public async Task AppleDualFile_ProductionPlanRemainsByteExactWithHandlePublish()
    {
        W2SampleSnapshot heic = await W2SampleEvidence.CacheAsync("苹果双文件.HEIC");
        W2SampleSnapshot mov = await W2SampleEvidence.CacheAsync("苹果双文件.MOV");
        string beforeHeicCache = await W2SampleEvidence.ComputeSha256Async(heic.CachePath);
        string beforeMovCache = await W2SampleEvidence.ComputeSha256Async(mov.CachePath);
        string beforeHeicDesign = await W2SampleEvidence.ComputeSha256Async(heic.OriginalPath);
        string beforeMovDesign = await W2SampleEvidence.ComputeSha256Async(mov.OriginalPath);

        using var workspace = new W4EvidenceWorkspace("apple-dual-real-sample");
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(heic.CachePath, mov.CachePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            heic.CachePath,
            mov.CachePath,
            workspace);

        Assert.Equal(
            await W2IndependentMediaEvidence.ComputeSliceSha256Async(
                heic.CachePath,
                bundle.PrimaryImage.SourceOffset,
                bundle.PrimaryImage.ByteLength),
            bundle.PrimaryImage.Sha256);
        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(
            await W2IndependentMediaEvidence.ComputeSliceSha256Async(
                mov.CachePath,
                bundle.MotionVideo!.SourceOffset,
                bundle.MotionVideo.ByteLength),
            bundle.MotionVideo.Sha256);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.True(File.Exists(bundle.MotionVideo.Path));

        string afterHeicCache = await W2SampleEvidence.ComputeSha256Async(heic.CachePath);
        string afterMovCache = await W2SampleEvidence.ComputeSha256Async(mov.CachePath);
        string afterHeicDesign = await W2SampleEvidence.ComputeSha256Async(heic.OriginalPath);
        string afterMovDesign = await W2SampleEvidence.ComputeSha256Async(mov.OriginalPath);
        Assert.Equal(beforeHeicCache, afterHeicCache);
        Assert.Equal(beforeMovCache, afterMovCache);
        Assert.Equal(beforeHeicDesign, afterHeicDesign);
        Assert.Equal(beforeMovDesign, afterMovDesign);

        WriteEvidence(workspace, "result.json", new
        {
            test = nameof(AppleDualFile_ProductionPlanRemainsByteExactWithHandlePublish),
            classification = "production Inspector plan + real sample + independent slice SHA",
            sources = new
            {
                heic = new { before = beforeHeicCache, after = afterHeicCache, path = heic.CachePath },
                mov = new { before = beforeMovCache, after = afterMovCache, path = mov.CachePath },
                originalDesignHeic = new { before = beforeHeicDesign, after = afterHeicDesign },
                originalDesignMov = new { before = beforeMovDesign, after = afterMovDesign }
            },
            outputs = new
            {
                primary = DescribeFile(bundle.PrimaryImage.Path),
                motion = DescribeFile(bundle.MotionVideo.Path)
            }
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "W4")]
    public async Task ManagedPostNativeReplacement_IsPreservedByOwnershipCleanup()
    {
        W2SampleSnapshot heic = await W2SampleEvidence.CacheAsync("苹果双文件.HEIC");
        W2SampleSnapshot mov = await W2SampleEvidence.CacheAsync("苹果双文件.MOV");
        using var workspace = new W4ManagedMutationWorkspace("managed-post-native-replacement", heic.CachePath);
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(heic.CachePath, mov.CachePath);

        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                heic.CachePath,
                mov.CachePath,
                workspace));

        Assert.Equal(ExtractionFailureCategory.SourceChanged, exception.Category);
        Assert.True(workspace.ReplacementInjected);
        Assert.NotNull(workspace.PrimaryOutputPath);
        Assert.True(
            File.Exists(workspace.PrimaryOutputPath),
            "Managed cleanup deleted a destination that had been replaced after Native returned.");
        Assert.Equal(workspace.Sentinel, await File.ReadAllBytesAsync(workspace.PrimaryOutputPath));
        Assert.NotNull(workspace.MotionOutputPath);
        Assert.False(File.Exists(workspace.MotionOutputPath), "The still-owned motion artifact was not cleaned up.");

        WriteEvidence(workspace.Inner, "result.json", new
        {
            test = nameof(ManagedPostNativeReplacement_IsPreservedByOwnershipCleanup),
            classification = "production plan + managed post-native real-filesystem replacement",
            result = exception.Category.ToString(),
            replacement = DescribeFile(workspace.PrimaryOutputPath),
            outputFiles = ListFiles(workspace.RootDirectory)
        });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "W4")]
    public async Task ManagedPostNativeSameByteReplacement_IsPreservedByOwnershipCleanup()
    {
        W2SampleSnapshot heic = await W2SampleEvidence.CacheAsync("苹果双文件.HEIC");
        W2SampleSnapshot mov = await W2SampleEvidence.CacheAsync("苹果双文件.MOV");
        using var workspace = new W4ManagedMutationWorkspace("managed-post-native-same-byte-replacement", heic.CachePath, replaceWithSameBytes: true);
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(heic.CachePath, mov.CachePath);

        ExtractionException exception = await Assert.ThrowsAsync<ExtractionException>(() =>
            new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                heic.CachePath,
                mov.CachePath,
                workspace));

        Assert.Equal(ExtractionFailureCategory.SourceChanged, exception.Category);
        Assert.True(workspace.ReplacementInjected);
        Assert.True(workspace.ReplacedWithSameBytes);
        Assert.NotNull(workspace.PrimaryOutputPath);
        Assert.True(File.Exists(workspace.PrimaryOutputPath));
        Assert.Equal(workspace.OriginalPublishedSha256, await workspace.ComputeFileSha256Async(workspace.PrimaryOutputPath));
        Assert.NotNull(workspace.MotionOutputPath);
        Assert.False(File.Exists(workspace.MotionOutputPath), "The still-owned motion artifact was not cleaned up.");

        WriteEvidence(workspace.Inner, "result.json", new
        {
            test = nameof(ManagedPostNativeSameByteReplacement_IsPreservedByOwnershipCleanup),
            classification = "production plan + same-byte different-file-object replacement",
            result = exception.Category.ToString(),
            replacement = DescribeFile(workspace.PrimaryOutputPath),
            outputFiles = ListFiles(workspace.RootDirectory)
        });
    }

    private static async Task<(string SourcePath, SourceMediaFacts Facts, byte[] SourceBytes)> CreateSyntheticInputAsync(
        W4EvidenceWorkspace workspace)
    {
        byte[] bytes = new byte[8192];
        Random.Shared.NextBytes(bytes);
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        string sourcePath = Path.Combine(workspace.RootDirectory, "inputs", "source.jpg");
        await File.WriteAllBytesAsync(sourcePath, bytes);
        return (
            sourcePath,
            new SourceMediaFacts
            {
                Protocol = SourceProtocol.GoogleMicroVideoV1,
                PrimaryImage = new ImageFacts
                {
                    IsPresent = true,
                    Container = ImageContainer.Jpeg,
                    ByteOffset = 0,
                    ByteLength = 4096
                },
                MotionVideo = new VideoFacts
                {
                    IsPresent = true,
                    Container = VideoContainer.Mp4,
                    ByteOffset = 4096,
                    ByteLength = 4096,
                    SourceIndex = 0
                },
                PrimarySha256 = Sha(bytes)
            },
            bytes);
    }

    private static void AssertNoPublishedArtifacts(string root)
    {
        string[] files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(files, path =>
            Path.GetFileName(path).Equals("primary.jpg", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).Equals("motion.mp4", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path => Path.GetFileName(path).StartsWith(".lpb-", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertNoPublishedArtifactsExcept(string root, string? allowedPath)
    {
        string? allowedFullPath = allowedPath == null ? null : Path.GetFullPath(allowedPath);
        string[] files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(files, path =>
        {
            if (allowedFullPath != null &&
                string.Equals(Path.GetFullPath(path), allowedFullPath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            string name = Path.GetFileName(path);
            return name.Equals("primary.jpg", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("motion.mp4", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(".lpb-", StringComparison.OrdinalIgnoreCase);
        });
    }

    private static void AssertNoTemporaryOrPublishedArtifacts(string root, string foreignPath)
    {
        string foreignFullPath = Path.GetFullPath(foreignPath);
        string[] files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(files, path =>
            !string.Equals(Path.GetFullPath(path), foreignFullPath, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(path).StartsWith(".lpb-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(files, path =>
            Path.GetFileName(path).Equals("primary.jpg", StringComparison.OrdinalIgnoreCase));
    }

    private static string[] ListFiles(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static object DescribeFile(string? path) => new
    {
        path,
        exists = path != null && File.Exists(path),
        length = path != null && File.Exists(path) ? new FileInfo(path).Length : 0,
        sha256 = path != null && File.Exists(path) ? Sha(File.ReadAllBytes(path!)) : null
    };

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void WriteEvidence(W4EvidenceWorkspace workspace, string name, object value)
    {
        File.WriteAllText(
            Path.Combine(workspace.RootDirectory, name),
            JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static nint TempPublishCallback()
    {
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &OnTempPublishBarrier;
            return (nint)callback;
        }
    }

    private static nint DestinationRaceCallback()
    {
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &OnDestinationRace;
            return (nint)callback;
        }
    }

    private static nint PostPublishCallback()
    {
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &OnPostPublishBarrier;
            return (nint)callback;
        }
    }

    private static BarrierState GetState(nint userData) =>
        (BarrierState)GCHandle.FromIntPtr(userData).Target!;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnTempPublishBarrier(nint userData, int targetArtifact, ulong bytesProcessed)
    {
        BarrierState state = GetState(userData);
        if (Interlocked.CompareExchange(ref state.CallbackInvoked, 1, 0) != 0) return;
        try
        {
            string temp = Directory.GetFiles(state.Root, ".lpb-*.tmp", SearchOption.TopDirectoryOnly).Single();
            string moved = Path.Combine(state.Root, "attacker-moved-owned.tmp");
            File.Move(temp, moved, overwrite: false);
            File.WriteAllBytes(temp, state.Sentinel);
            state.OriginalTempPath = temp;
            state.ReplacementPath = moved;
        }
        catch (Exception ex)
        {
            state.CallbackError = ex.ToString();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDestinationRace(nint userData, int targetArtifact, ulong bytesProcessed)
    {
        BarrierState state = GetState(userData);
        if (Interlocked.CompareExchange(ref state.CallbackInvoked, 1, 0) != 0) return;
        try
        {
            File.WriteAllBytes(state.DestinationPath!, state.Sentinel);
        }
        catch (Exception ex)
        {
            state.CallbackError = ex.ToString();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPostPublishBarrier(nint userData, int targetArtifact, ulong bytesProcessed)
    {
        BarrierState state = GetState(userData);
        if (Interlocked.CompareExchange(ref state.CallbackInvoked, 1, 0) != 0) return;
        try
        {
            string published = state.DestinationPath!;
            string moved = Path.Combine(state.Root, "attacker-moved-published.bin");
            File.Move(published, moved, overwrite: false);
            File.WriteAllBytes(published, state.Sentinel);
            state.OriginalPublishedPath = moved;
            state.ReplacementPath = published;
            state.DestinationPath = published;
        }
        catch (Exception ex)
        {
            state.CallbackError = ex.ToString();
        }
    }

    private static (bool Created, int ExitCode, string Output) CreateJunction(string link, string target)
    {
        using Process process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        })!;
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode == 0 && Directory.Exists(link), process.ExitCode, output.Trim());
    }

    private static (bool Created, int ExitCode, string Output) CreateSymbolicFileLink(string link, string target) =>
        NativeFileSystem.CreateFileReparseLink(link, target);

    private sealed class BarrierState(string root, byte[] sentinel)
    {
        internal string Root { get; } = root;
        internal byte[] Sentinel { get; } = sentinel;
        internal string? DestinationPath { get; set; }
        internal string? OriginalTempPath { get; set; }
        internal string? OriginalPublishedPath { get; set; }
        internal string? ReplacementPath { get; set; }
        internal string? CallbackError { get; set; }
        internal int CallbackInvoked;
    }

    private sealed class W4ManagedMutationWorkspace : LivePhotoBox.Media.Workspace.IMediaWorkspace
    {
        private readonly W4EvidenceWorkspace _inner;
        private readonly string _primarySourcePath;
        private int _primarySourceShaReads;

        private readonly bool _replaceWithSameBytes;

        internal W4ManagedMutationWorkspace(string caseName, string primarySourcePath, bool replaceWithSameBytes = false)
        {
            _inner = new W4EvidenceWorkspace(caseName);
            _primarySourcePath = primarySourcePath;
            _replaceWithSameBytes = replaceWithSameBytes;
        }

        internal W4EvidenceWorkspace Inner => _inner;
        public string RootDirectory => _inner.RootDirectory;
        internal string? PrimaryOutputPath { get; private set; }
        internal string? MotionOutputPath { get; private set; }
        internal byte[] Sentinel { get; } = [0x91, 0x92, 0x93, 0x94];
        internal bool ReplacementInjected { get; private set; }
        internal bool ReplacedWithSameBytes { get; private set; }
        internal string? OriginalPublishedSha256 { get; private set; }

        public string AllocateFilePath(string prefix, string extension)
        {
            string path = _inner.AllocateFilePath(prefix, extension);
            if (prefix.Equals("primary", StringComparison.OrdinalIgnoreCase)) PrimaryOutputPath = path;
            if (prefix.Equals("motion", StringComparison.OrdinalIgnoreCase)) MotionOutputPath = path;
            return path;
        }

        public async Task<string> ComputeFileSha256Async(
            string filePath,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(filePath, _primarySourcePath, StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Increment(ref _primarySourceShaReads) == 2 &&
                PrimaryOutputPath is { } primaryOutput &&
                File.Exists(primaryOutput))
            {
                // Native has returned but the transaction rollback handle still
                // holds write+delete access on the published artifact.  Read
                // with a compatible share mode, then delete the old object and
                // create a foreign replacement at the same path before managed
                // post-native validation finishes.
                byte[] replacement;
                if (_replaceWithSameBytes)
                {
                    using var readStream = new FileStream(
                        primaryOutput, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
                    using var ms = new MemoryStream();
                    await readStream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
                    replacement = ms.ToArray();
                }
                else
                {
                    replacement = Sentinel;
                }
                OriginalPublishedSha256 = await _inner.ComputeFileSha256Async(primaryOutput, cancellationToken);
                File.Delete(primaryOutput);
                await File.WriteAllBytesAsync(primaryOutput, replacement, cancellationToken);
                ReplacementInjected = true;
                ReplacedWithSameBytes = _replaceWithSameBytes;
                return new string('0', 64);
            }

            return await _inner.ComputeFileSha256Async(filePath, cancellationToken).ConfigureAwait(false);
        }

        public Task AssertSourceUnmodifiedAsync(
            string sourcePath,
            string expectedSha256,
            CancellationToken cancellationToken = default) =>
            _inner.AssertSourceUnmodifiedAsync(sourcePath, expectedSha256, cancellationToken);

        public void Dispose() => _inner.Dispose();

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static class NativeFileSystem
    {
        private const uint SymbolicLinkFlagDirectory = 0x1;
        private const uint SymbolicLinkFlagAllowUnprivilegedCreate = 0x2;
        private const uint FsctlSetReparsePoint = 0x000900A4;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint GenericWrite = 0x40000000;
        private const int ErrorPrivilegeNotHeld = 1314;

        [StructLayout(LayoutKind.Sequential)]
        private struct ReparseGuidDataBuffer
        {
            public uint ReparseTag;
            public ushort ReparseDataLength;
            public ushort Reserved;
            public Guid ReparseGuid;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] DataBuffer;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool CreateSymbolicLinkW(string symlinkFileName, string targetFileName, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            FileShare dwShareMode,
            nint lpSecurityAttributes,
            FileMode dwCreationDisposition,
            uint dwFlagsAndAttributes,
            nint hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            Microsoft.Win32.SafeHandles.SafeFileHandle hDevice,
            uint dwIoControlCode,
            ref ReparseGuidDataBuffer lpInBuffer,
            int nInBufferSize,
            nint lpOutBuffer,
            int nOutBufferSize,
            out uint lpBytesReturned,
            nint lpOverlapped);

        internal static bool CreateHardLink(string link, string target, out int error)
        {
            bool result = CreateHardLinkW(link, target, nint.Zero);
            error = result ? 0 : Marshal.GetLastWin32Error();
            return result;
        }

        internal static bool CreateSymbolicLink(string link, string target, bool isDirectory, out int error)
        {
            uint baseFlags = isDirectory ? SymbolicLinkFlagDirectory : 0u;
            bool result = CreateSymbolicLinkW(link, target, baseFlags | SymbolicLinkFlagAllowUnprivilegedCreate);
            if (!result)
            {
                result = CreateSymbolicLinkW(link, target, baseFlags);
            }
            error = result ? 0 : Marshal.GetLastWin32Error();
            return result;
        }

        internal static (bool Created, int ExitCode, string Output) CreateFileReparseLink(string link, string target)
        {
            if (CreateSymbolicLink(link, target, isDirectory: false, out int symError) && File.Exists(link))
            {
                return (true, 0, "CreateSymbolicLinkW");
            }

            if (symError == ErrorPrivilegeNotHeld)
            {
                File.WriteAllBytes(link, []);
                using Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFileW(
                    link,
                    GenericWrite,
                    FileShare.ReadWrite | FileShare.Delete,
                    nint.Zero,
                    FileMode.Open,
                    FileFlagOpenReparsePoint | FileFlagBackupSemantics,
                    nint.Zero);
                if (handle.IsInvalid)
                {
                    int openErr = Marshal.GetLastWin32Error();
                    return (false, openErr, $"CreateFileW for FSCTL_SET_REPARSE_POINT failed with Win32 error {openErr}");
                }

                var buffer = new ReparseGuidDataBuffer
                {
                    ReparseTag = 0x00000025u,
                    ReparseDataLength = 16,
                    Reserved = 0,
                    ReparseGuid = new Guid("7B796859-8269-4A80-962E-309563E26A41"),
                    DataBuffer = new byte[16]
                };
                if (DeviceIoControl(
                        handle,
                        FsctlSetReparsePoint,
                        ref buffer,
                        Marshal.SizeOf<ReparseGuidDataBuffer>(),
                        nint.Zero,
                        0,
                        out _,
                        nint.Zero))
                {
                    return (true, 0, "FSCTL_SET_REPARSE_POINT");
                }

                int ioctlErr = Marshal.GetLastWin32Error();
                return (false, ioctlErr, $"DeviceIoControl(FSCTL_SET_REPARSE_POINT) failed with Win32 error {ioctlErr}");
            }

            return (false, symError, $"CreateSymbolicLinkW failed with Win32 error {symError}");
        }
    }
}
