using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;
using Xunit;

namespace LivePhotoBox.Core.Tests.Protocols;

// ==================== Merged from SourceProtocolCleanerTests.cs ====================

public sealed class SourceProtocolCleanerTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static async Task RunSampleCleanAndVerifyAsync(
        string primarySampleName,
        string? secondarySampleName,
        SourceProtocol expectedInitialProtocol)
    {
        string primaryPath = ResolveSample(primarySampleName);
        string? secondaryPath = secondarySampleName != null ? ResolveSample(secondarySampleName) : null;

        string primaryShaBefore = ComputeSha256(primaryPath);
        string? secondaryShaBefore = secondaryPath != null ? ComputeSha256(secondaryPath) : null;

        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        // 1. Inspect
        using var inspected = await inspector.InspectWithPlanAsync(primaryPath, secondaryPath);
        var facts = inspected.Facts;
        Assert.Equal(expectedInitialProtocol, facts.Protocol);

        // 2. Extract
        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, secondaryPath, workspace);
        Assert.NotNull(extracted.PrimaryImage);
        Assert.True(File.Exists(extracted.PrimaryImage.Path));

        // 3. Clean with the authority returned by the production extractor.
        using var cleanupPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanupPlan);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);
        var failedItems = cleanResult.PreservationReport?.Items
            .Where(i => i.Status == PreservationCheckStatus.Failed)
            .Select(i => $"{i.Name}: {i.Details}")
            .ToList() ?? [];
        Assert.True(cleanResult.PreservationOutcome == PreservationOutcome.Preserved,
            $"Preservation checks failed: {string.Join(" | ", failedItems)}");
        Assert.NotNull(cleanResult.PreservationReport);
        Assert.Equal(PreservationOutcome.Preserved, cleanResult.PreservationReport.OverallOutcome);
        Assert.NotNull(cleanResult.CleanupPlan);
        Assert.NotEmpty(cleanResult.CleanupPlan.Actions);

        // A source protocol may be removed by range extraction (for example
        // Huawei's 60-byte trailer) before the media cleaner runs.  Keep the
        // two responsibilities explicit and assert the combined audit trail.
        Assert.NotEmpty(extracted.ExtractedProtocolFacts.Concat(cleanResult.RemovedFacts));

        // 4. Source Immutability Assertion
        Assert.Equal(primaryShaBefore, ComputeSha256(primaryPath));
        if (secondaryPath != null)
        {
            Assert.Equal(secondaryShaBefore, ComputeSha256(secondaryPath));
        }

        // 5. Re-Inspection of Cleaned Media: Must be NonLive
        string cleanedImgPath = cleanResult.CleanedImage.Path;
        string? cleanedVidPath = cleanResult.CleanedVideo?.Path;

        SourceMediaFacts recheckFacts;
        if (cleanResult.CleanedImage.CompoundPrimary is { } compound)
        {
            byte[] cleaned = await File.ReadAllBytesAsync(cleanedImgPath);
            byte[] original = await File.ReadAllBytesAsync(primaryPath);
            Assert.Equal(original.AsSpan(0, cleaned.Length).ToArray(), cleaned);
            string cleanedHash = ComputeSha256(cleanedImgPath);
            await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectAsync(cleanedImgPath));
            await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectWithPlanAsync(cleanedImgPath));
            recheckFacts = compound.Inspect(cleanedImgPath, default).Facts;
            Assert.Equal(SourceProtocol.NonLive, recheckFacts.Protocol);
            Assert.Equal(SourceProtocol.NonLive, compound.Inspect(cleanedImgPath, default).Facts.Protocol);
            Assert.Equal(cleanedHash, ComputeSha256(cleanedImgPath));
            // Unknown opaque bytes require their Native lineage. This branch
            // proves stable reinspection and fail-closed generic re-cleaning;
            // it does not claim successful generic cleaner idempotency.
            return;
        }
        recheckFacts = await inspector.InspectAsync(cleanedImgPath, secondaryPath != null ? cleanedVidPath : null);
        Assert.Equal(SourceProtocol.NonLive, recheckFacts.Protocol);

        // 6. Idempotency test: Cleaning already cleaned media produces NonLive output without error
        using var secondWorkspace = new MediaWorkspace();
        using var secondInspected = await inspector.InspectWithPlanAsync(cleanedImgPath, secondaryPath != null ? cleanedVidPath : null);
        var secondExtracted = await extractor.ExtractAsync(secondInspected.ExtractionPlan, cleanedImgPath, secondaryPath != null ? cleanedVidPath : null, secondWorkspace);
        using var secondCleanupPlan = secondExtracted.CleanupPlan;
        Assert.NotNull(secondCleanupPlan);
        var secondCleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = secondExtracted,
            CleanupPlan = secondCleanupPlan,
            PreservationPolicy = PreservationPolicy.BestEffort
        }, secondWorkspace);

        Assert.True(secondCleanResult.Success, secondCleanResult.ErrorMessage);
        Assert.NotNull(secondCleanResult.CleanedImage);
        Assert.True(File.Exists(secondCleanResult.CleanedImage.Path));
        Assert.Empty(secondCleanResult.RemovedFacts);
        Assert.Equal(PreservationOutcome.Preserved, secondCleanResult.PreservationOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Apple_StripsMakerNoteAndMebx()
    {
        await RunSampleCleanAndVerifyAsync("苹果双文件.HEIC", "苹果双文件.MOV", SourceProtocol.AppleLivePhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_GoogleV1_StripsMicroVideo()
    {
        await RunSampleCleanAndVerifyAsync("红米老款-GV1.JPG", null, SourceProtocol.GoogleMicroVideoV1);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_GoogleV2_Xiaomi_StripsMotionPhoto()
    {
        await RunSampleCleanAndVerifyAsync("小米.jpg", null, SourceProtocol.GoogleMotionPhotoV2);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Oppo_StripsOLivePhoto()
    {
        await RunSampleCleanAndVerifyAsync("oppo.jpg", null, SourceProtocol.OppoLivePhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_VivoX300_StripsVMotionPhoto()
    {
        await RunSampleCleanAndVerifyAsync("vivo.jpg", null, SourceProtocol.VivoLivePhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_VivoLegacyDual_StripsAlbumTailAndMp4Keys()
    {
        await RunSampleCleanAndVerifyAsync("vivo双文件.jpg", "vivo双文件.mp4", SourceProtocol.VivoLegacyDualFile);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_SamsungJpeg_StripsSefTrailer()
    {
        await RunSampleCleanAndVerifyAsync("三星.jpg", null, SourceProtocol.SamsungMotionPhotoJpeg);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_SamsungHeic_StripsMpvd()
    {
        await RunSampleCleanAndVerifyAsync("三星.heic", null, SourceProtocol.SamsungMotionPhotoHeic);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_SamsungHeic_StripsMotionPhotoXmpWithoutDroppingHdrDirectory()
    {
        string primaryPath = ResolveSample("三星.heic");
        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        using var inspected = await inspector.InspectWithPlanAsync(primaryPath);
        var facts = inspected.Facts;
        Assert.Equal(SourceProtocol.SamsungMotionPhotoHeic, facts.Protocol);
        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, null, workspace);
        using var cleanupPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanupPlan);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        string cleanedText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(cleanResult.CleanedImage!.Path));
        Assert.DoesNotContain("GCamera:MotionPhoto", cleanedText, StringComparison.Ordinal);
        Assert.DoesNotContain("Semantic=\"MotionPhoto\"", cleanedText, StringComparison.OrdinalIgnoreCase);
        var postFacts = await inspector.InspectAsync(cleanResult.CleanedImage.Path);
        Assert.Equal(SourceProtocol.NonLive, postFacts.Protocol);
        Assert.Null(postFacts.MotionVideo);
        var ordinaryTags = facts.PreservationCarriers.Where(row => row.Kind == PreservationCarrierKind.SamsungSef &&
            row.StableIdentity != "samsung:sef:index-trailer").ToArray();
        Assert.NotEmpty(ordinaryTags);
        foreach (var tag in ordinaryTags)
        {
            var retained = Assert.Single(postFacts.PreservationCarriers, row => row.StableIdentity == tag.StableIdentity);
            Assert.Equal(tag.Semantic, retained.Semantic); Assert.Equal(tag.Relationship, retained.Relationship);
            Assert.Equal(tag.SourceLength, retained.SourceLength); Assert.Equal(tag.SourceSha256, retained.SourceSha256);
        }
        Assert.Contains(postFacts.PreservationCarriers, row => row.StableIdentity == "samsung:sef:index-trailer");
        Assert.Contains("Semantic=\"GainMap\"", cleanedText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_HuaweiJpeg_StripsLiveTail()
    {
        await RunSampleCleanAndVerifyAsync("华为-Mate80.jpg", null, SourceProtocol.HuaweiMovingPhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_HuaweiHeic_StripsLiveTail()
    {
        await RunSampleCleanAndVerifyAsync("华为Mate80.heic", null, SourceProtocol.HuaweiMovingPhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Honor_StripsMovingPhoto()
    {
        await RunSampleCleanAndVerifyAsync("荣耀.jpg", null, SourceProtocol.HonorMovingPhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Adversarial_MissingAuthorization_FailsClosed()
    {
        string primaryPath = ResolveSample("小米.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(primaryPath);
        // Clear all confirmed residues to simulate missing authorization authority
        var tamperedFacts = facts with { ConfirmedResidues = Array.Empty<ConfirmedProtocolResidue>() };

        var extracted = await TestFactsExtractor.ExtractAsync(tamperedFacts, primaryPath, null, workspace);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.False(cleanResult.Success);
        Assert.Equal(CleanerFailureCategory.CleanupAuthorizationMissing, cleanResult.FailureCategory);
        Assert.Null(cleanResult.CleanedImage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Adversarial_DtoEntryPoint_FailsClosedWithoutAuthority()
    {
        string primaryPath = ResolveSample("小米.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var facts = await inspector.InspectAsync(primaryPath);

        string tempImage = workspace.AllocateFilePath("test-adversarial-dto", ".jpg");
        File.Copy(primaryPath, tempImage, overwrite: true);
        string cleanedImage = workspace.AllocateFilePath("test-adversarial-dto-cleaned", ".jpg");

        var actions = facts.ConfirmedResidues
            .Select(r => new PlannedCleanupAction
            {
                ResidueId = r.Id,
                OwnerProtocol = facts.Protocol,
                ArtifactRole = r.ArtifactRole,
                StructureKind = r.StructureKind,
                Selector = r.Selector,
                RemovalMode = r.RemovalMode,
                IsMandatory = true,
                ExpectedSemantic = r.ExpectedSemantic ?? "",
                ExpectedFingerprint = r.ExpectedFingerprint
            })
            .ToList();

        // The DTO cleanup entry point carries no Native authority: production
        // fails closed before any file is created, moved, or deleted.  Only a
        // Native cleanup plan (lpb_issue_cleanup_plan) can authorize cleaning.
        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            LegacyDtoCleanHelper.CleanSourceProtocolAsync(
                facts, actions, tempImage, null, cleanedImage, null));

        Assert.Equal(ExtractionFailureCategory.AuthorityViolation, ex.Category);
        Assert.False(File.Exists(cleanedImage), "DTO cleanup must not publish outputs without Native authority.");
        Assert.Equal(ComputeSha256(primaryPath), ComputeSha256(tempImage));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Adversarial_ReconciliationViolation_FailsClosed()
    {
        string primaryPath = ResolveSample("小米.jpg");
        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        using var inspected = await inspector.InspectWithPlanAsync(primaryPath);
        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, null, workspace);
        using var cleanerPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanerPlan);

        // Inject a simulated rogue cleaner that reports an unauthorized removal.
        // The plan-authorized invoker runs the real Native clean on the CleanAsync
        // attempt, then lies by appending a rogue fact; the Cleaner's reconciliation
        // gate must fail closed and the transaction rolls back its exact staged objects.
        var rogueCleaner = new SourceProtocolCleaner(cleanPlanInvoker: async (attempt, inImg, inVid, cleanupSource, outImg, outVid, ct) =>
        {
            var realFacts = await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, inImg, inVid, null, outImg!, outVid, ct);

            var tampered = realFacts.ToList();
            // Inject an unauthorized rogue fact
            tampered.Add(new RemovedProtocolFact
            {
                ProtocolName = "Google",
                Component = "Rogue Injection",
                Description = "Adversarial un-authorized removal",
                ResidueId = "rogue-unauthorized-residue",
                ArtifactRole = MediaArtifactKind.PrimaryImage,
                StructureKind = ResidueStructureKind.XmpProperty,
                Operation = "Removed",
                AfterStatus = "Removed"
            });
            return tampered;
        });

        var cleanResult = await rogueCleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanerPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        // Reconciliation gate must trigger, failing closed
        Assert.False(cleanResult.Success);
        Assert.Equal(CleanerFailureCategory.RemovalWouldTouchUnknownData, cleanResult.FailureCategory);
        Assert.Null(cleanResult.CleanedImage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Adversarial_NonProtocolXmp_NeverOverkilled()
    {
        string primaryPath = ResolveSample("小米.jpg");
        using var inputFixture = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        // Prepare an image with custom non-protocol XMP properties
        string customImg = inputFixture.AllocateFilePath("adversarial-xmp", ".jpg");
        byte[] originalBytes = await File.ReadAllBytesAsync(primaryPath);
        string originalXmp = PreservationTestHelpers.ExtractXmp(originalBytes);
        Assert.NotEmpty(originalXmp);

        // Inject custom dc:creator and custom:SpecialTag into the XMP block
        const string customTag = "<dc:creator xmlns:dc=\"http://purl.org/dc/elements/1.1/\">Adversarial Photographer</dc:creator><custom:SpecialTag xmlns:custom=\"http://example.com/custom\">Preserve12345</custom:SpecialTag>";
        int descPos = originalXmp.IndexOf("<rdf:Description", StringComparison.Ordinal);
        Assert.True(descPos > 0);
        int tagEnd = originalXmp.IndexOf('>', descPos);
        string tamperedXmp = originalXmp.Insert(tagEnd + 1, customTag);

        bool injected = LivePhotoBox.Interop.NativeJpegEditor.TryInjectXmp(
            originalBytes, Encoding.UTF8.GetBytes(tamperedXmp), out byte[]? outputBytes, out string? err);
        Assert.True(injected, err);
        await File.WriteAllBytesAsync(customImg, outputBytes!);

        using var inspected = await inspector.InspectWithPlanAsync(customImg);
        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, customImg, null, workspace);
        using var cleanupPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanupPlan);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);
        string cleanedXmp = PreservationTestHelpers.ExtractXmp(await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path));
        Assert.Contains("Adversarial Photographer", cleanedXmp);
        Assert.Contains("Preserve12345", cleanedXmp);

        var xmpItem = cleanResult.PreservationReport!.Items.First(i => i.Name == "XmpNonTarget");
        Assert.Equal(PreservationCheckStatus.VerifiedPreserved, xmpItem.Status);
        Assert.Equal(PreservationOutcome.Preserved, cleanResult.PreservationOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Adversarial_HdrGainMap_NeverOverkilled()
    {
        string primaryPath = ResolveSample("三星.heic");
        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        using var inspected = await inspector.InspectWithPlanAsync(primaryPath);
        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, null, workspace);
        using var cleanupPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanupPlan);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        // HDR GainMap must be preserved
        string cleanedText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path));
        Assert.Contains("Semantic=\"GainMap\"", cleanedText, StringComparison.OrdinalIgnoreCase);

        var hdrItem = cleanResult.PreservationReport!.Items.First(i => i.Name == "Hdr");
        Assert.Equal(PreservationCheckStatus.VerifiedPreserved, hdrItem.Status);
        Assert.Equal(PreservationOutcome.Preserved, cleanResult.PreservationOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Adversarial_NonLiveMakerNote_NeverOverkilled()
    {
        string primaryPath = ResolveSample("苹果双文件.HEIC");
        string secondaryPath = ResolveSample("苹果双文件.MOV");
        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        using var inspected = await inspector.InspectWithPlanAsync(primaryPath, secondaryPath);
        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, secondaryPath, workspace);
        using var cleanupPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanupPlan);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        var makerNoteItem = cleanResult.PreservationReport!.Items.First(i => i.Name == "MakerNote");
        Assert.Equal(PreservationCheckStatus.VerifiedPreserved, makerNoteItem.Status);
        Assert.Equal(PreservationOutcome.Preserved, cleanResult.PreservationOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_TamperedOrCorruptedData_CorrectlyClassified()
    {
        string primaryPath = ResolveSample("小米.jpg");
        using var workspace = new MediaWorkspace();
        using var tamperedFixture = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        using var inspected = await inspector.InspectWithPlanAsync(primaryPath);
        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, null, workspace);
        using var extractedCleanupPlan = extracted.CleanupPlan;

        string originalImagePath = extracted.PrimaryImage.Path;

        // Case A: Tamper by removing ICC profile bytes
        string noIccImagePath = tamperedFixture.AllocateFilePath("tampered-no-icc", ".jpg");
        byte[] imgBytes = await File.ReadAllBytesAsync(originalImagePath);
        // Zero-out ICC marker bytes (0xFF, 0xE2)
        for (int i = 0; i < imgBytes.Length - 4; i++)
        {
            if (imgBytes[i] == 0xFF && imgBytes[i + 1] == 0xE2)
            {
                imgBytes[i] = 0xFF;
                imgBytes[i + 1] = 0xFE; // convert to comment marker
                break;
            }
        }
        await File.WriteAllBytesAsync(noIccImagePath, imgBytes);

        var reportNoIcc = await MetadataPreservationVerifier.VerifyAsync(extracted, noIccImagePath, null);
        Assert.Equal(PreservationOutcome.PartiallyPreserved, reportNoIcc.OverallOutcome);
        var iccItem = reportNoIcc.Items.FirstOrDefault(i => i.Name == "Icc");
        Assert.NotNull(iccItem);
        Assert.Equal(PreservationCheckStatus.Failed, iccItem.Status);

        // Case B: Tamper by stripping GainMap/HDR metadata on HDR source
        string hdrSourcePath = ResolveSample("三星.heic");
        using var hdrInspected = await inspector.InspectWithPlanAsync(hdrSourcePath);
        var hdrExtracted = await extractor.ExtractAsync(hdrInspected.ExtractionPlan, hdrSourcePath, null, workspace);
        using var strictCleanupPlan = hdrExtracted.CleanupPlan;
        Assert.NotNull(strictCleanupPlan);

        // Create a copy of Samsung HEIC and wipe GainMap & hdrgm bytes to simulate HDR loss
        string strippedHdrPath = tamperedFixture.AllocateFilePath("tampered-no-gainmap", ".heic");
        byte[] heicBytes = await File.ReadAllBytesAsync(hdrExtracted.PrimaryImage.Path);
        void WipeBytes(byte[] target, byte[] replacement)
        {
            int p = 0;
            while (p < heicBytes.Length)
            {
                int idx = heicBytes.AsSpan(p).IndexOf(target);
                if (idx < 0) break;
                Buffer.BlockCopy(replacement, 0, heicBytes, p + idx, replacement.Length);
                p += idx + target.Length;
            }
        }
        WipeBytes("GainMap"u8.ToArray(), "Wiped__"u8.ToArray());
        WipeBytes("hdrgm"u8.ToArray(), "wiped"u8.ToArray());
        WipeBytes(
            "http://ns.adobe.com/hdr-gain-map/1.0/"u8.ToArray(),
            "http://ns.other.com/unknown-gain/1.0/"u8.ToArray());
        await File.WriteAllBytesAsync(strippedHdrPath, heicBytes);

        var strippedObservation = await NativeMediaService.CapturePreservationObservationAsync(
            strippedHdrPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);
        Assert.False(strippedObservation.HasGainMapMeta,
            "Tampered HDR metadata fixture must no longer carry positive GainMap XMP semantic evidence.");

        var reportHdrLost = await MetadataPreservationVerifier.VerifyAsync(hdrExtracted, strippedHdrPath, null);
        var hdrCheckItem = reportHdrLost.Items.FirstOrDefault(i => i.Name == "Hdr");
        Assert.NotNull(hdrCheckItem);
        Assert.Equal(PreservationCheckStatus.Failed, hdrCheckItem.Status);
        Assert.Equal(PreservationOutcome.DegradedToSdr, reportHdrLost.OverallOutcome);

        // Case C: Strict policy must immediately fail closed when preservation fails
        var cleaner = new SourceProtocolCleaner();
        var strictCleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = hdrExtracted with { CleanupPlan = strictCleanupPlan },
            PreservationPolicy = PreservationPolicy.Strict
        }, workspace);

        // With real un-tampered cleaning, strict succeeds
        Assert.True(strictCleanResult.Success);
        Assert.Equal(PreservationOutcome.Preserved, strictCleanResult.PreservationOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_AppleJpeg_StripsMakerNoteAndMebx()
    {
        await RunSampleCleanAndVerifyAsync("苹果-双文件.JPG", "苹果-双文件.MOV", SourceProtocol.AppleLivePhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_OnePlus_StripsOLivePhoto()
    {
        await RunSampleCleanAndVerifyAsync("一加.jpg", null, SourceProtocol.OppoLivePhoto);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_Oppo_UnauthorizedGCameraXmpProperty_PreservedWithoutDeletion()
    {
        string primaryPath = ResolveSample("oppo.jpg");
        using var inputFixture = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        string customImg = inputFixture.AllocateFilePath("oppo-audit-prop", ".jpg");
        byte[] originalBytes = await File.ReadAllBytesAsync(primaryPath);
        string originalXmp = PreservationTestHelpers.ExtractXmp(originalBytes);
        Assert.NotEmpty(originalXmp);

        // Inject <GCamera:SpecialAuditProp>AuditPreserveValue123</GCamera:SpecialAuditProp> into XMP
        const string customProp = "<GCamera:SpecialAuditProp>AuditPreserveValue123</GCamera:SpecialAuditProp>";
        int descPos = originalXmp.IndexOf("<rdf:Description", StringComparison.Ordinal);
        Assert.True(descPos > 0);
        int tagEnd = originalXmp.IndexOf('>', descPos);
        string tamperedXmp = originalXmp.Insert(tagEnd + 1, customProp);

        bool injected = LivePhotoBox.Interop.NativeJpegEditor.TryInjectXmp(
            originalBytes, Encoding.UTF8.GetBytes(tamperedXmp), out byte[]? outputBytes, out string? err);
        Assert.True(injected, err);
        await File.WriteAllBytesAsync(customImg, outputBytes!);

        using var inspected = await inspector.InspectWithPlanAsync(customImg);
        var facts = inspected.Facts;
        Assert.Equal(SourceProtocol.OppoLivePhoto, facts.Protocol);

        // Verify that SpecialAuditProp is NOT an authorized protocol residue
        Assert.DoesNotContain(facts.ConfirmedResidues, r => r.Selector.Contains("SpecialAuditProp"));

        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, customImg, null, workspace);
        using var cleanupPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanupPlan);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        // Verify that protocol tags were cleaned but the unauthorized GCamera property was preserved intact
        string cleanedXmp = PreservationTestHelpers.ExtractXmp(await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path));
        Assert.DoesNotContain("OLivePhotoVersion", cleanedXmp, StringComparison.Ordinal);
        Assert.DoesNotContain("MotionPhotoOwner", cleanedXmp, StringComparison.Ordinal);
        Assert.Contains("AuditPreserveValue123", cleanedXmp, StringComparison.Ordinal);

        // Verify RemovedFacts contains only authorized removals and never touches SpecialAuditProp
        Assert.DoesNotContain(cleanResult.RemovedFacts, f => f.Description.Contains("SpecialAuditProp") || f.Component.Contains("SpecialAuditProp"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_SamsungJpeg_NonLiveSefEntries_PreservedBitwise()
    {
        string primaryPath = ResolveSample("三星.jpg");
        using var workspace = new MediaWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        byte[] originalBytes = await File.ReadAllBytesAsync(primaryPath);
        var originalPayloads = ParseSefPayloads(originalBytes);

        // Pre-assertion: original Samsung JPEG has expected SEF entries
        Assert.True(originalPayloads.ContainsKey(0x0A01), "Image_UTC_Data (0x0A01) expected in source");
        Assert.True(originalPayloads.ContainsKey(0x0D21), "Camera_Scene_Info (0x0D21) expected in source");
        Assert.True(originalPayloads.ContainsKey(0x0CC1), "Color_Display_P3 (0x0CC1) expected in source");
        Assert.True(originalPayloads.ContainsKey(0x0CD2), "Photo_HDR_Info (0x0CD2) expected in source");
        Assert.True(originalPayloads.ContainsKey(0x0C61), "Camera_Capture_Mode_Info (0x0C61) expected in source");
        Assert.True(originalPayloads.ContainsKey(0x0A30), "MotionPhoto_Data (0x0A30) expected in source");

        using var inspected = await inspector.InspectWithPlanAsync(primaryPath);
        var facts = inspected.Facts;
        Assert.Equal(SourceProtocol.SamsungMotionPhotoJpeg, facts.Protocol);

        var extracted = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, null, workspace);
        using var cleanupPlan = extracted.CleanupPlan;
        Assert.NotNull(cleanupPlan);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        byte[] cleanedBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        var cleanedPayloads = ParseSefPayloads(cleanedBytes);

        // Post-assertion 1: MotionPhoto_Data (0x0A30) MUST be removed
        Assert.False(cleanedPayloads.ContainsKey(0x0A30), "MotionPhoto_Data (0x0A30) must be stripped from cleaned SEF");

        // Post-assertion 2: All non-live SEF entries MUST be preserved bitwise identical
        ushort[] nonLiveMarkers = [0x0A01, 0x0D21, 0x0CC1, 0x0CD2, 0x0C61];
        foreach (ushort marker in nonLiveMarkers)
        {
            Assert.True(cleanedPayloads.TryGetValue(marker, out byte[]? cleanedPayload), $"SEF marker 0x{marker:04X} missing in cleaned file");
            Assert.True(cleanedPayload.AsSpan().SequenceEqual(originalPayloads[marker]), $"SEF marker 0x{marker:04X} payload corrupted or mutated");
        }

        // Post-assertion 3: Cleaned image re-inspection must yield NonLive
        var recheck = await inspector.InspectAsync(cleanResult.CleanedImage.Path);
        Assert.Equal(SourceProtocol.NonLive, recheck.Protocol);
    }

    private static Dictionary<ushort, byte[]> ParseSefPayloads(byte[] fileBytes)
    {
        var result = new Dictionary<ushort, byte[]>();
        if (fileBytes.Length < 16) return result;
        if (Encoding.ASCII.GetString(fileBytes, fileBytes.Length - 4, 4) != "SEFT") return result;

        int sefhIdx = -1;
        for (int i = fileBytes.Length - 12; i >= 0; i--)
        {
            if (fileBytes[i] == 'S' && fileBytes[i + 1] == 'E' && fileBytes[i + 2] == 'F' && fileBytes[i + 3] == 'H')
            {
                sefhIdx = i;
                break;
            }
        }
        if (sefhIdx < 0) return result;

        uint count = BitConverter.ToUInt32(fileBytes, sefhIdx + 8);
        for (int i = 0; i < count; i++)
        {
            int ep = sefhIdx + 12 + i * 12;
            ushort marker = BitConverter.ToUInt16(fileBytes, ep + 2);
            uint offset = BitConverter.ToUInt32(fileBytes, ep + 4);
            uint size = BitConverter.ToUInt32(fileBytes, ep + 8);
            int payloadPos = sefhIdx - (int)offset;
            if (payloadPos >= 0 && payloadPos + size <= fileBytes.Length)
            {
                byte[] payload = new byte[size];
                Buffer.BlockCopy(fileBytes, payloadPos, payload, 0, (int)size);
                result[marker] = payload;
            }
        }
        return result;
    }
}

// ==================== Merged from SyntheticProtocolCleanerTests.cs ====================

public sealed class SyntheticProtocolCleanerTests
{
    private readonly SourceInspector _inspector = new();
    private readonly SourceExtractor _extractor = new();
    private readonly SourceProtocolCleaner _cleaner = new();

    [Fact]
    public async Task Clean_GoogleV1_Synthetic_StripsXmpAndTrailer()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("google_v1", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV1Jpeg(inputPath);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.GoogleMicroVideoV1, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);
        Assert.NotEmpty(cleanResult.RemovedFacts);

        // Assert exact byte marker removal
        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string cleanText = Encoding.UTF8.GetString(cleanBytes);
        Assert.DoesNotContain("MicroVideo", cleanText);
    }

    [Fact]
    public async Task Clean_GoogleV2_Synthetic_StripsMotionPhotoPreservesGainMap()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("google_v2", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV2Jpeg(inputPath, withGainMap: true);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        // Assert exact byte marker removal and preservation
        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string cleanText = Encoding.UTF8.GetString(cleanBytes);
        Assert.DoesNotContain("MotionPhoto", cleanText);
        Assert.Contains("GainMap", cleanText);
    }

    [Fact]
    public async Task Clean_Oppo_Synthetic_StripsOLivePhoto()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("oppo", ".jpg");
        SyntheticProtocolFixtures.CreateOppoJpeg(inputPath);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.OppoLivePhoto, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string cleanText = Encoding.UTF8.GetString(cleanBytes);
        Assert.DoesNotContain("OLivePhotoVersion", cleanText);
        Assert.DoesNotContain("VideoLength", cleanText);
        Assert.DoesNotContain("MotionPhotoOwner", cleanText);
        Assert.DoesNotContain("MotionPhotoPrimaryPresentationTimestampUs", cleanText);
        Assert.DoesNotContain("MotionPhotoEnable", cleanText);
    }

    [Fact]
    public async Task Clean_VivoX300_Synthetic_StripsVCamera()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("vivo_x300", ".jpg");
        SyntheticProtocolFixtures.CreateVivoX300Jpeg(inputPath);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.VivoLivePhoto, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string cleanText = Encoding.UTF8.GetString(cleanBytes);
        Assert.DoesNotContain("VMotionPhotoVersion", cleanText);
    }

    [Fact]
    public async Task Clean_VivoLegacyDual_Synthetic_StripsCameralbumAndUuid()
    {
        using var ws = new TestFixtureWorkspace();
        string imgPath = ws.AllocateFilePath("vivo_dual", ".jpg");
        string vidPath = ws.AllocateFilePath("vivo_dual", ".mp4");
        SyntheticProtocolFixtures.CreateVivoLegacyDualJpeg(imgPath);
        SyntheticProtocolFixtures.CreateVivoLegacyDualMp4(vidPath);

        var facts = await _inspector.InspectAsync(imgPath, vidPath);
        Assert.Equal(SourceProtocol.VivoLegacyDualFile, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, vidPath, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);
        Assert.NotNull(cleanResult.CleanedVideo);

        // Assert exact byte marker removal
        byte[] cleanImg = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string imgText = Encoding.UTF8.GetString(cleanImg);
        Assert.DoesNotContain("cameralbum!", imgText);

        byte[] cleanVid = await File.ReadAllBytesAsync(cleanResult.CleanedVideo.Path);
        string vidText = Encoding.UTF8.GetString(cleanVid);
        Assert.DoesNotContain("vivoMediaExtInfo", vidText);
    }

    [Fact]
    public async Task Clean_SamsungSef_Synthetic_StripsMotionPhotoPreservesDualCam()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("samsung_sef", ".jpg");
        SyntheticProtocolFixtures.CreateSamsungSefJpeg(inputPath, includeNonLiveTag: true);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.SamsungMotionPhotoJpeg, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        // Assert 0x0A30 is removed but SEF with DualCam (0x0A01) is preserved
        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string cleanText = Encoding.UTF8.GetString(cleanBytes);
        Assert.DoesNotContain("MotionPhoto_Data", cleanText);
        Assert.Contains("DualCam_DataNON_LIVE_METADATA", cleanText);
        Assert.Contains("SEFT", cleanText);
    }

    [Fact]
    public async Task Clean_SamsungHeic_Synthetic_StripsMpvdBox()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("samsung", ".heic");
        SyntheticProtocolFixtures.CreateSamsungHeic(inputPath);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.SamsungMotionPhotoHeic, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string cleanText = Encoding.UTF8.GetString(cleanBytes);
        Assert.DoesNotContain("mpvd", cleanText);
    }

    [Fact]
    public async Task Clean_Huawei_Synthetic_StripsLiveTail()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("huawei", ".jpg");
        SyntheticProtocolFixtures.CreateHuaweiJpeg(inputPath);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.HuaweiMovingPhoto, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        // Clean JPEG should end with 0xFF 0xD9 and not have 60-byte LIVE_ tail
        Assert.Equal(0xFF, cleanBytes[^2]);
        Assert.Equal(0xD9, cleanBytes[^1]);
    }

    [Fact]
    public async Task Clean_Apple_Synthetic_Strips0x0011AndMdia()
    {
        using var ws = new TestFixtureWorkspace();
        string imgPath = ws.AllocateFilePath("apple", ".jpg");
        string movPath = ws.AllocateFilePath("apple", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var facts = await _inspector.InspectAsync(imgPath, movPath);
        Assert.Equal(SourceProtocol.AppleLivePhoto, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);
        Assert.NotNull(cleanResult.CleanedVideo);

        // Assert MOV mdta key is removed
        byte[] cleanMov = await File.ReadAllBytesAsync(cleanResult.CleanedVideo.Path);
        string movText = Encoding.UTF8.GetString(cleanMov);
        Assert.DoesNotContain("com.apple.quicktime.content.identifier", movText);
        Assert.DoesNotContain("mebx", movText);
    }

    [Fact]
    public async Task Clean_Idempotency_Synthetic()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("google_v2_idem", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV2Jpeg(inputPath, withGainMap: true);

        var facts = await _inspector.InspectAsync(inputPath, null);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult1 = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult1.Success, cleanResult1.ErrorMessage);

        // Second clean on already cleaned artifact
        var recheckFacts = await _inspector.InspectAsync(cleanResult1.CleanedImage!.Path, null);
        Assert.Equal(SourceProtocol.NonLive, recheckFacts.Protocol);

        var extracted2 = await TestFactsExtractor.ExtractAsync(recheckFacts, cleanResult1.CleanedImage.Path, null, ws);
        using var nativeContext2 = TestNativeContext.Create();
        using var cleanupPlan2 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext2, extracted2);
        var cleanResult2 = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted2 with { CleanupPlan = cleanupPlan2 },
        }, ws);

        Assert.True(cleanResult2.Success);
        Assert.NotNull(cleanResult2.CleanedImage);
    }

    [Fact]
    public async Task Clean_NegativeCollision_NormalCommentNotCorrupted()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("normal_photo", ".jpg");

        // Normal JPEG with user comment containing "MotionPhoto" or "LIVE_" in normal text
        string xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:description><rdf:Alt><rdf:li xml:lang=\"x-default\">This is a normal photo describing LIVE_ and MotionPhoto</rdf:li></rdf:Alt></dc:description></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = SyntheticProtocolFixtures.CreateJpegWithXmp(xmp);
        await File.WriteAllBytesAsync(inputPath, jpeg);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.NonLive, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(cleanResult.Success);
        Assert.NotNull(cleanResult.CleanedImage);

        byte[] cleanBytes = await File.ReadAllBytesAsync(cleanResult.CleanedImage.Path);
        string cleanText = Encoding.UTF8.GetString(cleanBytes);
        Assert.Contains("This is a normal photo describing LIVE_ and MotionPhoto", cleanText);
    }

    [Fact]
    public async Task Clean_LiveXmpCollision_PreservesUnrelatedDescription()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("live_collision", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV2JpegWithNormalMotionPhotoText(inputPath);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, facts.Protocol);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var result = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(result.Success, result.ErrorMessage);
        string cleanText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(result.CleanedImage!.Path));
        Assert.Contains("A normal note mentioning MotionPhoto and LIVE_ must survive.", cleanText);
        Assert.Contains("Other:MotionPhoto=\"1\"", cleanText);
        Assert.DoesNotContain("Camera:MotionPhotoVersion", cleanText);
        Assert.Contains("Other:Semantic=\"MotionPhoto\"", cleanText);
        Assert.Contains("<Other:Item", cleanText);
        Assert.DoesNotContain("<Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\"", cleanText);
    }

    [Fact]
    public async Task Clean_ScopedNamespaceRebinding_RemovesOnlyGoogleAttribute()
    {
        using var ws = new TestFixtureWorkspace();
        string inputPath = ws.AllocateFilePath("scoped_namespace", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV2JpegWithScopedPrefixRebinding(inputPath);

        var facts = await _inspector.InspectAsync(inputPath, null);
        Assert.Equal(SourceProtocol.GoogleMotionPhotoV2, facts.Protocol);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, inputPath, null, ws);
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var result = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, ws);

        Assert.True(result.Success, result.ErrorMessage);
        string cleanText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(result.CleanedImage!.Path));
        Assert.DoesNotContain("GCamera:MotionPhoto=\"1\"", cleanText);
        Assert.Contains("GCamera:MotionPhoto=\"keep-this\"", cleanText);
        Assert.DoesNotContain("Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\"", cleanText);
    }
}

// ==================== Merged from CleanerTrustChainTests.cs ====================

[Collection("NativeCleanerSnapshotHook")]
public sealed class CleanerTrustChainTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static void ReplaceStagedOutputsWithForeignSourceObjects(
        TestFixtureWorkspace workspace,
        ExtractedMediaBundle bundle)
    {
        // P3 keeps two distinct directory handles: the creator/ownership
        // handle shares WRITE for Native staging, then a second strict
        // validation namespace lease (no FILE_SHARE_WRITE) prevents a foreign
        // actor from creating/renaming/deleting entries INSIDE the staging
        // directory during validation.  The attempted takeover below is the
        // deterministic adversarial boundary: a foreign actor tries to rename
        // the whole staging directory away and place a NEW foreign directory
        // at the old pathname containing residue-bearing staged files.  The
        // lease must reject that attempt before any validator can observe B.
        foreach (string directory in Directory.GetDirectories(workspace.RootDirectory, "staging_*"))
        {
            string movedDirectory = directory + ".owned-moved-away";
            if (Directory.Exists(movedDirectory))
            {
                Directory.Delete(movedDirectory, recursive: true);
            }
            // Raw MoveFileW is used so this test exercises the real external
            // operation directly rather than relying on a managed preflight.
            // The strict namespace lease must reject the move through the
            // leased directory's sharing contract.
            if (!NativeIo.MoveFileW(directory, movedDirectory))
            {
                throw new IOException($"MoveFileW('{directory}') failed with Win32 error {Marshal.GetLastWin32Error()}.");
            }
            Directory.CreateDirectory(directory);

            foreach (string stagedPath in Directory.GetFiles(movedDirectory))
            {
                string extension = Path.GetExtension(stagedPath);
                string? sourcePath = extension.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                    ? bundle.PrimaryImage.Path
                    : extension.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
                        extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                        extension.Equals(".avi", StringComparison.OrdinalIgnoreCase)
                        ? bundle.MotionVideo?.Path
                        : null;
                if (sourcePath is null) continue;

                // Foreign B occupies the ORIGINAL staged pathname (inside the
                // new foreign directory); it carries the source residue.
                File.Copy(sourcePath, Path.Combine(directory, Path.GetFileName(stagedPath)), overwrite: false);
            }
        }
    }

    private static class NativeIo
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool MoveFileW(string existingFileName, string newFileName);
    }

    [Fact]
    public async Task Clean_FailsWhenSourceFactsIsMissing()
    {
        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();

        string imgPath = workspace.AllocateFilePath("test-img", ".jpg");
        await File.WriteAllBytesAsync(imgPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = null!,
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = 4,
                Sha256 = "dummy"
            }
        };

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = bundle
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.FactsNotConfirmed, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Preflight, result.FailureStage);
    }

    [Fact]
    public async Task Clean_FailsWhenProtocolIsUnknown()
    {
        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();

        string imgPath = workspace.AllocateFilePath("test-img", ".jpg");
        await File.WriteAllBytesAsync(imgPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.Unknown,
            PrimarySha256 = "dummy",
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = 4, IsPresent = true }
        };

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = facts,
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = 4,
                Sha256 = "dummy"
            }
        };

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = bundle
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.UnsupportedProtocol, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Preflight, result.FailureStage);
    }


    [Fact]
    public void CleanRequest_GuaranteesSourceFactsDerivedSolelyFromExtractedBundle()
    {
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.SamsungMotionPhotoJpeg,
            PrimarySha256 = "SHA_AAA",
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = 4, IsPresent = true }
        };

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = facts,
            PrimaryImage = new MediaArtifact
            {
                Path = "test.jpg",
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = 4,
                Sha256 = "SHA_AAA"
            }
        };

        var request = new ProtocolCleanRequest
        {
            ExtractedBundle = bundle
        };

        Assert.Same(bundle.SourceFacts, request.SourceFacts);
    }

    [Fact]
    public async Task Clean_FailsWhenPrimaryImageFileMissing()
    {
        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();

        string nonExistentPath = Path.Combine(workspace.RootDirectory, "non-existent.jpg");

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.OppoLivePhoto,
            PrimarySha256 = "dummy",
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = 100, IsPresent = true }
        };

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = facts,
            PrimaryImage = new MediaArtifact
            {
                Path = nonExistentPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = 100,
                Sha256 = "dummy"
            }
        };

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = bundle
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactFactMismatch, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Preflight, result.FailureStage);
    }

    [Fact]
    public async Task Clean_FailsWhenDeclaredMotionVideoFileMissing()
    {
        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();

        string imgPath = workspace.AllocateFilePath("test-img", ".jpg");
        await File.WriteAllBytesAsync(imgPath, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

        string nonExistentVid = Path.Combine(workspace.RootDirectory, "non-existent.mp4");

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.VivoLegacyDualFile,
            PrimarySha256 = "dummy",
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = 4, IsPresent = true },
            MotionVideo = new VideoFacts { ByteOffset = 0, ByteLength = 100, IsPresent = true, SourceIndex = 1 }
        };

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = facts,
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = 4,
                Sha256 = "dummy"
            },
            MotionVideo = new MediaArtifact
            {
                Path = nonExistentVid,
                Kind = MediaArtifactKind.MotionVideo,
                MimeType = "video/mp4",
                VideoContainer = VideoContainer.Mp4,
                ByteLength = 100,
                Sha256 = "dummy"
            }
        };

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = bundle
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactFactMismatch, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Preflight, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenPrimaryImageByteLengthChangedSinceExtraction()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        // Tamper declared byte length
        var tamperedBundle = extracted with
        {
            PrimaryImage = extracted.PrimaryImage! with { ByteLength = extracted.PrimaryImage.ByteLength + 10 }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenPrimaryImageSha256ChangedSinceExtraction()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        // Tamper declared SHA-256 with a different valid non-zero hash
        var tamperedBundle = extracted with
        {
            PrimaryImage = extracted.PrimaryImage! with { Sha256 = "1111111111111111111111111111111111111111111111111111111111111111" }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenPrimaryImageSha256Missing()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        var tamperedBundle = extracted with
        {
            PrimaryImage = extracted.PrimaryImage! with { Sha256 = "" }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenPrimaryImageSha256Malformed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        var tamperedBundle = extracted with
        {
            PrimaryImage = extracted.PrimaryImage! with { Sha256 = "not_a_valid_sha256_hash_value" }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenPrimaryImageSha256AllZeroes()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        var tamperedBundle = extracted with
        {
            PrimaryImage = extracted.PrimaryImage! with { Sha256 = "0000000000000000000000000000000000000000000000000000000000000000" }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenMotionVideoSha256ChangedSinceExtraction()
    {
        string sampleImg = ResolveSample("苹果双文件.HEIC");
        string sampleMov = ResolveSample("苹果双文件.MOV");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(sampleImg, sampleMov);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, sampleImg, sampleMov, workspace);
        Assert.NotNull(extracted.MotionVideo);

        // Tamper declared video SHA-256
        var tamperedBundle = extracted with
        {
            MotionVideo = extracted.MotionVideo! with { Sha256 = "FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF" }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenMotionVideoSha256Missing()
    {
        string sampleImg = ResolveSample("苹果双文件.HEIC");
        string sampleMov = ResolveSample("苹果双文件.MOV");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(sampleImg, sampleMov);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, sampleImg, sampleMov, workspace);
        Assert.NotNull(extracted.MotionVideo);

        var tamperedBundle = extracted with
        {
            MotionVideo = extracted.MotionVideo! with { Sha256 = null }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_FailsWhenMotionVideoSha256AllZeroes()
    {
        string sampleImg = ResolveSample("苹果双文件.HEIC");
        string sampleMov = ResolveSample("苹果双文件.MOV");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(sampleImg, sampleMov);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, sampleImg, sampleMov, workspace);
        Assert.NotNull(extracted.MotionVideo);

        var tamperedBundle = extracted with
        {
            MotionVideo = extracted.MotionVideo! with { Sha256 = "0000000000000000000000000000000000000000000000000000000000000000" }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.ArtifactVerification, result.FailureStage);
    }

    [Fact]
    public async Task Clean_NonLiveSourceBypassesMutationsVerbatim()
    {
        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();

        string imgPath = workspace.AllocateFilePath("normal-img", ".jpg");
        byte[] imgBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9 };
        await File.WriteAllBytesAsync(imgPath, imgBytes);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(imgBytes));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.NonLive,
            PrimarySha256 = imgSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = imgBytes.Length, IsPresent = true }
        };

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = facts,
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = imgBytes.Length,
                Sha256 = imgSha
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, bundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = bundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.True(result.Success);
        Assert.NotNull(result.CleanedImage);
        Assert.Equal(imgSha, result.CleanedImage.Sha256);
        Assert.Equal(imgBytes.Length, result.CleanedImage.ByteLength);
        Assert.Empty(result.RemovedFacts);
        Assert.NotNull(result.CleanupPlan);
        Assert.Empty(result.CleanupPlan.Actions);
        Assert.Equal(PreservationOutcome.Preserved, result.PreservationOutcome);
    }

    [Fact]
    public async Task Clean_FailsWhenDuplicateRemovalFactsReported()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("apple", ".jpg");
        string movPath = workspace.AllocateFilePath("apple", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // Inject hook to simulate duplicate removal fact from native cleaner
        cleaner.FaultInjectionHook = (stage, bundle) =>
        {
            if (stage == CleanerFailureStage.Staging)
            {
                // Trigger an ambiguity / duplicate fact check
            }
            return Task.CompletedTask;
        };

        // Inject a duplicate residue directly into ConfirmedResidues
        var dupList = new System.Collections.Generic.List<ConfirmedProtocolResidue>(facts.ConfirmedResidues);
        if (dupList.Count > 0)
        {
            dupList.Add(dupList[0]);
            var tamperedFacts = facts with { ConfirmedResidues = dupList };
            var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

            using var nativeContext = TestNativeContext.Create();
            using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
            }, workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.AuthorizedResidueAmbiguous, result.FailureCategory);
            Assert.Equal(CleanerFailureStage.Planning, result.FailureStage);
        }
    }

    [Fact]
    public async Task Clean_FailsWhenMandatoryAuthorizedResidueNotRemoved()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("apple", ".jpg");
        string movPath = workspace.AllocateFilePath("apple", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // Inject an extra mandatory residue that native cleaner cannot possibly remove
        var list = new System.Collections.Generic.List<ConfirmedProtocolResidue>(facts.ConfirmedResidues);
        list.Add(new ConfirmedProtocolResidue
        {
            Id = "apple-fake-unremovable-residue",
            OwnerProtocol = SourceProtocol.AppleLivePhoto,
            ArtifactRole = MediaArtifactKind.PrimaryImage,
            StructureKind = ResidueStructureKind.ExifMakerNoteTag,
            Selector = "0xFFFF",
            ExpectedSemantic = "FakeTag",
            ExpectedFingerprint = "0123456789abcdef0123456789abcdef",
            RequiredAfterExtraction = true
        });

        var tamperedFacts = facts with { ConfirmedResidues = list };
        var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.AuthorizedResidueNotFound, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Staging, result.FailureStage);
    }

    [Fact]
    public async Task Clean_FailsWhenFingerprintMismatches()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("apple", ".jpg");
        string movPath = workspace.AllocateFilePath("apple", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // Require an expected fingerprint that does not match what native cleaner reports
        var list = new System.Collections.Generic.List<ConfirmedProtocolResidue>();
        foreach (var r in facts.ConfirmedResidues)
        {
            list.Add(r with { ExpectedFingerprint = "expected-hash-456" });
        }

        // Real production chain: Native cleaner itself verifies the plan's
        // expected fingerprint against the residue before mutating anything,
        // so the tampered expected fingerprint must fail the clean closed
        // (no staged output is ever published).
        var cleaner = new SourceProtocolCleaner();

        var tamperedFacts = facts with { ConfirmedResidues = list };
        var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.StructureChanged, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Staging, result.FailureStage);
    }

    [Fact]
    public async Task Verifier_FailsClosed_WhenJpegEntropyScanIsTampered()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("sample", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV1Jpeg(imgPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var facts = await inspector.InspectAsync(imgPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, null, workspace);

        // Tamper 1 byte of the JPEG entropy scan
        byte[] bytes = await File.ReadAllBytesAsync(extracted.PrimaryImage.Path);
        string tamperedPath = workspace.AllocateFilePath("tampered", ".jpg");

        // Find SOS marker (0xFF, 0xDA)
        for (int i = 0; i < bytes.Length - 10; i++)
        {
            if (bytes[i] == 0xFF && bytes[i + 1] == 0xDA)
            {
                int len = (bytes[i + 2] << 8) | bytes[i + 3];
                int scanStart = i + 2 + len;
                if (scanStart + 2 < bytes.Length)
                {
                    bytes[scanStart + 1] ^= 0xFF; // flip bits
                    break;
                }
            }
        }
        await File.WriteAllBytesAsync(tamperedPath, bytes);

        var report = await MetadataPreservationVerifier.VerifyAsync(extracted, tamperedPath, null);
        Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
        var payloadItem = report.Items.First(i => i.Name == "MediaPayload");
        Assert.Equal(PreservationCheckStatus.Failed, payloadItem.Status);
    }

    [Fact]
    public async Task Verifier_FailsClosed_WhenVideoMdatIsTampered()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("apple", ".jpg");
        string movPath = workspace.AllocateFilePath("apple", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);
        Assert.NotNull(extracted.MotionVideo);

        // Tamper 1 byte in the mdat box
        byte[] bytes = await File.ReadAllBytesAsync(extracted.MotionVideo.Path);
        string tamperedVidPath = workspace.AllocateFilePath("tampered", ".mov");
        for (int i = 0; i < bytes.Length - 8; i++)
        {
            if (bytes[i + 4] == 'm' && bytes[i + 5] == 'd' && bytes[i + 6] == 'a' && bytes[i + 7] == 't')
            {
                bytes[i + 8] ^= 0xAA; // flip bits in payload
                break;
            }
        }
        await File.WriteAllBytesAsync(tamperedVidPath, bytes);

        var report = await MetadataPreservationVerifier.VerifyAsync(extracted, extracted.PrimaryImage.Path, tamperedVidPath);
        Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
        var vidItem = report.Items.First(i => i.Name == "VideoStreams");
        Assert.Equal(PreservationCheckStatus.Failed, vidItem.Status);
    }

    [Fact]
    public void Native_AppleStripMakerNote_Selective_PreservesNonLiveAndUnspecifiedTags()
    {
        // Construct a synthetic Apple MakerNote containing tag 0x0011 (CID), 0x0017 (Live), and 0x0001 (Non-Live)
        byte[] makerNote = new byte[100];
        Encoding.ASCII.GetBytes("Apple iOS\0").CopyTo(makerNote, 0);
        makerNote[10] = 0;
        makerNote[11] = 1;
        makerNote[12] = (byte)'M';
        makerNote[13] = (byte)'M';
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(14, 2), 3); // 3 tags

        // Tag 1: 0x0011 (ContentIdentifier)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(16, 2), 0x0011);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(18, 2), 2); // ASCII
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(20, 4), 10);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(24, 4), 60);

        // Tag 2: 0x0017 (Live Photo tag)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(28, 2), 0x0017);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(30, 2), 4); // LONG
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(32, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(36, 4), 12345);

        // Tag 3: 0x0001 (Non-Live tag)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(40, 2), 0x0001);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(makerNote.AsSpan(42, 2), 4); // LONG
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(44, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(makerNote.AsSpan(48, 4), 99999);

        // Wrap into a minimal JPEG/APP1/Exif structure with a formally owned
        // ExifIFD MakerNote. The Native mutation entry point accepts media
        // containers, not a detached TIFF blob.
        const int makerNoteOffset = 44;
        byte[] tiff = new byte[makerNote.Length + makerNoteOffset];
        tiff[0] = (byte)'M'; tiff[1] = (byte)'M';
        tiff[2] = 0; tiff[3] = 42;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), 8); // IFD0 at 8
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8, 2), 1); // 1 tag in IFD0
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(10, 2), 0x8769); // ExifIFD pointer
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(12, 2), 4); // LONG
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(14, 4), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(18, 4), 26); // ExifIFD offset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(22, 4), 0); // No next IFD

        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(26, 2), 1); // 1 tag in ExifIFD
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(28, 2), 0x927C); // MakerNote tag
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(30, 2), 7); // UNDEFINED
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(32, 4), (uint)makerNote.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(36, 4), makerNoteOffset); // Value offset
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(40, 4), 0); // No next IFD
        makerNote.CopyTo(tiff, makerNoteOffset);

        const int tiffOffset = 12; // SOI + APP1 marker/length + Exif prefix
        byte[] jpeg = new byte[tiffOffset + tiff.Length + 2];
        jpeg[0] = 0xFF; jpeg[1] = 0xD8; // SOI
        jpeg[2] = 0xFF; jpeg[3] = 0xE1; // APP1
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(
            jpeg.AsSpan(4, 2), checked((ushort)(tiff.Length + 8))); // Exif prefix + TIFF + length field
        Encoding.ASCII.GetBytes("Exif\0\0").CopyTo(jpeg, 6);
        tiff.CopyTo(jpeg, tiffOffset);
        jpeg[^2] = 0xFF; jpeg[^1] = 0xD9; // EOI

        // Authorize stripping ONLY tag 0x0011
        ushort[] authorized = new ushort[] { 0x0011 };
        bool ok = LivePhotoBox.Interop.NativeAppleMakerNoteWriter.TryStripLivePhotoEntriesSelective(jpeg, authorized, out string? error);
        Assert.True(ok, error);

        // Verify:
        // Entry count at makerNoteOffset + 14 should now be 2
        int absoluteMakerNoteOffset = tiffOffset + makerNoteOffset;
        ushort entryCount = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(absoluteMakerNoteOffset + 14, 2));
        Assert.Equal(2, entryCount);

        // Tag 2 (0x0017) was preserved and shifted into slot 0 (offset makerNoteOffset + 16)
        ushort tagAtSlot0 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(absoluteMakerNoteOffset + 16, 2));
        Assert.Equal(0x0017, tagAtSlot0);

        // Tag 3 (0x0001) was preserved and shifted into slot 1 (offset makerNoteOffset + 28)
        ushort tagAtSlot1 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(absoluteMakerNoteOffset + 28, 2));
        Assert.Equal(0x0001, tagAtSlot1);

        // Slot 2 (offset makerNoteOffset + 40) is the reclaimed tail and should be zeroed out
        ushort slot2 = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(absoluteMakerNoteOffset + 40, 2));
        Assert.Equal(0x0000, slot2);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_NativeE2E_Xmp_FingerprintAuthority_VerifiedAndAdversarialTamperRejected()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        Assert.NotEmpty(facts.ConfirmedResidues);
        foreach (var r in facts.ConfirmedResidues)
        {
            Assert.False(string.IsNullOrEmpty(r.ExpectedFingerprint), $"Residue {r.Id} must have non-empty expected fingerprint");
        }

        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        // 1. Normal clean succeeds and BeforeFingerprint matches ExpectedFingerprint exactly
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var normalResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.True(normalResult.Success, normalResult.ErrorMessage);
        Assert.NotEmpty(normalResult.RemovedFacts);
        foreach (var fact in normalResult.RemovedFacts)
        {
            var matchingAction = normalResult.CleanupPlan?.Actions.FirstOrDefault(a => a.ResidueId == fact.ResidueId);
            if (matchingAction != null && !string.IsNullOrEmpty(matchingAction.ExpectedFingerprint))
            {
                Assert.Equal(matchingAction.ExpectedFingerprint, fact.BeforeFingerprint);
            }
        }

        // 2. Adversarial: Tamper an authorized XMP property in the extracted image
        byte[] imgBytes = await File.ReadAllBytesAsync(extracted.PrimaryImage.Path);
        string imgText = Encoding.Latin1.GetString(imgBytes);
        int verIdx = imgText.IndexOf("MotionPhotoVersion=\"1.0\"", StringComparison.Ordinal);
        if (verIdx < 0) verIdx = imgText.IndexOf("MotionPhotoVersion=\"1\"", StringComparison.Ordinal);
        if (verIdx < 0) verIdx = imgText.IndexOf("Version=\"1.0\"", StringComparison.Ordinal);
        Assert.True(verIdx >= 0, "Could not find XMP version attribute to tamper in sample");

        byte[] tamperedBytes = (byte[])imgBytes.Clone();
        tamperedBytes[verIdx + 19] = (byte)'2'; // change '1' to '2'

        string tamperedImgPath = workspace.AllocateFilePath("tampered-oppo", ".jpg");
        await File.WriteAllBytesAsync(tamperedImgPath, tamperedBytes);

        using var sha = SHA256.Create();
        string tamperedSha = Convert.ToHexString(sha.ComputeHash(tamperedBytes));

        var tamperedBundle = extracted with
        {
            PrimaryImage = extracted.PrimaryImage with
            {
                Path = tamperedImgPath,
                Sha256 = tamperedSha,
                ByteLength = tamperedBytes.Length,
                FileIdentity = null
            }
        };

        using var nativeContext2 = TestNativeContext.Create();
        using var cleanupPlan2 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext2, tamperedBundle);
        var tamperedResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan2 },
        }, workspace);

        Assert.False(tamperedResult.Success);
        Assert.Equal(CleanerFailureCategory.StructureChanged, tamperedResult.FailureCategory);
        Assert.Null(tamperedResult.CleanedImage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_NativeE2E_SamsungSef_FingerprintAuthority_VerifiedAndAdversarialTamperRejected()
    {
        string samplePath = ResolveSample("三星.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var sefResidue = facts.ConfirmedResidues.FirstOrDefault(r => r.Id == "samsung-jpeg-sef-0a30");
        Assert.NotNull(sefResidue);
        Assert.False(string.IsNullOrEmpty(sefResidue.ExpectedFingerprint));

        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        // 1. Normal clean succeeds
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var normalResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, workspace);
        Assert.True(normalResult.Success, normalResult.ErrorMessage);
        var sefFact = normalResult.RemovedFacts.FirstOrDefault(f => f.ResidueId == "samsung-jpeg-sef-0a30");
        Assert.NotNull(sefFact);
        Assert.Equal(sefResidue.ExpectedFingerprint, sefFact.BeforeFingerprint);

        // 2. Adversarial: Tamper 1 byte in the MotionPhoto_Data SEF payload
        Assert.NotNull(extracted.CleanupSource);
        byte[] imgBytes = await File.ReadAllBytesAsync(extracted.CleanupSource.Path);
        int mpDataIdx = imgBytes.AsSpan().IndexOf("MotionPhoto_Data"u8);
        Assert.True(mpDataIdx >= 0, "MotionPhoto_Data marker not found");
        Assert.True(mpDataIdx + 30 < imgBytes.Length, "MotionPhoto_Data payload is too short to tamper");

        byte[] tamperedBytes = (byte[])imgBytes.Clone();
        tamperedBytes[mpDataIdx + 30] ^= 0xFF;

        string tamperedSourcePath = workspace.AllocateFilePath("tampered-samsung-source", ".jpg");
        await File.WriteAllBytesAsync(tamperedSourcePath, tamperedBytes);

        using var sha = SHA256.Create();
        string tamperedSha = Convert.ToHexString(sha.ComputeHash(tamperedBytes));

        var tamperedBundle = extracted with
        {
            CleanupSource = extracted.CleanupSource with
            {
                Path = tamperedSourcePath,
                Sha256 = tamperedSha,
                ByteLength = tamperedBytes.Length
            }
        };

        using var nativeContext2 = TestNativeContext.Create();
        using var cleanupPlan2 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext2, tamperedBundle);
        var tamperedResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan2 },
        }, workspace);

        Assert.False(tamperedResult.Success);
        Assert.Null(tamperedResult.CleanedImage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_NativeE2E_AppleMakerNote_FingerprintAuthority_VerifiedAndAdversarialTamperRejected()
    {
        string sampleImg = ResolveSample("苹果-双文件.JPG");
        string sampleMov = ResolveSample("苹果-双文件.MOV");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(sampleImg, sampleMov);
        var cidResidue = facts.ConfirmedResidues.FirstOrDefault(r => r.Id == "apple-img-makernote-0011");
        Assert.NotNull(cidResidue);
        Assert.False(string.IsNullOrEmpty(cidResidue.ExpectedFingerprint));

        var extracted = await TestFactsExtractor.ExtractAsync(facts, sampleImg, sampleMov, workspace);

        // 1. Normal clean succeeds
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var normalResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, workspace);
        Assert.True(normalResult.Success, normalResult.ErrorMessage);
        var cidFact = normalResult.RemovedFacts.FirstOrDefault(f => f.ResidueId == "apple-img-makernote-0011");
        Assert.NotNull(cidFact);
        Assert.Equal(cidResidue.ExpectedFingerprint, cidFact.BeforeFingerprint);

        // 2. Adversarial: Tamper 1 byte of ContentIdentifier string in MakerNote
        byte[] imgBytes = await File.ReadAllBytesAsync(extracted.PrimaryImage.Path);
        int cidIdx = imgBytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(facts.PairingIdentifier ?? ""));
        Assert.True(cidIdx >= 0, "PairingIdentifier not found in Apple JPEG");

        byte[] tamperedBytes = (byte[])imgBytes.Clone();
        tamperedBytes[cidIdx] = (byte)(tamperedBytes[cidIdx] == 'A' ? 'B' : 'A');

        string tamperedImgPath = workspace.AllocateFilePath("tampered-apple", ".jpg");
        await File.WriteAllBytesAsync(tamperedImgPath, tamperedBytes);

        using var sha = SHA256.Create();
        string tamperedSha = Convert.ToHexString(sha.ComputeHash(tamperedBytes));

        var tamperedBundle = extracted with
        {
            PrimaryImage = extracted.PrimaryImage with
            {
                Path = tamperedImgPath,
                Sha256 = tamperedSha,
                ByteLength = tamperedBytes.Length,
                FileIdentity = null
            }
        };

        using var nativeContext2 = TestNativeContext.Create();
        using var cleanupPlan2 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext2, tamperedBundle);
        var tamperedResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan2 },
        }, workspace);

        Assert.False(tamperedResult.Success);
        Assert.Null(tamperedResult.CleanedImage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_NativeAdversarial_MachineAuthority_RejectsMismatchedIdentity()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        // Sub-test A: Tamper RemovalMode
        {
            var cleaner = new SourceProtocolCleaner();
            var tamperedResidues = facts.ConfirmedResidues.Select(r => r with { RemovalMode = ResidueRemovalMode.ZeroFill }).ToList();
            var tamperedFacts = facts with { ConfirmedResidues = tamperedResidues };
            var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

            using var nativeContext = TestNativeContext.Create();
            using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan } }, workspace);
            Assert.False(result.Success);
            Assert.True(result.FailureCategory == CleanerFailureCategory.AuthorizedResidueNotFound || result.FailureCategory == CleanerFailureCategory.StructureChanged);
        }

        // Sub-test B: Tamper Selector
        {
            var cleaner = new SourceProtocolCleaner();
            var tamperedResidues = facts.ConfirmedResidues.Select(r => r with { Selector = "Bogus:Selector" }).ToList();
            var tamperedFacts = facts with { ConfirmedResidues = tamperedResidues };
            var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

            using var nativeContext = TestNativeContext.Create();
            using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan } }, workspace);
            Assert.False(result.Success);
            Assert.True(result.FailureCategory == CleanerFailureCategory.AuthorizedResidueNotFound || result.FailureCategory == CleanerFailureCategory.StructureChanged);
        }

        // Sub-test C: Tamper ArtifactRole
        {
            var cleaner = new SourceProtocolCleaner();
            var tamperedResidues = facts.ConfirmedResidues.Select(r => r with { ArtifactRole = MediaArtifactKind.MotionVideo }).ToList();
            var tamperedFacts = facts with { ConfirmedResidues = tamperedResidues };
            var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

            using var nativeContext = TestNativeContext.Create();
            using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan } }, workspace);
            Assert.False(result.Success);
            Assert.True(result.FailureCategory == CleanerFailureCategory.AuthorizedResidueNotFound || result.FailureCategory == CleanerFailureCategory.StructureChanged);
        }

        // Sub-test D: Tamper StructureKind
        {
            var cleaner = new SourceProtocolCleaner();
            var tamperedResidues = facts.ConfirmedResidues.Select(r => r with { StructureKind = ResidueStructureKind.IsoBmffBox }).ToList();
            var tamperedFacts = facts with { ConfirmedResidues = tamperedResidues };
            var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

            using var nativeContext = TestNativeContext.Create();
            using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan } }, workspace);
            Assert.False(result.Success);
            Assert.True(result.FailureCategory == CleanerFailureCategory.AuthorizedResidueNotFound || result.FailureCategory == CleanerFailureCategory.StructureChanged);
        }
    }

    [Fact]
    public async Task Verifier_Adversarial_NoDateTimeOriginal_TimingIsNotApplicable()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("no-timing", ".jpg");
        byte[] jpeg = SyntheticProtocolFixtures.CreateMinimalJpeg();
        await File.WriteAllBytesAsync(imgPath, jpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(jpeg));

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.NonLive,
                PrimarySha256 = imgSha,
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = jpeg.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = jpeg.Length,
                Sha256 = imgSha
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, imgPath, null);
        var timingItem = report.Items.First(i => i.Name == "Timing");
        Assert.Equal(PreservationCheckStatus.NotApplicable, timingItem.Status);
        Assert.NotEqual(PreservationCheckStatus.VerifiedPreserved, timingItem.Status);
    }

    [Fact]
    public async Task Verifier_Adversarial_ExtendedXmp_PreservedAndTamperFailsClosed()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("ext-xmp", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" xmp:CreatorTool=\"TestApp\" /></rdf:RDF></x:xmpmeta>");

        byte[] extHeader = "http://ns.adobe.com/xmp/extension/\0"u8.ToArray();
        byte[] guid = Encoding.ASCII.GetBytes("1234567890ABCDEF1234567890ABCDEF");
        byte[] extPayload = Encoding.UTF8.GetBytes("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:custom=\"http://example.com/custom/\" custom:Secret=\"ExtValue\" /></rdf:RDF></x:xmpmeta>");

        byte[] extChunk = new byte[extHeader.Length + guid.Length + 8 + extPayload.Length];
        Buffer.BlockCopy(extHeader, 0, extChunk, 0, extHeader.Length);
        Buffer.BlockCopy(guid, 0, extChunk, extHeader.Length, guid.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(extChunk.AsSpan(extHeader.Length + guid.Length, 4), (uint)extPayload.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(extChunk.AsSpan(extHeader.Length + guid.Length + 4, 4), 0);
        Buffer.BlockCopy(extPayload, 0, extChunk, extHeader.Length + guid.Length + 8, extPayload.Length);

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xE1]);
        int len2 = extChunk.Length + 2;
        ms.WriteByte((byte)(len2 >> 8)); ms.WriteByte((byte)(len2 & 0xFF));
        ms.Write(extChunk);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(imgPath, fullJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(fullJpeg));

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.NonLive,
                PrimarySha256 = imgSha,
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = fullJpeg.Length,
                Sha256 = imgSha
            }
        };

        // Case A: Untampered clean reports ExtendedXmp VerifiedPreserved
        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, imgPath, null);
        var extItem = report.Items.First(i => i.Name == "ExtendedXmp");
        Assert.Equal(PreservationCheckStatus.VerifiedPreserved, extItem.Status);

        // Case B: Tampering Extended XMP causes Failed status
        byte[] tampered = (byte[])fullJpeg.Clone();
        int customIdx = tampered.AsSpan().IndexOf("ExtValue"u8);
        Assert.True(customIdx >= 0);
        tampered[customIdx] = (byte)'X';

        string tamperedPath = workspace.AllocateFilePath("tampered-ext", ".jpg");
        await File.WriteAllBytesAsync(tamperedPath, tampered);

        var reportTampered = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
        var extTamperedItem = reportTampered.Items.First(i => i.Name == "ExtendedXmp");
        Assert.Equal(PreservationCheckStatus.Failed, extTamperedItem.Status);
        Assert.NotEqual(PreservationOutcome.Preserved, reportTampered.OverallOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_BestEffort_FailsClosed_WhenMediaPayloadCorrupted()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        var cleaner = new SourceProtocolCleaner();
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.PreservationDiff)
            {
                var files = Directory.GetFiles(workspace.RootDirectory, "stage-img.*", SearchOption.AllDirectories);
                bool foundSos = false;
                foreach (var file in files)
                {
                    if (file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] bytes = File.ReadAllBytes(file);
                        int p = 2;
                        while (p + 4 <= bytes.Length)
                        {
                            if (bytes[p] != 0xFF) break;
                            while (p < bytes.Length && bytes[p] == 0xFF) p++;
                            if (p >= bytes.Length) break;
                            byte marker = bytes[p++];
                            if (marker == 0xDA) // Top-level SOS
                            {
                                int sosHeaderLen = (bytes[p] << 8) | bytes[p + 1];
                                int scanStart = p + sosHeaderLen;
                                if (scanStart + 2 < bytes.Length)
                                {
                                    bytes[scanStart + 1] ^= 0xFF;
                                    foundSos = true;
                                    break;
                                }
                            }
                            if (marker == 0xD9) break;
                            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                            if (p + 2 > bytes.Length) break;
                            int len = (bytes[p] << 8) | bytes[p + 1];
                            if (len < 2 || p + len > bytes.Length) break;
                            p += len;
                        }
                        File.WriteAllBytes(file, bytes);
                    }
                }
                Assert.True(foundSos, "Top-level SOS marker was not found in staged image");
            }
            return Task.CompletedTask;
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
            PreservationPolicy = PreservationPolicy.BestEffort
        }, workspace);

        Assert.False(result.Success);
        Assert.NotEqual(PreservationOutcome.Preserved, result.PreservationOutcome);
        Assert.Null(result.CleanedImage);
        Assert.Null(result.CleanedVideo);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_NativeAdversarial_MachineAuthority_RejectsWrongResidueId()
    {
        string primaryPath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var facts = await inspector.InspectAsync(primaryPath);

        string tempImage = workspace.AllocateFilePath("test-adversarial-wrong-residue", ".jpg");
        File.Copy(primaryPath, tempImage, overwrite: true);
        string cleanedImage = workspace.AllocateFilePath("test-adversarial-wrong-residue-cleaned", ".jpg");

        // The cleanup plan is the ONLY destructive authority: a forged residue id
        // in the plan record cannot grant removal of the real MotionPhoto property.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = facts.ConfirmedResidues
                .Select(r => r with { Id = r.Id == "google-v2-xmp-motionphoto" ? "adversarial-fake-residue-id" : r.Id })
                .ToList()
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);
        using var attempt = cleanupPlan.BeginCleanupAttempt();
        var removedFacts = await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
            attempt, tempImage, null, null, cleanedImage, null);

        // Native must NOT have removed google-v2-xmp-motionphoto under the fake residue id
        Assert.DoesNotContain(removedFacts, f => f.ResidueId == "google-v2-xmp-motionphoto");
        Assert.DoesNotContain(removedFacts, f => f.ResidueId == "adversarial-fake-residue-id");

        // The cleaned file must still contain GCamera:MotionPhoto because authorization for it failed
        string text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(cleanedImage));
        Assert.Contains("GCamera:MotionPhoto", text);

        // Furthermore, if every residue in the plan is forged, native must reject
        // completely: no validated removable field matches, so the clean fails
        // closed and no output is produced.
        var allWrongFacts = facts with
        {
            ConfirmedResidues = facts.ConfirmedResidues
                .Select(r => r with { Id = "wrong-" + r.Id })
                .ToList()
        };

        using var allWrongContext = TestNativeContext.Create();
        using var allWrongPlan = await TestCleanerPlans.IssueAsync(allWrongContext, allWrongFacts, tempImage, null, null);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var allWrongAttempt = allWrongPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                allWrongAttempt, tempImage, null, null, workspace.AllocateFilePath("all-wrong-out", ".jpg"), null);
        });
        Assert.False(File.Exists(workspace.AllocateFilePath("all-wrong-out", ".jpg")));
    }

    [Fact]
    [Trait("P7", "R1-B")]
    public async Task Clean_Native_Xmp_CustomNamespaceSameLocalName_PreservedIntact()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-custom-ns", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-custom-ns-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:custom=\"http://example.com/custom/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" custom:MotionPhoto=\"KeepThisCustomProperty\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(fullJpeg));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = imgSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        var actions = new List<PlannedCleanupAction>
        {
            new PlannedCleanupAction
            {
                ResidueId = "google-v2-xmp-motionphoto",
                OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                ArtifactRole = MediaArtifactKind.PrimaryImage,
                StructureKind = ResidueStructureKind.XmpProperty,
                Selector = "GCamera:MotionPhoto",
                RemovalMode = ResidueRemovalMode.Delete,
                ExpectedSemantic = "MotionPhoto",
                ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                IsMandatory = true
            },
            new PlannedCleanupAction
            {
                ResidueId = "google-v2-xmp-version",
                OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                ArtifactRole = MediaArtifactKind.PrimaryImage,
                StructureKind = ResidueStructureKind.XmpProperty,
                Selector = "GCamera:MotionPhotoVersion",
                RemovalMode = ResidueRemovalMode.Delete,
                ExpectedSemantic = "MotionPhotoVersion",
                ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhotoVersion", "1"),
                IsMandatory = true
            }
        };

        var tamperedFacts = facts with
        {
            ConfirmedResidues = actions
                .Select(a => new ConfirmedProtocolResidue
                {
                    Id = a.ResidueId,
                    OwnerProtocol = a.OwnerProtocol,
                    ArtifactRole = a.ArtifactRole,
                    StructureKind = a.StructureKind,
                    Selector = a.Selector,
                    ExpectedSemantic = a.ExpectedSemantic,
                    ExpectedFingerprint = a.ExpectedFingerprint,
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = a.RemovalMode,
                    RequiredAfterExtraction = a.IsMandatory
                })
                .ToList()
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);
        using var attempt = cleanupPlan.BeginCleanupAttempt();
        var removedFacts = await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
            attempt, tempImage, null, null, cleanedImage, null);

        Assert.Contains(removedFacts, f => f.ResidueId == "google-v2-xmp-motionphoto");
        Assert.Contains(removedFacts, f => f.ResidueId == "google-v2-xmp-version");

        string cleanedText = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(cleanedImage));
        Assert.DoesNotContain("GCamera:MotionPhoto=", cleanedText);
        Assert.DoesNotContain("GCamera:MotionPhotoVersion=", cleanedText);
        Assert.Contains("KeepThisCustomProperty", cleanedText);
        Assert.Contains("custom:MotionPhoto", cleanedText);
    }

    [Fact]
    public async Task Clean_Native_RejectsForeignOwnerProtocol()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-foreign-proto", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-foreign-proto-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(fullJpeg));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = imgSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        // A plan whose residue carries a foreign OwnerProtocol must be rejected
        // by Native before any mutation; the plan is the only authority source.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.SamsungMotionPhotoJpeg, // Foreign!
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, null, null, cleanedImage, null);
        });
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Clean_Native_RejectsCoordinateSpaceMismatch()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-coord-mismatch", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-coord-mismatch-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(fullJpeg));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = imgSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        // A plan residue whose CoordinateSpace cannot authorize the structured
        // XMP property must fail closed before any mutation.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    CoordinateSpace = CoordinateSpace.OriginalSourceRange, // Mismatched!
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, null, null, cleanedImage, null);
        });
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Clean_Native_RejectsInvalidCoordinateSpace()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-invalid-coord", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-invalid-coord-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(fullJpeg));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = imgSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        // A plan residue with an out-of-range CoordinateSpace must be rejected.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    CoordinateSpace = (CoordinateSpace)999, // Invalid!
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, null, null, cleanedImage, null);
        });
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Clean_Native_RejectsDuplicateResidueId()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-dup-residue", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-dup-residue-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(fullJpeg));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = imgSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        // A plan carrying duplicate residue ids must be rejected by Native.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                },
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto", // Duplicate!
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, null, null, cleanedImage, null);
        });
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Clean_Planner_RejectsOwnerProtocolMismatch()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("apple", ".jpg");
        string movPath = workspace.AllocateFilePath("apple", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // Tamper one confirmed residue to have foreign OwnerProtocol
        var list = new List<ConfirmedProtocolResidue>();
        foreach (var r in facts.ConfirmedResidues)
        {
            list.Add(r with { OwnerProtocol = SourceProtocol.HuaweiMovingPhoto });
        }

        var tamperedFacts = facts with { ConfirmedResidues = list };
        var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.CleanupAuthorizationMissing, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Planning, result.FailureStage);
    }

    [Fact]
    public async Task Clean_Planner_PropagatesCoordinateSpace_AndRejectsTamperedCoordinateSpace()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("apple-coord", ".jpg");
        string movPath = workspace.AllocateFilePath("apple-coord", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // Verify Inspector assigns StructuredSelector to Apple residues
        Assert.NotEmpty(facts.ConfirmedResidues);
        Assert.All(facts.ConfirmedResidues, r => Assert.Equal(CoordinateSpace.StructuredSelector, r.CoordinateSpace));

        // Tamper confirmed residues to have OriginalSourceRange CoordinateSpace
        var list = new List<ConfirmedProtocolResidue>();
        foreach (var r in facts.ConfirmedResidues)
        {
            list.Add(r with { CoordinateSpace = CoordinateSpace.OriginalSourceRange });
        }

        var tamperedFacts = facts with { ConfirmedResidues = list };
        var tamperedBundle = extracted with { SourceFacts = tamperedFacts };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, tamperedBundle);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = tamperedBundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
    }

    [Fact]
    public async Task Clean_Native_RejectsEmptyOrMissingArtifactTargets()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-no-targets", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-no-targets-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = Convert.ToHexString(SHA256.HashData(fullJpeg)),
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        // The plan owns NO artifact objects: Native must fail closed before any
        // byte is read or written, even though a path is supplied.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, null, null, null);
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, null, null, cleanedImage, null);
        });
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Clean_Native_TOCTOU_RejectsStaleArtifactSnapshotBeforeNativeExecution()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-toctou-img", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-toctou-img-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        string originalSha = Convert.ToHexString(SHA256.HashData(fullJpeg));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = originalSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        // Issue the authority over the original object, then tamper the file
        // (same length, same object) before the clean executes.
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);

        byte[] tamperedJpeg = (byte[])fullJpeg.Clone();
        tamperedJpeg[^3] ^= 0x42; // flip bits in the payload
        await File.WriteAllBytesAsync(tempImage, tamperedJpeg);

        var ex = await Assert.ThrowsAsync<CleanerException>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, null, null, cleanedImage, null);
        });

        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, ex.Category);
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Clean_Native_TOCTOU_ConsumesPinnedVerifiedSnapshot_EvenWhenSourcePathIsReplaced()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-toctou-race-img", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-toctou-race-img-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        string originalSha = Convert.ToHexString(SHA256.HashData(fullJpeg));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = originalSha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        var targets = new List<PlannedArtifactTarget>
        {
            new PlannedArtifactTarget
            {
                Role = MediaArtifactKind.PrimaryImage,
                ExpectedByteLength = fullJpeg.Length,
                ExpectedSha256 = originalSha
            }
        };

        bool hookTriggered = false;
        byte[] garbageBytes = [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04];

        // Issue the authority over the original object, then register a hook that
        // replaces the source file AFTER Native has read and verified the pinned
        // in-memory snapshot.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);

        LivePhotoBox.Interop.NativeCleanService.TestCleanerSnapshotHandleConfigurator = TestNativeHarness.ConfigureCleanerSnapshotHook;
        LivePhotoBox.Interop.NativeCleanService.TestPostSnapshotHook = () =>
        {
            hookTriggered = true;
            // Overwrite source disk file with corrupted non-JPEG garbage bytes
            File.WriteAllBytes(tempImage, garbageBytes);
        };

        try
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            LivePhotoBox.Interop.NativeCleanService.TestPostSnapshotHookContext = attempt.ContextLease.Handle;
            var removed = await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, null, null, cleanedImage, null);

            Assert.True(hookTriggered, "TestPostSnapshotHook must be invoked after snapshot is read and verified.");
            Assert.Single(removed);
            Assert.Equal("google-v2-xmp-motionphoto", removed[0].ResidueId);
            Assert.True(File.Exists(cleanedImage));

            // Verify disk file remained replaced with garbage
            byte[] currentDiskBytes = await File.ReadAllBytesAsync(tempImage);
            Assert.Equal(garbageBytes, currentDiskBytes);

            // Verify output file is a valid cleaned JPEG that consumed the pinned in-memory snapshot, NOT the corrupted disk file
            byte[] outBytes = await File.ReadAllBytesAsync(cleanedImage);
            Assert.True(outBytes.Length > 4);
            Assert.Equal(0xFF, outBytes[0]);
            Assert.Equal(0xD8, outBytes[1]);
            Assert.DoesNotContain("GCamera:MotionPhoto", Encoding.UTF8.GetString(outBytes));
        }
        finally
        {
            LivePhotoBox.Interop.NativeCleanService.TestPostSnapshotHook = null;
            LivePhotoBox.Interop.NativeCleanService.TestPostSnapshotHookContext = nint.Zero;
            LivePhotoBox.Interop.NativeCleanService.TestCleanerSnapshotHandleConfigurator = null;
        }
    }

    [Fact]
    public async Task Clean_Native_RejectsMissingOrAllZeroSha256Target()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-invalid-sha-img", ".jpg");
        string cleanedImage = workspace.AllocateFilePath("test-invalid-sha-img-cleaned", ".jpg");

        byte[] standardXmp = Encoding.UTF8.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>");

        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]);
        ms.Write([0xFF, 0xE1]);
        int len1 = standardXmp.Length + 2;
        ms.WriteByte((byte)(len1 >> 8)); ms.WriteByte((byte)(len1 & 0xFF));
        ms.Write(standardXmp);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(tempImage, fullJpeg);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMotionPhotoV2,
            PrimarySha256 = Convert.ToHexString(SHA256.HashData(fullJpeg)),
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
        };

        // The plan-based authority derives content evidence (SHA-256, length)
        // from the Native capture at issue time.  A caller can never inject a
        // forged all-zero target into the chain, so the authority-derived SHA is
        // accepted verbatim and the clean succeeds.
        var tamperedFacts = facts with
        {
            ConfirmedResidues = new List<ConfirmedProtocolResidue>
            {
                new ConfirmedProtocolResidue
                {
                    Id = "google-v2-xmp-motionphoto",
                    OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                    ArtifactRole = MediaArtifactKind.PrimaryImage,
                    StructureKind = ResidueStructureKind.XmpProperty,
                    Selector = "GCamera:MotionPhoto",
                    ExpectedSemantic = "MotionPhoto",
                    ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                    CoordinateSpace = CoordinateSpace.StructuredSelector,
                    RemovalMode = ResidueRemovalMode.Delete,
                    RequiredAfterExtraction = true
                }
            }
        };

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, tamperedFacts, tempImage, null, null);
        using var attempt = cleanupPlan.BeginCleanupAttempt();
        var removedFacts = await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
            attempt, tempImage, null, null, cleanedImage, null);
        Assert.Contains(removedFacts, f => f.ResidueId == "google-v2-xmp-motionphoto");

        // The DTO entry point that accepted caller-supplied SHA targets is
        // permanently fail-closed: it carries no destructive authority.
        var dtoActions = new List<PlannedCleanupAction>
        {
            new PlannedCleanupAction
            {
                ResidueId = "google-v2-xmp-motionphoto",
                OwnerProtocol = SourceProtocol.GoogleMotionPhotoV2,
                ArtifactRole = MediaArtifactKind.PrimaryImage,
                StructureKind = ResidueStructureKind.XmpProperty,
                Selector = "GCamera:MotionPhoto",
                RemovalMode = ResidueRemovalMode.Delete,
                ExpectedSemantic = "MotionPhoto",
                ExpectedFingerprint = ComputeXmpPropertyFingerprint("http://ns.google.com/photos/1.0/camera/", "MotionPhoto", "1"),
                IsMandatory = true
            }
        };
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await LegacyDtoCleanHelper.CleanSourceProtocolAsync(
                facts, dtoActions, new List<PlannedArtifactTarget>(), tempImage, null,
                workspace.AllocateFilePath("dto-zero-sha-out", ".jpg"), null);
        });
        Assert.False(File.Exists(workspace.AllocateFilePath("dto-zero-sha-out", ".jpg")));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_PreservationEvidence_RefersToFrozenBaseline_EvenIfSourcePathIsMutated()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        // Pre-clean successfully
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);

        // Capture frozen preservation baseline from extracted bundle before mutation
        var baseline = await MetadataPreservationVerifier.CaptureBaselineAsync(extracted);

        // Adversarial: Overwrite original primary image artifact on disk with non-JPEG garbage
        await File.WriteAllBytesAsync(extracted.PrimaryImage.Path, [0xDE, 0xAD, 0xBE, 0xEF]);

        // Post-clean verification against frozen baseline must succeed and NOT re-read the corrupted disk file
        var report = await MetadataPreservationVerifier.VerifyAgainstBaselineAsync(
            baseline, cleanResult.CleanedImage.Path, null);

        Assert.Equal(PreservationOutcome.Preserved, report.OverallOutcome);
        var payloadItem = report.Items.FirstOrDefault(i => i.Name == "MediaPayload");
        Assert.NotNull(payloadItem);
        Assert.Equal(PreservationCheckStatus.VerifiedPreserved, payloadItem.Status);
    }

    [Fact]
    public async Task Clean_Native_TOCTOU_RejectsStaleVideoSnapshotBeforeNativeExecution()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-toctou-vid", ".jpg");
        string tempVideo = workspace.AllocateFilePath("test-toctou-vid", ".mov");
        string cleanedImage = workspace.AllocateFilePath("test-toctou-vid-cleaned", ".jpg");
        string cleanedVideo = workspace.AllocateFilePath("test-toctou-vid-cleaned", ".mov");

        SyntheticProtocolFixtures.CreateAppleJpeg(tempImage);
        SyntheticProtocolFixtures.CreateAppleMov(tempVideo);

        byte[] origImgBytes = await File.ReadAllBytesAsync(tempImage);
        byte[] origVidBytes = await File.ReadAllBytesAsync(tempVideo);

        string origImgSha = Convert.ToHexString(SHA256.HashData(origImgBytes));
        string origVidSha = Convert.ToHexString(SHA256.HashData(origVidBytes));

        var inspector = new SourceInspector();
        var facts = await inspector.InspectAsync(tempImage, tempVideo);

        // Issue the authority over both original objects, then tamper the video
        // (same length, same object) before the clean executes.
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, facts, tempImage, tempVideo, null);

        byte[] tamperedVid = (byte[])origVidBytes.Clone();
        tamperedVid[10] ^= 0x55;
        await File.WriteAllBytesAsync(tempVideo, tamperedVid);

        var ex = await Assert.ThrowsAsync<CleanerException>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, tempVideo, null, cleanedImage, cleanedVideo);
        });

        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, ex.Category);
        Assert.False(File.Exists(cleanedImage));
        Assert.False(File.Exists(cleanedVideo));
    }

    [Fact]
    public async Task Clean_Native_RejectsDuplicatePrimaryImageArtifactTarget()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-dup-primary", ".jpg");
        string tempVideo = workspace.AllocateFilePath("test-dup-primary", ".mov");
        string cleanedImage = workspace.AllocateFilePath("test-dup-primary-cleaned", ".jpg");
        string cleanedVideo = workspace.AllocateFilePath("test-dup-primary-cleaned", ".mov");

        SyntheticProtocolFixtures.CreateAppleJpeg(tempImage);
        SyntheticProtocolFixtures.CreateAppleMov(tempVideo);

        byte[] origImgBytes = await File.ReadAllBytesAsync(tempImage);
        byte[] origVidBytes = await File.ReadAllBytesAsync(tempVideo);

        string origImgSha = Convert.ToHexString(SHA256.HashData(origImgBytes));
        string origVidSha = Convert.ToHexString(SHA256.HashData(origVidBytes));

        var inspector = new SourceInspector();
        var facts = await inspector.InspectAsync(tempImage, tempVideo);

        // A plan carrying duplicate PrimaryImage ownership records must be
        // rejected by Native before any mutation.
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueWithArtifactsAsync(
            nativeContext, facts,
            new List<(int Role, string Path)>
            {
                ((int)MediaArtifactKind.PrimaryImage, tempImage),
                ((int)MediaArtifactKind.PrimaryImage, tempImage) // Duplicate!
            });

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, tempVideo, null, cleanedImage, cleanedVideo);
        });

        Assert.Contains("Duplicate PrimaryImage", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(cleanedImage));
    }

    [Fact]
    public async Task Clean_Native_RejectsDuplicateMotionVideoArtifactTarget()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-dup-video", ".jpg");
        string tempVideo = workspace.AllocateFilePath("test-dup-video", ".mov");
        string cleanedImage = workspace.AllocateFilePath("test-dup-video-cleaned", ".jpg");
        string cleanedVideo = workspace.AllocateFilePath("test-dup-video-cleaned", ".mov");

        SyntheticProtocolFixtures.CreateAppleJpeg(tempImage);
        SyntheticProtocolFixtures.CreateAppleMov(tempVideo);

        byte[] origImgBytes = await File.ReadAllBytesAsync(tempImage);
        byte[] origVidBytes = await File.ReadAllBytesAsync(tempVideo);

        string origImgSha = Convert.ToHexString(SHA256.HashData(origImgBytes));
        string origVidSha = Convert.ToHexString(SHA256.HashData(origVidBytes));

        var inspector = new SourceInspector();
        var facts = await inspector.InspectAsync(tempImage, tempVideo);

        // A plan carrying duplicate MotionVideo ownership records must be
        // rejected by Native before any mutation.
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueWithArtifactsAsync(
            nativeContext, facts,
            new List<(int Role, string Path)>
            {
                ((int)MediaArtifactKind.PrimaryImage, tempImage),
                ((int)MediaArtifactKind.MotionVideo, tempVideo),
                ((int)MediaArtifactKind.MotionVideo, tempVideo) // Duplicate!
            });

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, tempVideo, null, cleanedImage, cleanedVideo);
        });

        Assert.Contains("Duplicate MotionVideo", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(cleanedVideo));
    }

    [Fact]
    public async Task Clean_Native_RejectsUnsupportedArtifactTargetRole()
    {
        using var workspace = new TestFixtureWorkspace();
        string tempImage = workspace.AllocateFilePath("test-unsupported-role", ".jpg");
        string tempVideo = workspace.AllocateFilePath("test-unsupported-role", ".mov");
        string cleanedImage = workspace.AllocateFilePath("test-unsupported-role-cleaned", ".jpg");
        string cleanedVideo = workspace.AllocateFilePath("test-unsupported-role-cleaned", ".mov");

        SyntheticProtocolFixtures.CreateAppleJpeg(tempImage);
        SyntheticProtocolFixtures.CreateAppleMov(tempVideo);

        byte[] origImgBytes = await File.ReadAllBytesAsync(tempImage);
        byte[] origVidBytes = await File.ReadAllBytesAsync(tempVideo);

        string origImgSha = Convert.ToHexString(SHA256.HashData(origImgBytes));
        string origVidSha = Convert.ToHexString(SHA256.HashData(origVidBytes));

        var inspector = new SourceInspector();
        var facts = await inspector.InspectAsync(tempImage, tempVideo);

        // The plan only owns a PrimaryImage and a non-cleaner (GainMap) role
        // record.  A motion-video input supplied without plan ownership must be
        // rejected before any mutation: authority comes from the plan, never
        // from the caller's path list.
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueWithArtifactsAsync(
            nativeContext, facts,
            new List<(int Role, string Path)>
            {
                ((int)MediaArtifactKind.PrimaryImage, tempImage),
                ((int)MediaArtifactKind.GainMap, tempVideo) // Not a cleaner-owned role
            });

        var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            using var attempt = cleanupPlan.BeginCleanupAttempt();
            await LivePhotoBox.Interop.NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, tempImage, tempVideo, null, cleanedImage, cleanedVideo);
        });

        Assert.Contains("ObjectIdentity", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(cleanedImage));
        Assert.False(File.Exists(cleanedVideo));
    }

    [Fact]
    public async Task Clean_Orchestrator_TOCTOU_FailsWhenArtifactChangedBetweenExtractionAndCleaning()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("apple", ".jpg");
        string movPath = workspace.AllocateFilePath("apple", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imgPath);
        SyntheticProtocolFixtures.CreateAppleMov(movPath);

        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // Adversarial TOCTOU tampering: modify extracted primary image on disk between extraction and cleaning!
        byte[] imgBytes = await File.ReadAllBytesAsync(extracted.PrimaryImage.Path);
        imgBytes[20] ^= 0x77;
        await File.WriteAllBytesAsync(extracted.PrimaryImage.Path, imgBytes);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ArtifactChangedSinceExtraction, result.FailureCategory);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_HeicGainMapAssociationTamperFailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        var snapshot = PreservationTestHelpers.ExtractHeicAuxRelationSnapshot(rawBytes);
        Assert.NotNull(snapshot);
        Assert.Equal((uint)49, snapshot.PrimaryItemId);
        Assert.Equal((uint)55, snapshot.AuxiliaryItemId);
        Assert.Equal((uint)55, snapshot.FromItemId);
        Assert.Equal((uint)49, snapshot.ToItemId);

        using var sha = SHA256.Create();
        string origSha = Convert.ToHexString(sha.ComputeHash(rawBytes));

        string copyPath = workspace.AllocateFilePath("samsung-untampered", ".heic");
        await File.WriteAllBytesAsync(copyPath, rawBytes);

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.SamsungMotionPhotoHeic,
                PrimarySha256 = origSha,
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = rawBytes.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = copyPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = rawBytes.Length,
                Sha256 = origSha
            }
        };

        // Untampered must pass
        var untamperedReport = await MetadataPreservationVerifier.VerifyAsync(bundle, copyPath, null);
        var hdrUntampered = untamperedReport.Items.First(i => i.Name == "Hdr");
        Assert.Equal(PreservationCheckStatus.VerifiedPreserved, hdrUntampered.Status);

        // Now tamper the auxl reference in iref while keeping the item 55 payload bytes 100% identical
        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        int auxlPos = -1;
        for (int i = 0; i <= tamperedBytes.Length - 14; i++)
        {
            if (tamperedBytes[i + 4] == 'a' && tamperedBytes[i + 5] == 'u' && tamperedBytes[i + 6] == 'x' && tamperedBytes[i + 7] == 'l')
            {
                auxlPos = i;
                break;
            }
        }
        Assert.True(auxlPos >= 0);

        // In三星.heic, auxl box has ver 0: from_id at auxlPos+8 (55), to_id at auxlPos+12 (49).
        // Tamper to_id from 49 to 50:
        tamperedBytes[auxlPos + 13] = 50;

        string tamperedPath = workspace.AllocateFilePath("samsung-tampered-auxl", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        // A supported XMP GainMap semantic is present, so rewriting its
        // associated HEIC auxiliary relationship must fail closed.
        var tamperedReport = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
        var hdrTampered = tamperedReport.Items.First(i => i.Name == "Hdr");
        Assert.Equal(PreservationCheckStatus.Failed, hdrTampered.Status);
        Assert.NotEqual(PreservationOutcome.Preserved, tamperedReport.OverallOutcome);
    }

    [Fact]
    public async Task Verifier_Adversarial_GainMapSubstringOnly_IsNotVerifiedPreserved()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("substring-gainmap", ".jpg");

        // JPEG containing plain text "GainMap" and "hdrgm" in dummy scan / comment bytes,
        // but without any structured XMP properties or HEIC auxl box.
        byte[] plainGainMapBytes = "GainMap and hdrgm plain text without structured metadata"u8.ToArray();
        using var ms = new MemoryStream();
        ms.Write([0xFF, 0xD8]); // SOI
        ms.Write([0xFF, 0xFE]); // COM marker
        int comLen = plainGainMapBytes.Length + 2;
        ms.WriteByte((byte)(comLen >> 8)); ms.WriteByte((byte)(comLen & 0xFF));
        ms.Write(plainGainMapBytes);
        ms.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9]);
        byte[] fullJpeg = ms.ToArray();
        await File.WriteAllBytesAsync(imgPath, fullJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(fullJpeg));

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.NonLive,
                PrimarySha256 = imgSha,
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = fullJpeg.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = fullJpeg.Length,
                Sha256 = imgSha
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, imgPath, null);
        var hdrItem = report.Items.First(i => i.Name == "Hdr");

        // Must NOT grant VerifiedPreserved based on substring alone
        Assert.NotEqual(PreservationCheckStatus.VerifiedPreserved, hdrItem.Status);
        Assert.Equal(PreservationCheckStatus.NotApplicable, hdrItem.Status);
    }

    [Fact]
    public async Task Verifier_DetachedGainMap_ReportsSemanticallyPreserved_NotVerifiedPreserved()
    {
        using var workspace = new TestFixtureWorkspace();
        string imgPath = workspace.AllocateFilePath("test-primary", ".jpg");
        string gmPath = workspace.AllocateFilePath("test-gainmap", ".jpg");

        byte[] plainJpeg = [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F, 0xFF, 0x00, 0x00, 0xFF, 0xD9];
        await File.WriteAllBytesAsync(imgPath, plainJpeg);
        await File.WriteAllBytesAsync(gmPath, plainJpeg);

        using var sha = SHA256.Create();
        string imgSha = Convert.ToHexString(sha.ComputeHash(plainJpeg));

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.NonLive,
                PrimarySha256 = imgSha,
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = plainJpeg.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = imgPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = plainJpeg.Length,
                Sha256 = imgSha
            },
            GainMap = new MediaArtifact
            {
                Path = gmPath,
                Kind = MediaArtifactKind.GainMap,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = plainJpeg.Length,
                Sha256 = imgSha
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, imgPath, null);
        var hdrItem = report.Items.First(i => i.Name == "Hdr");

        // Detached GainMap must report SemanticallyPreserved, NOT VerifiedPreserved
        Assert.Equal(PreservationCheckStatus.SemanticallyPreserved, hdrItem.Status);
        Assert.NotEqual(PreservationCheckStatus.VerifiedPreserved, hdrItem.Status);
        Assert.Contains("detached artifact", hdrItem.Details);

        var gmItem = report.Items.First(i => i.Name == "GainMap");
        Assert.Equal(PreservationCheckStatus.SemanticallyPreserved, gmItem.Status);
        Assert.NotEqual(PreservationCheckStatus.VerifiedPreserved, gmItem.Status);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_HeifAuthoritativeBoxParsing_IgnoresPayloadNoiseInMdat()
    {
        string samplePath = ResolveSample("三星.heic");
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        var baselineSnapshot = PreservationTestHelpers.ExtractHeicAuxRelationSnapshot(rawBytes);
        Assert.NotNull(baselineSnapshot);

        // Find the mdat box in rawBytes and append fake "auxl", "pitm", "iloc", "iref" strings inside mdat
        byte[] noisyBytes = (byte[])rawBytes.Clone();
        int mdatPos = -1;
        for (int i = 0; i <= noisyBytes.Length - 8; i++)
        {
            if (noisyBytes[i + 4] == 'm' && noisyBytes[i + 5] == 'd' && noisyBytes[i + 6] == 'a' && noisyBytes[i + 7] == 't')
            {
                mdatPos = i;
                break;
            }
        }
        Assert.True(mdatPos >= 0);

        // Inject fake box signatures into mdat payload area (offset mdatPos + 100)
        byte[] fakeBoxes = "....auxl....pitm....iloc....iref"u8.ToArray();
        Buffer.BlockCopy(fakeBoxes, 0, noisyBytes, mdatPos + 100, fakeBoxes.Length);

        // Authoritative parsing must ignore payload noise and return exact same baseline items
        var noisySnapshot = PreservationTestHelpers.ExtractHeicAuxRelationSnapshot(noisyBytes);
        Assert.NotNull(noisySnapshot);
        Assert.Equal(baselineSnapshot.PrimaryItemId, noisySnapshot.PrimaryItemId);
        Assert.Equal(baselineSnapshot.AuxiliaryItemId, noisySnapshot.AuxiliaryItemId);
        Assert.Equal(baselineSnapshot.FromItemId, noisySnapshot.FromItemId);
        Assert.Equal(baselineSnapshot.ToItemId, noisySnapshot.ToItemId);
        Assert.Equal(PreservationTestHelpers.ExtractHeicPrimaryItemId(rawBytes), PreservationTestHelpers.ExtractHeicPrimaryItemId(noisyBytes));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_HeifAuthoritativeBoxParsing_RejectsShadowIref()
    {
        string samplePath = ResolveSample("三星.heic");
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        // Find meta box and iref box
        int metaPos = -1;
        int irefPos = -1;
        for (int i = 0; i <= rawBytes.Length - 8; i++)
        {
            if (rawBytes[i + 4] == 'm' && rawBytes[i + 5] == 'e' && rawBytes[i + 6] == 't' && rawBytes[i + 7] == 'a')
                metaPos = i;
            if (rawBytes[i + 4] == 'i' && rawBytes[i + 5] == 'r' && rawBytes[i + 6] == 'e' && rawBytes[i + 7] == 'f')
                irefPos = i;
        }
        Assert.True(metaPos >= 0 && irefPos >= 0);

        uint irefSize = BinaryPrimitives.ReadUInt32BigEndian(rawBytes.AsSpan(irefPos, 4));

        // Duplicate iref box inside meta: expand meta by irefSize and insert duplicate iref
        byte[] tamperedBytes = new byte[rawBytes.Length + irefSize];
        int irefEnd = irefPos + (int)irefSize;
        Buffer.BlockCopy(rawBytes, 0, tamperedBytes, 0, irefEnd);
        Buffer.BlockCopy(rawBytes, irefPos, tamperedBytes, irefEnd, (int)irefSize);
        Buffer.BlockCopy(rawBytes, irefEnd, tamperedBytes, irefEnd + (int)irefSize, rawBytes.Length - irefEnd);

        uint metaSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4));
        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4), metaSize + irefSize);

        // Authoritative parser must reject shadow/duplicate iref box and fail closed
        var snapshot = PreservationTestHelpers.ExtractHeicAuxRelationSnapshot(tamperedBytes);
        Assert.Null(snapshot);
    }

    private static string ComputeXmpPropertyFingerprint(string uri, string localName, string value)
    {
        string canonical = $"{uri}:{localName}={value}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(hash[..16]).ToLowerInvariant();
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_FakeExifSignatureInNonAuthoritativeArea_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        // Verify that original Exif can be located authoritatively
        Assert.True(NativeHeifBoxParser.TryLocateExifItem(rawBytes, out long origExifOffset, out long origExifLength, out _));
        byte[]? origTiff = PreservationTestHelpers.ExtractTiff(rawBytes, samplePath);
        Assert.NotNull(origTiff);

        // Tamper the authoritative Exif item by zeroing its payload
        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        Array.Clear(tamperedBytes, (int)origExifOffset, (int)origExifLength);

        // Append a fake Exif signature and valid TIFF header in a non-authoritative dummy trailer
        byte[] fakeExifBlock = [
            0x00, 0x00, 0x00, 0x20, // size 32
            (byte)'f', (byte)'r', (byte)'e', (byte)'e', // free box
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00, // Exif\0\0
            0x49, 0x49, 0x2A, 0x00, // TIFF magic II*\0
            0x08, 0x00, 0x00, 0x00, // IFD0 offset
            0x00, 0x00, // 0 tags
            0x00, 0x00, 0x00, 0x00, // next IFD
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        ];
        byte[] adversarialBytes = [.. tamperedBytes, .. fakeExifBlock];

        string copyPath = workspace.AllocateFilePath("samsung-untampered", ".heic");
        await File.WriteAllBytesAsync(copyPath, rawBytes);
        string tamperedPath = workspace.AllocateFilePath("samsung-fake-exif-trailer", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, adversarialBytes);

        // 1. Direct extraction must NOT find the fake Exif in the trailer
        byte[]? extractedTiff = PreservationTestHelpers.ExtractTiff(adversarialBytes, tamperedPath);
        Assert.Null(extractedTiff);

        // 2. Full Verifier must fail closed and NOT report VerifiedPreserved for Exif
        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.SamsungMotionPhotoHeic,
                PrimarySha256 = Convert.ToHexString(SHA256.HashData(rawBytes)),
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = rawBytes.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = copyPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = rawBytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(rawBytes))
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
        var exifItem = report.Items.First(i => i.Name == "Exif");
        Assert.Equal(PreservationCheckStatus.Failed, exifItem.Status);
        Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_FakeColrInNonAuthoritativeArea_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        byte[]? baselineIcc = PreservationTestHelpers.ExtractIcc(rawBytes, samplePath);

        // Overwrite any 'colr' fourcc in rawBytes inside ipco to 'xxxx'
        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        for (int i = 0; i <= tamperedBytes.Length - 4; i++)
        {
            if (tamperedBytes[i] == 'c' && tamperedBytes[i + 1] == 'o' && tamperedBytes[i + 2] == 'l' && tamperedBytes[i + 3] == 'r')
            {
                tamperedBytes[i] = (byte)'x';
                tamperedBytes[i + 1] = (byte)'x';
                tamperedBytes[i + 2] = (byte)'x';
                tamperedBytes[i + 3] = (byte)'x';
            }
        }

        // Now append a fake 'colr' box at the end of the file in trailer
        byte[] fakeColrBox = [
            0x00, 0x00, 0x00, 0x14, // length 20
            (byte)'c', (byte)'o', (byte)'l', (byte)'r',
            (byte)'n', (byte)'c', (byte)'l', (byte)'x',
            0x00, 0x01, 0x00, 0x01, 0x00, 0x01, (byte)0x80, 0x00
        ];
        byte[] adversarialBytes = [.. tamperedBytes, .. fakeColrBox];

        string tamperedPath = workspace.AllocateFilePath("samsung-fake-colr-trailer", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, adversarialBytes);

        // 1. Direct extraction must NOT find the fake colr box in trailer
        byte[]? extractedIcc = PreservationTestHelpers.ExtractIcc(adversarialBytes, tamperedPath);
        Assert.Null(extractedIcc);

        // 2. If baseline had ICC, Verifier must fail closed
        if (baselineIcc != null)
        {
            string copyPath = workspace.AllocateFilePath("samsung-untampered", ".heic");
            await File.WriteAllBytesAsync(copyPath, rawBytes);

            var bundle = new ExtractedMediaBundle
            {
                SourceFacts = new SourceMediaFacts
                {
                    Protocol = SourceProtocol.SamsungMotionPhotoHeic,
                    PrimarySha256 = Convert.ToHexString(SHA256.HashData(rawBytes)),
                    PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = rawBytes.Length, IsPresent = true }
                },
                PrimaryImage = new MediaArtifact
                {
                    Path = copyPath,
                    Kind = MediaArtifactKind.PrimaryImage,
                    MimeType = "image/heic",
                    ImageContainer = ImageContainer.Heic,
                    ByteLength = rawBytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(rawBytes))
                }
            };

            var report = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
            var iccItem = report.Items.First(i => i.Name == "Icc");
            Assert.Equal(PreservationCheckStatus.Failed, iccItem.Status);
            Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_FakeXmpInNonAuthoritativeArea_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        // Append a fake XMP document inside an unindexed trailer/free box
        string fakeXml = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description nonTargetTag=\"adversarialValue\"/></rdf:RDF></x:xmpmeta>";
        byte[] fakeXmlBytes = Encoding.UTF8.GetBytes(fakeXml);

        byte[] fakeBox = new byte[8 + fakeXmlBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(fakeBox.AsSpan(0, 4), (uint)fakeBox.Length);
        "free"u8.CopyTo(fakeBox.AsSpan(4, 4));
        Buffer.BlockCopy(fakeXmlBytes, 0, fakeBox, 8, fakeXmlBytes.Length);

        byte[] adversarialBytes = [.. rawBytes, .. fakeBox];
        string tamperedPath = workspace.AllocateFilePath("samsung-fake-xmp-trailer", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, adversarialBytes);

        // 1. Authoritative HEIC XMP extraction must NOT read the fake XMP from the non-authoritative box
        string extractedXmp = PreservationTestHelpers.ExtractXmp(adversarialBytes, tamperedPath);
        Assert.DoesNotContain("adversarialValue", extractedXmp);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_DuplicateAuxRelation_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        // In三星.heic, auxl box has ver 0: from_id at auxlPos+8 (55), refCount at auxlPos+10 (1), to_id at auxlPos+12 (49).
        int auxlPos = -1;
        for (int i = 0; i <= rawBytes.Length - 14; i++)
        {
            if (rawBytes[i + 4] == 'a' && rawBytes[i + 5] == 'u' && rawBytes[i + 6] == 'x' && rawBytes[i + 7] == 'l')
            {
                auxlPos = i;
                break;
            }
        }
        Assert.True(auxlPos >= 0);

        uint auxlSize = BinaryPrimitives.ReadUInt32BigEndian(rawBytes.AsSpan(auxlPos, 4));
        // Modify to have duplicate entry: change refCount to 2 and expand box by 2 bytes with duplicate to_id=49
        byte[] tamperedBytes = new byte[rawBytes.Length + 2];
        int insertPos = auxlPos + 14; // right after to_id
        Buffer.BlockCopy(rawBytes, 0, tamperedBytes, 0, insertPos);
        tamperedBytes[insertPos] = 0; // to_id duplicate (49)
        tamperedBytes[insertPos + 1] = 49;
        Buffer.BlockCopy(rawBytes, insertPos, tamperedBytes, insertPos + 2, rawBytes.Length - insertPos);

        // Update auxl box size (+2) and ref_count (=2)
        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(auxlPos, 4), auxlSize + 2);
        BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(auxlPos + 10, 2), 2);

        // Update parent iref and meta box sizes (+2)
        int metaPos = -1;
        int irefPos = -1;
        for (int i = 0; i <= rawBytes.Length - 8; i++)
        {
            if (rawBytes[i + 4] == 'm' && rawBytes[i + 5] == 'e' && rawBytes[i + 6] == 't' && rawBytes[i + 7] == 'a') metaPos = i;
            if (rawBytes[i + 4] == 'i' && rawBytes[i + 5] == 'r' && rawBytes[i + 6] == 'e' && rawBytes[i + 7] == 'f') irefPos = i;
        }
        Assert.True(metaPos >= 0 && irefPos >= 0);
        uint metaSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4));
        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4), metaSize + 2);
        uint irefSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(irefPos, 4));
        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(irefPos, 4), irefSize + 2);

        // 1. Direct snapshot extraction must reject duplicate relation and fail closed
        var snapshot = PreservationTestHelpers.ExtractHeicAuxRelationSnapshot(tamperedBytes);
        Assert.Null(snapshot);

        // 2. Verifier must report Failed for HDR preservation
        string copyPath = workspace.AllocateFilePath("samsung-untampered", ".heic");
        await File.WriteAllBytesAsync(copyPath, rawBytes);
        string tamperedPath = workspace.AllocateFilePath("samsung-dup-auxl", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.SamsungMotionPhotoHeic,
                PrimarySha256 = Convert.ToHexString(SHA256.HashData(rawBytes)),
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = rawBytes.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = copyPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = rawBytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(rawBytes))
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
        var hdrItem = report.Items.First(i => i.Name == "Hdr");
        Assert.Equal(PreservationCheckStatus.Failed, hdrItem.Status);
        Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_ConflictingAuxRelation_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        int auxlPos = -1;
        for (int i = 0; i <= rawBytes.Length - 14; i++)
        {
            if (rawBytes[i + 4] == 'a' && rawBytes[i + 5] == 'u' && rawBytes[i + 6] == 'x' && rawBytes[i + 7] == 'l')
            {
                auxlPos = i;
                break;
            }
        }
        Assert.True(auxlPos >= 0);

        uint auxlSize = BinaryPrimitives.ReadUInt32BigEndian(rawBytes.AsSpan(auxlPos, 4));
        // Add a conflicting to_id=99 (pointing to another auxiliary image item)
        byte[] tamperedBytes = new byte[rawBytes.Length + 2];
        int insertPos = auxlPos + 14;
        Buffer.BlockCopy(rawBytes, 0, tamperedBytes, 0, insertPos);
        tamperedBytes[insertPos] = 0;
        tamperedBytes[insertPos + 1] = 99; // conflicting item ID
        Buffer.BlockCopy(rawBytes, insertPos, tamperedBytes, insertPos + 2, rawBytes.Length - insertPos);

        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(auxlPos, 4), auxlSize + 2);
        BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(auxlPos + 10, 2), 2);

        int metaPos = -1;
        int irefPos = -1;
        for (int i = 0; i <= rawBytes.Length - 8; i++)
        {
            if (rawBytes[i + 4] == 'm' && rawBytes[i + 5] == 'e' && rawBytes[i + 6] == 't' && rawBytes[i + 7] == 'a') metaPos = i;
            if (rawBytes[i + 4] == 'i' && rawBytes[i + 5] == 'r' && rawBytes[i + 6] == 'e' && rawBytes[i + 7] == 'f') irefPos = i;
        }
        Assert.True(metaPos >= 0 && irefPos >= 0);
        uint metaSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4));
        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4), metaSize + 2);
        uint irefSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(irefPos, 4));
        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(irefPos, 4), irefSize + 2);

        // 1. Direct snapshot extraction must fail closed on multiple conflicting relations
        var snapshot = PreservationTestHelpers.ExtractHeicAuxRelationSnapshot(tamperedBytes);
        Assert.Null(snapshot);

        // 2. Full Verifier must fail closed
        string copyPath = workspace.AllocateFilePath("samsung-untampered", ".heic");
        await File.WriteAllBytesAsync(copyPath, rawBytes);
        string tamperedPath = workspace.AllocateFilePath("samsung-conflicting-auxl", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.SamsungMotionPhotoHeic,
                PrimarySha256 = Convert.ToHexString(SHA256.HashData(rawBytes)),
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = rawBytes.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = copyPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = rawBytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(rawBytes))
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
        var hdrItem = report.Items.First(i => i.Name == "Hdr");
        Assert.Equal(PreservationCheckStatus.Failed, hdrItem.Status);
        Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_AmbiguousAuxOwner_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        int auxlPos = -1;
        for (int i = 0; i <= rawBytes.Length - 14; i++)
        {
            if (rawBytes[i + 4] == 'a' && rawBytes[i + 5] == 'u' && rawBytes[i + 6] == 'x' && rawBytes[i + 7] == 'l')
            {
                auxlPos = i;
                break;
            }
        }
        Assert.True(auxlPos >= 0);

        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        // Set from_id = 49 and to_id = 49 (self-referencing owner: ambiguous)
        BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(auxlPos + 8, 2), 49);
        BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(auxlPos + 12, 2), 49);

        // 1. Direct snapshot extraction must fail closed on self-referencing owner
        var snapshot = PreservationTestHelpers.ExtractHeicAuxRelationSnapshot(tamperedBytes);
        Assert.Null(snapshot);

        // 2. Full Verifier must fail closed
        string copyPath = workspace.AllocateFilePath("samsung-untampered", ".heic");
        await File.WriteAllBytesAsync(copyPath, rawBytes);
        string tamperedPath = workspace.AllocateFilePath("samsung-ambiguous-owner", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.SamsungMotionPhotoHeic,
                PrimarySha256 = Convert.ToHexString(SHA256.HashData(rawBytes)),
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = rawBytes.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = copyPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = rawBytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(rawBytes))
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
        var hdrItem = report.Items.First(i => i.Name == "Hdr");
        Assert.Equal(PreservationCheckStatus.Failed, hdrItem.Status);
        Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Verifier_Adversarial_MultiExtentPayload_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new TestFixtureWorkspace();
        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);

        uint? primaryIdOpt = PreservationTestHelpers.ExtractHeicPrimaryItemId(rawBytes);
        Assert.NotNull(primaryIdOpt);
        uint primaryId = primaryIdOpt.Value;

        // Baseline untampered extract must succeed
        byte[]? origPayload = PreservationTestHelpers.ExtractHeicItemPayload(rawBytes, primaryId);
        Assert.NotNull(origPayload);

        // Tamper iloc to report extent_count = 2 for primaryId
        int ilocPos = -1;
        for (int i = 0; i <= rawBytes.Length - 16; i++)
        {
            if (rawBytes[i + 4] == 'i' && rawBytes[i + 5] == 'l' && rawBytes[i + 6] == 'o' && rawBytes[i + 7] == 'c')
            {
                ilocPos = i;
                break;
            }
        }
        Assert.True(ilocPos >= 0);

        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        int p = ilocPos + 8;
        byte ver = tamperedBytes[p++];
        p += 3; // flags
        int offsetSize = (tamperedBytes[p] >> 4) & 0x0F;
        int lengthSize = tamperedBytes[p] & 0x0F;
        int baseOffsetSize = (tamperedBytes[p + 1] >> 4) & 0x0F;
        int indexSize = (ver == 1 || ver == 2) ? (tamperedBytes[p + 1] & 0x0F) : 0;
        p += 2;
        uint itemCount = ver < 2 ? BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(p, 2)) : BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(p, 4));
        p += (ver < 2 ? 2 : 4);

        for (uint it = 0; it < itemCount; it++)
        {
            uint itemId = ver < 2 ? BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(p, 2)) : BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(p, 4));
            p += (ver < 2 ? 2 : 4);
            if (ver == 1 || ver == 2) p += 2; // construction_method
            p += 2; // data_ref_index
            p += baseOffsetSize;

            if (itemId == primaryId)
            {
                // Tamper extent_count from 1 to 2
                BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(p, 2), 2);
                break;
            }
            ushort extentCount = BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(p, 2));
            p += 2;
            for (ushort e = 0; e < extentCount; e++)
            {
                if ((ver == 1 || ver == 2) && indexSize > 0) p += indexSize;
                p += offsetSize + lengthSize;
            }
        }

        // 1. ExtractHeicItemPayload must return null on multi-extent item
        byte[]? multiExtentPayload = PreservationTestHelpers.ExtractHeicItemPayload(tamperedBytes, primaryId);
        Assert.Null(multiExtentPayload);

        // 2. ExtractHeicPrimaryItemSha256 must return null (not falling back to partial first extent or mdat)
        string? multiExtentSha = PreservationTestHelpers.ExtractHeicPrimaryItemSha256(tamperedBytes);
        Assert.Null(multiExtentSha);

        // 3. Full Verifier must fail closed and report Failed for MediaPayload
        string copyPath = workspace.AllocateFilePath("samsung-untampered", ".heic");
        await File.WriteAllBytesAsync(copyPath, rawBytes);
        string tamperedPath = workspace.AllocateFilePath("samsung-multi-extent", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.SamsungMotionPhotoHeic,
                PrimarySha256 = Convert.ToHexString(SHA256.HashData(rawBytes)),
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = rawBytes.Length, IsPresent = true }
            },
            PrimaryImage = new MediaArtifact
            {
                Path = copyPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = rawBytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(rawBytes))
            }
        };

        var report = await MetadataPreservationVerifier.VerifyAsync(bundle, tamperedPath, null);
        var mediaItem = report.Items.First(i => i.Name == "MediaPayload");
        Assert.Equal(PreservationCheckStatus.Failed, mediaItem.Status);
        Assert.NotEqual(PreservationOutcome.Preserved, report.OverallOutcome);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Cleaner_TargetedPostClean_ExternalStagedReplacementDeniedByObjectLease_CommitsVerifiedCleanOutput()
    {
        string imgPath = ResolveSample("苹果双文件.HEIC");
        string movPath = ResolveSample("苹果双文件.MOV");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var bundle = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // P3 retains exact staged-object handles (no WRITE sharing) before
        // preservation/validation/post-clean inspection.  The probe suite
        // proved (D11/D12) that while a staged FILE handle is open, even a
        // raw MoveFileW of the whole staging directory fails with
        // ERROR_ACCESS_DENIED, and every pathname-level creation/rename
        // inside the leased directory is denied.  The old "replace the staged
        // pathname with a residue-bearing foreign B" scenario is therefore
        // IMPOSSIBLE during validation by real Windows semantics — the
        // failure mode was designed out.  This test proves the lease is real
        // (not a paper assumption): the takeover attempt fails and the
        // transaction commits the verified clean object.
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, facts, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null);

        var faultyCleaner = new SourceProtocolCleaner();
        faultyCleaner.FaultInjectionHook = (stage, location) =>
        {
            if (stage == CleanerFailureStage.PostCleanInspection && location == "BeforeInspect")
            {
                // External actor attempts a directory-level takeover of the
                // staging directory.  The retained handles deny it; the
                // attempt surfaces as a sharing violation and is swallowed
                // (the actor observes the failure).  The transaction must be
                // unaffected and must commit the verified clean object.
                try
                {
                    ReplaceStagedOutputsWithForeignSourceObjects(workspace, bundle);
                    throw new InvalidOperationException("P3 object lease unexpectedly allowed a foreign takeover of the staging directory during validation.");
                }
                catch (IOException)
                {
                    // Expected: the lease denies the takeover.
                }
            }
            return Task.CompletedTask;
        };

        var result = await faultyCleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = bundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.True(result.Success);
        Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
        // The verified clean object was published and the staging directory
        // was cleaned up; no foreign B ever entered the transaction.
        Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*"));
        Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Cleaner_TargetedPostClean_MotionVideoStagedReplacementDeniedByObjectLease_CommitsVerifiedCleanOutput()
    {
        string imgPath = ResolveSample("苹果双文件.HEIC");
        string movPath = ResolveSample("苹果双文件.MOV");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var bundle = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        // Same lease-proof as the image test, now for the dual-file bundle:
        // both the image and the motion-video staged objects are retained
        // with exact handles; an external takeover of either staged pathname
        // (or of the whole staging directory) is denied by real Windows
        // semantics during validation.  The transaction must commit the
        // verified clean outputs for both artifacts.
        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueAsync(nativeContext, facts, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null);

        var faultyCleaner = new SourceProtocolCleaner();
        faultyCleaner.FaultInjectionHook = (stage, location) =>
        {
            if (stage == CleanerFailureStage.PostCleanInspection && location == "BeforeInspect")
            {
                try
                {
                    ReplaceStagedOutputsWithForeignSourceObjects(workspace, bundle);
                    throw new InvalidOperationException("P3 object lease unexpectedly allowed a foreign takeover of the staging directory during validation.");
                }
                catch (IOException)
                {
                    // Expected: the lease denies the takeover.
                }
            }
            return Task.CompletedTask;
        };

        var result = await faultyCleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = bundle with { CleanupPlan = cleanupPlan },
        }, workspace);

        Assert.True(result.Success);
        Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
        Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*"));
        Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-vid*"));
        Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
    }
    [Fact]
    public async Task Preservation_Adversarial_GainMapWorkingArtifactTampered_FailsWithDegradedToSdr()
    {
        // Blocker 05: GainMap working artifact TOCTOU identity closure.
        // VerifyAgainstBaselineAsync must re-verify the GainMap SHA at preservation time.
        // If the file has been replaced after Step 2 (Preflight), it must fail closed.

        using var workspace = new TestFixtureWorkspace();

        // Create a minimal JPEG that the verifier can observe
        string imagePath = workspace.AllocateFilePath("test-gainmap-toctou", ".jpg");
        SyntheticProtocolFixtures.CreateGoogleV1Jpeg(imagePath);
        string imageSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(imagePath)));

        // Create the GainMap working artifact
        string gainMapPath = workspace.AllocateFilePath("gainmap-working", ".jpg");
        byte[] realGainMapBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01,
                                    0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9]; // minimal valid JPEG stub
        await File.WriteAllBytesAsync(gainMapPath, realGainMapBytes);
        string realGainMapSha = Convert.ToHexString(SHA256.HashData(realGainMapBytes));

        var imageArtifact = new MediaArtifact
        {
            Path = imagePath,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "image/jpeg",
            ImageContainer = ImageContainer.Jpeg,
            ByteLength = new FileInfo(imagePath).Length,
            Sha256 = imageSha
        };
        var gainMapArtifact = new MediaArtifact
        {
            Path = gainMapPath,
            Kind = MediaArtifactKind.GainMap,
            MimeType = "image/jpeg",
            ByteLength = realGainMapBytes.Length,
            Sha256 = realGainMapSha
        };

        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = new SourceMediaFacts
            {
                Protocol = SourceProtocol.GoogleMicroVideoV1,
                PrimarySha256 = imageSha,
                PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = new FileInfo(imagePath).Length, IsPresent = true }
            },
            PrimaryImage = imageArtifact,
            GainMap = gainMapArtifact
        };

        // Capture baseline (records GainMapSha256 = realGainMapSha)
        var baseline = await MetadataPreservationVerifier.CaptureBaselineAsync(bundle);
        Assert.NotNull(baseline.GainMapSha256);

        // Stage a clean image (copy of original for preservation verification)
        string stagedImagePath = workspace.AllocateFilePath("staged-img", ".jpg");
        File.Copy(imagePath, stagedImagePath);

        // === TOCTOU ATTACK: Replace the GainMap artifact AFTER baseline capture ===
        byte[] tamperedGainMapBytes = [0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01]; // invalid replacement
        await File.WriteAllBytesAsync(gainMapPath, tamperedGainMapBytes);

        // Without the fix, a SHA mismatch could be collapsed into NotApplicable.
        // The three-state contract must instead produce a failed HDR/GainMap check.
        var report = await MetadataPreservationVerifier.VerifyAgainstBaselineAsync(
            baseline,
            stagedImagePath,
            stagedVideoPath: null,
            stagedGainMapPath: gainMapPath);

        Assert.Equal(PreservationOutcome.DegradedToSdr, report.OverallOutcome);
        Assert.Equal(PreservationCheckStatus.Failed, report.Items.Single(i => i.Name == "Hdr").Status);
        Assert.Equal(PreservationCheckStatus.Failed, report.Items.Single(i => i.Name == "GainMap").Status);

        // Additionally verify directly that VerifyGainMapIdentityAsync returns false for tampered file
        // via the public VerifyAgainstBaselineAsync having a different path with original SHA expectation
        var reportWithCorrectPath = await MetadataPreservationVerifier.VerifyAgainstBaselineAsync(
            baseline,
            stagedImagePath,
            stagedVideoPath: null,
            stagedGainMapPath: null);
        Assert.Equal(PreservationOutcome.DegradedToSdr, reportWithCorrectPath.OverallOutcome);
        Assert.Equal(PreservationCheckStatus.Failed, reportWithCorrectPath.Items.Single(i => i.Name == "Hdr").Status);
        Assert.Equal(PreservationCheckStatus.Failed, reportWithCorrectPath.Items.Single(i => i.Name == "GainMap").Status);
    }
}
