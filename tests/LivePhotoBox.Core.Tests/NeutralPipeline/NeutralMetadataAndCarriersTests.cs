using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Xml.Linq;
using System;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P7R1Bx007ProductPathTests.cs ====================

public sealed class P7R1Bx007ProductPathTests
{
    private const string SampleName = "红米老款-GV1.JPG";
    private const long ExpectedSourceLength = 8_943_926;
    private const long ExpectedEmbeddedStart = 5_153_721;
    private const long ExpectedJpegEnd = 5_066_313;
    private const long ExpectedSubimageStart = 5_066_313;
    private const long ExpectedSubimageLength = 49_371;
    private const string ExpectedSubimageSha256 = "9DE80EB9B34CC515E64D86D0F48FDB47A95B73C0FFAE5013A33AFAE5BA30C85F";
    private const long ExpectedLenswatermarkStart = 5_115_684;
    private const long ExpectedLenswatermarkLength = 38_037;
    private const string ExpectedLenswatermarkSha256 = "FC6119FBE2E912E829347597022FF0CAC9B889BE638A4E059A6313D4CEFC26FC";
    private const string ExpectedSourceSha256 = "48C7490F30C25D5F9E7CFC763D766BA3FDEDA8B12AA72A38426167233276C477";

    private static readonly JsonSerializerOptions EvidenceJsonOptions = new()
    {
        WriteIndented = true
    };

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_CanonicalAndIdentityDerivedControl_ReturnAcceptLiveWithBoundedRanges()
    {
        string canonicalPath = TestSampleResolver.ResolveSample(SampleName);
        string derivedPath = ControlPath("inspector-extract");
        FileIdentity canonicalBefore = CaptureFileIdentity(canonicalPath);
        FileIdentity derivedBefore = CaptureFileIdentity(derivedPath);
        SourceMediaFacts? canonicalFacts = null;
        SourceMediaFacts? derivedFacts = null;
        Exception? operationError = null;

        try
        {
            var inspector = new SourceInspector();
            canonicalFacts = await inspector.InspectAsync(canonicalPath);
            derivedFacts = await inspector.InspectAsync(derivedPath);
        }
        catch (Exception exception)
        {
            operationError = exception;
        }

        FileIdentity canonicalAfter = CaptureFileIdentity(canonicalPath);
        FileIdentity derivedAfter = CaptureFileIdentity(derivedPath);
        WriteEvidence("02-inspector-result.json", new
        {
            schema = "P7-R1-BX007-inspector-result-v1",
            caseId = "BX-007",
            mutationId = "ISOBMFF-LARGESIZE-VALID-CONTROL",
            parameters = "size32=1;largeSize=header+payload;within parent",
            expected = new
            {
                decision = "ACCEPT_LIVE",
                stage = "None",
                category = "None",
                resultCode = "SourceMediaFacts returned"
            },
            inputs = new[]
            {
                new
                {
                    role = "canonical RealSample",
                    classification = "RealSample",
                    identityBefore = canonicalBefore,
                    identityAfter = canonicalAfter,
                    facts = FactsSnapshot(canonicalFacts)
                },
                new
                {
                    role = "identity-derived Inspector/Extract control",
                    classification = "Synthetic/Derived",
                    identityBefore = derivedBefore,
                    identityAfter = derivedAfter,
                    facts = FactsSnapshot(derivedFacts)
                }
            },
            canonicalUnchanged = SameIdentity(canonicalBefore, canonicalAfter),
            derivedUnchanged = SameIdentity(derivedBefore, derivedAfter),
            operationError = operationError is null ? null : ExceptionSnapshot(operationError)
        });

        if (operationError is not null)
        {
            ExceptionDispatchInfo.Capture(operationError).Throw();
        }

        Assert.NotNull(canonicalFacts);
        Assert.NotNull(derivedFacts);
        AssertGoogleV1Facts(canonicalFacts, canonicalBefore.Bytes);
        AssertGoogleV1Facts(derivedFacts, derivedBefore.Bytes);
        Assert.Equal(canonicalFacts.PrimaryImage, derivedFacts.PrimaryImage);
        Assert.Equal(canonicalFacts.MotionVideo, derivedFacts.MotionVideo);
        Assert.Equal(ExpectedSourceSha256, canonicalFacts.PrimarySha256);
        Assert.Equal(ExpectedSourceSha256, derivedFacts.PrimarySha256);
        Assert.True(SameIdentity(canonicalBefore, canonicalAfter), "The canonical RealSample changed during Inspector execution.");
        Assert.True(SameIdentity(derivedBefore, derivedAfter), "The identity-derived Inspector control changed during Inspector execution.");
        Assert.True(SameIdentity(canonicalBefore, derivedBefore), "The derived control does not match the canonical input byte-for-byte.");
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Extract_UsesInspectorIssuedPlanAndCopiesExactBoundedRanges()
    {
        string sourcePath = ControlPath("inspector-extract");
        FileIdentity sourceBefore = CaptureFileIdentity(sourcePath);
        using var workspace = new MediaWorkspace();
        InspectedSource? inspected = null;
        ExtractedMediaBundle? bundle = null;
        Exception? operationError = null;

        try
        {
            inspected = await new SourceInspector().InspectWithPlanAsync(sourcePath);
            bundle = await new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                sourcePath,
                secondaryPath: null,
                workspace);
        }
        catch (Exception exception)
        {
            operationError = exception;
        }

        FileIdentity sourceAfter = CaptureFileIdentity(sourcePath);
        object? primaryEvidence = null;
        object? videoEvidence = null;
        if (inspected is not null && bundle is not null)
        {
            primaryEvidence = ExtractedRangeSnapshot(
                sourcePath,
                inspected.Facts.PrimaryImage.ByteOffset,
                inspected.Facts.PrimaryImage.ByteLength,
                bundle.PrimaryImage);
            if (inspected.Facts.MotionVideo is { IsPresent: true } videoFacts && bundle.MotionVideo is not null)
            {
                videoEvidence = ExtractedRangeSnapshot(
                    sourcePath,
                    videoFacts.ByteOffset,
                    videoFacts.ByteLength,
                    bundle.MotionVideo);
            }
        }

        IReadOnlyList<WorkspaceFileIdentity> workspaceFiles = CaptureWorkspaceFiles(workspace.RootDirectory);
        string workspaceRoot = workspace.RootDirectory;
        bundle?.CleanupPlan?.Dispose();
        inspected?.Dispose();
        workspace.Dispose();
        bool workspaceRemovedAfterDispose = !Directory.Exists(workspaceRoot);

        WriteEvidence("03-extractor-result.json", new
        {
            schema = "P7-R1-BX007-extractor-result-v1",
            caseId = "BX-007",
            input = sourceBefore,
            inputAfter = sourceAfter,
            inputClassification = "Synthetic/Derived",
            inspectorIssuedPlanUsed = inspected is not null,
            extractorIssuedProductionCleanupPlan = bundle?.CleanupPlan is not null,
            facts = FactsSnapshot(inspected?.Facts),
            primaryImage = primaryEvidence,
            motionVideo = videoEvidence,
            sourceUnchanged = SameIdentity(sourceBefore, sourceAfter),
            workspaceFilesBeforeDispose = workspaceFiles,
            workspaceRemovedAfterDispose,
            operationError = operationError is null ? null : ExceptionSnapshot(operationError)
        });

        if (operationError is not null)
        {
            ExceptionDispatchInfo.Capture(operationError).Throw();
        }

        Assert.NotNull(inspected);
        Assert.NotNull(bundle);
        AssertGoogleV1Facts(inspected.Facts, sourceBefore.Bytes);
        Assert.NotNull(bundle.CleanupPlan);
        Assert.NotNull(bundle.PrimaryImage);
        Assert.NotNull(bundle.MotionVideo);
        Assert.Null(bundle.GainMap);
        Assert.Null(bundle.CleanupSource);
        AssertEmbeddedMiCameraDescriptors(bundle.AuxiliaryMedia);
        Assert.NotNull(primaryEvidence);
        Assert.NotNull(videoEvidence);
        Assert.True(SameIdentity(sourceBefore, sourceAfter), "The derived source changed during extraction.");
        Assert.True(workspaceRemovedAfterDispose, "The extraction workspace remained after disposal.");
        Assert.Empty(FindUnexplainedWorkspaceFiles(workspaceFiles, new[] { bundle.PrimaryImage.Path, bundle.MotionVideo.Path }));
        AssertRangeSnapshotMatches(primaryEvidence);
        AssertRangeSnapshotMatches(videoEvidence);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Clean_UsesExtractorIssuedAuthority_PreservesMetadataAndRemovesBinding()
    {
        string canonicalPath = TestSampleResolver.ResolveSample(SampleName);
        string sourcePath = ControlPath("clean");
        FileIdentity canonicalBefore = CaptureFileIdentity(canonicalPath);
        FileIdentity sourceBefore = CaptureFileIdentity(sourcePath);
        var workspace = new MediaWorkspace();
        string workspaceRoot = workspace.RootDirectory;
        InspectedSource? inspected = null;
        ExtractedMediaBundle? bundle = null;
        ProtocolCleanResult? cleanResult = null;
        SourceMediaFacts? postCleanFacts = null;
        Exception? operationError = null;
        string failureStage = "Inspector";

        try
        {
            inspected = await new SourceInspector().InspectWithPlanAsync(sourcePath);
            failureStage = "Extractor";
            bundle = await new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                sourcePath,
                secondaryPath: null,
                workspace);

            failureStage = "Cleaner";
            CleanupPlan? issuedCleanupPlan = bundle.CleanupPlan;
            var request = new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = issuedCleanupPlan,
                PreservationPolicy = PreservationPolicy.Strict
            };
            cleanResult = await new SourceProtocolCleaner().CleanAsync(request, workspace);

            if (cleanResult.Success && cleanResult.CleanedImage is not null)
            {
                failureStage = "Post-clean Inspector";
                postCleanFacts = await new SourceInspector().InspectAsync(cleanResult.CleanedImage.Path);
            }
        }
        catch (Exception exception)
        {
            operationError = exception;
        }

        FileIdentity canonicalAfter = CaptureFileIdentity(canonicalPath);
        FileIdentity sourceAfter = CaptureFileIdentity(sourcePath);
        IReadOnlyList<WorkspaceFileIdentity> workspaceFiles = CaptureWorkspaceFiles(workspaceRoot);
        string[] declaredArtifactPaths = DeclaredArtifactPaths(bundle, cleanResult);
        string[] unexplainedWorkspaceFiles = FindUnexplainedWorkspaceFiles(workspaceFiles, declaredArtifactPaths);
        object? primaryExtraction = bundle is null ? null : ArtifactSnapshot(bundle.PrimaryImage);
        object? cleanedImage = cleanResult?.CleanedImage is null ? null : ArtifactSnapshot(cleanResult.CleanedImage);
        long? cleanedImageLength = cleanResult?.CleanedImage is null
            ? null
            : new FileInfo(cleanResult.CleanedImage.Path).Length;
        object? cleanedImageRetentionEvidence = null;
        if (cleanResult?.Success == true && cleanResult.CleanedImage is not null)
        {
            cleanedImageRetentionEvidence = RetainCleanedImageEvidence(cleanResult.CleanedImage.Path);
        }

        object? preservation = PreservationSnapshot(cleanResult?.PreservationReport);
        object[] cleanupActions = cleanResult?.CleanupPlan?.Actions
            .Select(action => (object)new
            {
                residueId = action.ResidueId,
                ownerProtocol = action.OwnerProtocol.ToString(),
                artifactRole = action.ArtifactRole.ToString(),
                structureKind = action.StructureKind.ToString(),
                selector = action.Selector,
                semantic = action.ExpectedSemantic,
                coordinateSpace = action.CoordinateSpace.ToString(),
                removalMode = action.RemovalMode.ToString(),
                expectedFingerprint = action.ExpectedFingerprint,
                mandatory = action.IsMandatory
            }).ToArray() ?? Array.Empty<object>();
        object[] removedFacts = cleanResult?.RemovedFacts
            .Select(fact => (object)new
            {
                protocol = fact.ProtocolName,
                component = fact.Component,
                description = fact.Description,
                kind = fact.Kind.ToString(),
                residueId = fact.ResidueId,
                artifactRole = fact.ArtifactRole?.ToString(),
                structureKind = fact.StructureKind?.ToString(),
                operation = fact.Operation,
                beforeFingerprint = fact.BeforeFingerprint,
                afterStatus = fact.AfterStatus
            }).ToArray() ?? Array.Empty<object>();

        inspected?.Dispose();
        bundle?.CleanupPlan?.Dispose();
        workspace.Dispose();
        bool workspaceRemovedAfterDispose = !Directory.Exists(workspaceRoot);

        WriteEvidence("04-cleaner-result.json", new
        {
            schema = "P7-R1-BX007-cleaner-result-v1",
            caseId = "BX-007",
            inputClassification = "Synthetic/Derived",
            canonicalIdentityBefore = canonicalBefore,
            canonicalIdentityAfter = canonicalAfter,
            canonicalUnchanged = SameIdentity(canonicalBefore, canonicalAfter),
            cleanControlIdentityBefore = sourceBefore,
            cleanControlIdentityAfter = sourceAfter,
            cleanControlUnchanged = SameIdentity(sourceBefore, sourceAfter),
            inspectorIssuedPlanUsed = inspected is not null,
            extractorIssuedCleanupPlanUsed = bundle?.CleanupPlan is not null,
            expectedProtocol = SourceProtocol.GoogleMicroVideoV1.ToString(),
            factsBeforeClean = FactsSnapshot(inspected?.Facts),
            extractionPrimaryImage = primaryExtraction,
            cleanupSuccess = cleanResult?.Success,
            failureCategory = cleanResult?.FailureCategory?.ToString(),
            failureStage = cleanResult?.FailureStage?.ToString() ?? failureStage,
            transactionState = cleanResult?.TransactionState?.ToString(),
            cleanerError = cleanResult?.ErrorMessage,
            cleanPlanActions = cleanupActions,
            removedProtocolFacts = removedFacts,
            cleanedImage,
            cleanedImageRetentionEvidence,
            postCleanFacts = FactsSnapshot(postCleanFacts),
            preservation,
            declaredArtifactPaths,
            workspaceFilesBeforeDispose = workspaceFiles,
            unexplainedWorkspaceFiles,
            workspaceRemovedAfterDispose,
            operationError = operationError is null ? null : ExceptionSnapshot(operationError)
        });

        if (operationError is not null)
        {
            ExceptionDispatchInfo.Capture(operationError).Throw();
        }

        Assert.NotNull(inspected);
        Assert.NotNull(bundle);
        Assert.NotNull(cleanResult);
        AssertGoogleV1Facts(inspected.Facts, sourceBefore.Bytes);
        Assert.NotNull(bundle.CleanupPlan);
        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedImage);
        Assert.NotNull(cleanResult.CleanupPlan);
        Assert.NotEmpty(cleanResult.CleanupPlan.Actions);
        Assert.All(cleanResult.CleanupPlan.Actions, action =>
        {
            Assert.Equal(SourceProtocol.GoogleMicroVideoV1, action.OwnerProtocol);
            Assert.Equal(MediaArtifactKind.PrimaryImage, action.ArtifactRole);
        });
        Assert.NotEmpty(cleanResult.RemovedFacts);
        Assert.Equal(PreservationOutcome.Preserved, cleanResult.PreservationOutcome);
        Assert.NotNull(cleanResult.PreservationReport);
        Assert.Equal(PreservationOutcome.Preserved, cleanResult.PreservationReport.OverallOutcome);
        Assert.DoesNotContain(cleanResult.PreservationReport.Items, item =>
            item.Status is PreservationCheckStatus.Failed or PreservationCheckStatus.UnableToVerify);
        Assert.NotNull(postCleanFacts);
        Assert.Equal(SourceProtocol.NonLive, postCleanFacts.Protocol);
        Assert.True(cleanedImageLength.HasValue);
        AssertPostCleanMiCameraFacts(postCleanFacts, cleanedImageLength.Value);
        Assert.Contains(cleanResult.PreservationReport.Items, item =>
            item.Name == "Auxiliary:MiCameraSubimage" && item.Status == PreservationCheckStatus.VerifiedPreserved);
        Assert.Contains(cleanResult.PreservationReport.Items, item =>
            item.Name == "Auxiliary:MiCameraLensWatermark" && item.Status == PreservationCheckStatus.VerifiedPreserved);
        Assert.NotEqual(bundle.PrimaryImage.Sha256, cleanResult.CleanedImage.Sha256);
        Assert.True(SameIdentity(canonicalBefore, canonicalAfter), "The canonical RealSample changed during Clean.");
        Assert.True(SameIdentity(sourceBefore, sourceAfter), "The derived Clean control changed during product operations.");
        Assert.Empty(unexplainedWorkspaceFiles);
        Assert.True(workspaceRemovedAfterDispose, "The Cleaner workspace remained after disposal.");
    }

    private static string ControlPath(string role)
    {
        string workspace = RequiredEnvironment("P7_R1_BX007_WORKSPACE");
        return Path.Combine(workspace, "controls", role, SampleName);
    }

    private static string RequiredEnvironment(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Required P7 BX-007 test environment variable '{name}' is missing.");
        }

        return Path.GetFullPath(value);
    }

    private static void WriteEvidence(string fileName, object evidence)
    {
        string evidenceDirectory = RequiredEnvironment("P7_R1_BX007_EVIDENCE_DIRECTORY");
        string path = Path.Combine(evidenceDirectory, fileName);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, evidence, EvidenceJsonOptions);
        stream.Flush(flushToDisk: true);
    }

    private static object RetainCleanedImageEvidence(string sourcePath)
    {
        string evidenceDirectory = RequiredEnvironment("P7_R1_BX007_EVIDENCE_DIRECTORY");
        const string relativePath = "15-cleaned-image.jpg";
        string destinationPath = Path.Combine(evidenceDirectory, relativePath);
        FileIdentity sourceBeforeCopy = CaptureFileIdentity(sourcePath);

        using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            source.CopyTo(destination);
            destination.Flush(flushToDisk: true);
        }

        FileIdentity sourceAfterCopy = CaptureFileIdentity(sourcePath);
        FileIdentity copiedImage = CaptureFileIdentity(destinationPath);
        bool sourceStableDuringCopy = SameIdentity(sourceBeforeCopy, sourceAfterCopy);
        bool byteForByteEqual = FilesAreByteForByteEqual(sourcePath, destinationPath);
        Assert.True(sourceStableDuringCopy, "The CleanedImage changed while its evidence copy was being retained.");
        Assert.Equal(sourceBeforeCopy.Bytes, copiedImage.Bytes);
        Assert.Equal(sourceBeforeCopy.Sha256, copiedImage.Sha256);
        Assert.True(byteForByteEqual, "The retained CleanedImage evidence is not byte-for-byte identical to the Cleaner output.");

        return new
        {
            path = relativePath,
            sourceBytes = sourceBeforeCopy.Bytes,
            sourceSha256 = sourceBeforeCopy.Sha256,
            sourceStableDuringCopy,
            copyBytes = copiedImage.Bytes,
            copySha256 = copiedImage.Sha256,
            byteForByteEqual
        };
    }

    private static bool FilesAreByteForByteEqual(string leftPath, string rightPath)
    {
        using var left = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var right = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (left.Length != right.Length)
        {
            return false;
        }

        byte[] leftBuffer = new byte[64 * 1024];
        byte[] rightBuffer = new byte[leftBuffer.Length];
        while (true)
        {
            int leftRead = left.Read(leftBuffer, 0, leftBuffer.Length);
            int rightRead = right.Read(rightBuffer, 0, rightBuffer.Length);
            if (leftRead != rightRead)
            {
                return false;
            }

            if (leftRead == 0)
            {
                return true;
            }

            for (int index = 0; index < leftRead; index++)
            {
                if (leftBuffer[index] != rightBuffer[index])
                {
                    return false;
                }
            }
        }
    }

    private static FileIdentity CaptureFileIdentity(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha256 = SHA256.Create();
        return new FileIdentity(Path.GetFullPath(path), stream.Length, Convert.ToHexString(sha256.ComputeHash(stream)));
    }

    private static string HashRange(string path, long offset, long length)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (offset < 0 || length < 0 || offset > stream.Length || length > stream.Length - offset)
        {
            throw new InvalidDataException($"Range [{offset},{EndExclusive(offset, length)}) is outside '{path}' ({stream.Length} bytes).");
        }

        stream.Position = offset;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0)
            {
                throw new EndOfStreamException($"Unable to read the full authorized range [{offset},{offset + length}).");
            }

            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static object FactsSnapshot(SourceMediaFacts? facts)
    {
        if (facts is null)
        {
            return new { returned = false };
        }

        return new
        {
            returned = true,
            protocol = facts.Protocol.ToString(),
            primarySha256 = facts.PrimarySha256,
            primaryImage = new
            {
                present = facts.PrimaryImage.IsPresent,
                container = facts.PrimaryImage.Container.ToString(),
                offset = facts.PrimaryImage.ByteOffset,
                length = facts.PrimaryImage.ByteLength,
                endExclusive = EndExclusive(facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength)
            },
            motionVideo = facts.MotionVideo is null ? null : new
            {
                present = facts.MotionVideo.IsPresent,
                container = facts.MotionVideo.Container.ToString(),
                sourceIndex = facts.MotionVideo.SourceIndex,
                offset = facts.MotionVideo.ByteOffset,
                length = facts.MotionVideo.ByteLength,
                endExclusive = EndExclusive(facts.MotionVideo.ByteOffset, facts.MotionVideo.ByteLength)
            },
            auxiliaryItems = facts.AuxiliaryItems.Select(item => new
            {
                present = item.IsPresent,
                itemId = item.ItemId,
                semantic = item.Semantic,
                stableIdentity = item.StableIdentity,
                ownerIdentity = item.OwnerIdentity,
                relationship = item.Relationship,
                sourceIndex = item.SourceIndex,
                container = item.Container.ToString(),
                codec = item.Codec.ToString(),
                representation = item.Representation.ToString(),
                ownership = item.Ownership.ToString(),
                offset = item.ByteOffset,
                length = item.ByteLength,
                endExclusive = EndExclusive(item.ByteOffset, item.ByteLength),
                sha256 = item.Sha256
            }).ToArray(),
            confirmedResidues = facts.ConfirmedResidues.Select(residue => new
            {
                id = residue.Id,
                protocol = residue.OwnerProtocol.ToString(),
                artifactRole = residue.ArtifactRole.ToString(),
                structureKind = residue.StructureKind.ToString(),
                semantic = residue.ExpectedSemantic,
                selector = residue.Selector,
                fingerprint = residue.ExpectedFingerprint,
                residue.RequiredAfterExtraction
            }).ToArray()
        };
    }

    private static void AssertGoogleV1Facts(SourceMediaFacts facts, long sourceLength)
    {
        Assert.Equal(SourceProtocol.GoogleMicroVideoV1, facts.Protocol);
        Assert.True(facts.PrimaryImage.IsPresent);
        Assert.Equal(ImageContainer.Jpeg, facts.PrimaryImage.Container);
        Assert.Equal(0, facts.PrimaryImage.ByteOffset);
        Assert.True(facts.PrimaryImage.ByteLength > 0);
        Assert.Equal(ExpectedEmbeddedStart, EndExclusive(facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength));

        VideoFacts video = Assert.IsType<VideoFacts>(facts.MotionVideo);
        Assert.True(video.IsPresent);
        Assert.Equal(VideoContainer.Mp4, video.Container);
        Assert.Equal(0, video.SourceIndex);
        Assert.Equal(ExpectedEmbeddedStart, video.ByteOffset);
        Assert.True(video.ByteLength > 0);
        Assert.Equal(sourceLength, EndExclusive(video.ByteOffset, video.ByteLength));
        Assert.Equal(0, facts.ProtocolTailLength);
        AssertGoogleV1MiCameraFacts(facts);
    }

    private static void AssertGoogleV1MiCameraFacts(SourceMediaFacts facts)
    {
        AuxiliaryMediaFacts subimage = Assert.Single(facts.AuxiliaryItems.Where(item => item.Semantic == "MiCameraSubimage"));
        AuxiliaryMediaFacts lenswatermark = Assert.Single(facts.AuxiliaryItems.Where(item => item.Semantic == "MiCameraLensWatermark"));
        Assert.Equal(2, facts.AuxiliaryItems.Count);
        AssertAuxiliaryFacts(subimage, "MiCameraSubimage", "micamera:xmpmeta:subimage",
            "micamera-xmpmeta-subimage", AuxiliaryCodec.Jpeg, ExpectedSubimageStart, ExpectedSubimageLength, ExpectedSubimageSha256);
        AssertAuxiliaryFacts(lenswatermark, "MiCameraLensWatermark", "micamera:xmpmeta:lenswatermark",
            "micamera-xmpmeta-lenswatermark", AuxiliaryCodec.Copy, ExpectedLenswatermarkStart, ExpectedLenswatermarkLength, ExpectedLenswatermarkSha256);
        Assert.Equal(ExpectedJpegEnd, subimage.ByteOffset);
        Assert.Equal(ExpectedLenswatermarkStart, subimage.ByteOffset + subimage.ByteLength);
        Assert.Equal(ExpectedEmbeddedStart, lenswatermark.ByteOffset + lenswatermark.ByteLength);
        Assert.DoesNotContain(facts.ConfirmedResidues, residue => residue.ExpectedSemantic.StartsWith("MiCamera", StringComparison.Ordinal));
    }

    private static void AssertEmbeddedMiCameraDescriptors(IReadOnlyList<AuxiliaryMediaDescriptor> descriptors)
    {
        Assert.Equal(2, descriptors.Count);
        Assert.All(descriptors, descriptor =>
        {
            Assert.Equal(ImageContainer.Jpeg, descriptor.ImageContainer);
            Assert.Equal(AuxiliaryRepresentation.Embedded, descriptor.Representation);
            Assert.Equal(AuxiliaryOwnership.Primary, descriptor.Ownership);
            Assert.Equal("primary:0", descriptor.OwnerIdentity);
            Assert.Equal(0, descriptor.SourceIndex);
            Assert.Null(descriptor.MaterializedArtifact);
        });
        Assert.Equal(AuxiliaryCodec.Jpeg, Assert.Single(descriptors.Where(descriptor => descriptor.Semantic == "MiCameraSubimage")).Codec);
        Assert.Equal(AuxiliaryCodec.Copy, Assert.Single(descriptors.Where(descriptor => descriptor.Semantic == "MiCameraLensWatermark")).Codec);
    }

    private static void AssertPostCleanMiCameraFacts(SourceMediaFacts facts, long cleanedImageLength)
    {
        Assert.Equal(2, facts.AuxiliaryItems.Count);
        Assert.Equal(cleanedImageLength, facts.PrimaryImage.ByteLength);
        AuxiliaryMediaFacts subimage = Assert.Single(facts.AuxiliaryItems.Where(item => item.Semantic == "MiCameraSubimage"));
        AuxiliaryMediaFacts lenswatermark = Assert.Single(facts.AuxiliaryItems.Where(item => item.Semantic == "MiCameraLensWatermark"));
        AssertAuxiliaryFacts(subimage, "MiCameraSubimage", "micamera:xmpmeta:subimage",
            "micamera-xmpmeta-subimage", AuxiliaryCodec.Jpeg, subimage.ByteOffset, ExpectedSubimageLength, ExpectedSubimageSha256);
        AssertAuxiliaryFacts(lenswatermark, "MiCameraLensWatermark", "micamera:xmpmeta:lenswatermark",
            "micamera-xmpmeta-lenswatermark", AuxiliaryCodec.Copy, lenswatermark.ByteOffset, ExpectedLenswatermarkLength, ExpectedLenswatermarkSha256);
        Assert.InRange(subimage.ByteOffset, 0, cleanedImageLength - subimage.ByteLength);
        Assert.InRange(lenswatermark.ByteOffset, 0, cleanedImageLength - lenswatermark.ByteLength);
        Assert.Equal(lenswatermark.ByteOffset, subimage.ByteOffset + subimage.ByteLength);
        Assert.Equal(cleanedImageLength, lenswatermark.ByteOffset + lenswatermark.ByteLength);
    }

    private static void AssertAuxiliaryFacts(
        AuxiliaryMediaFacts item,
        string semantic,
        string stableIdentity,
        string relationship,
        AuxiliaryCodec codec,
        long expectedOffset,
        long expectedLength,
        string expectedSha256)
    {
        Assert.True(item.IsPresent);
        Assert.Equal(semantic, item.Semantic);
        Assert.Equal(stableIdentity, item.StableIdentity);
        Assert.Equal(relationship, item.Relationship);
        Assert.Equal("primary:0", item.OwnerIdentity);
        Assert.Equal(0, item.SourceIndex);
        Assert.Equal(ImageContainer.Jpeg, item.Container);
        Assert.Equal(codec, item.Codec);
        Assert.Equal(AuxiliaryRepresentation.Embedded, item.Representation);
        Assert.Equal(AuxiliaryOwnership.Primary, item.Ownership);
        Assert.Equal(expectedOffset, item.ByteOffset);
        Assert.Equal(expectedLength, item.ByteLength);
        Assert.Equal(expectedSha256, item.Sha256);
    }

    private static long? EndExclusive(long offset, long length)
    {
        if (offset < 0 || length < 0 || offset > long.MaxValue - length)
        {
            return null;
        }

        return offset + length;
    }

    private static bool SameIdentity(FileIdentity left, FileIdentity right) =>
        left.Bytes == right.Bytes && string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase);

    private static object ExtractedRangeSnapshot(string sourcePath, long sourceOffset, long sourceLength, MediaArtifact artifact)
    {
        FileIdentity output = CaptureFileIdentity(artifact.Path);
        string sourceRangeSha256 = HashRange(sourcePath, sourceOffset, sourceLength);
        return new
        {
            role = artifact.Kind.ToString(),
            sourceRange = new
            {
                path = Path.GetFullPath(sourcePath),
                offset = sourceOffset,
                length = sourceLength,
                endExclusive = EndExclusive(sourceOffset, sourceLength),
                sha256 = sourceRangeSha256
            },
            output = new
            {
                path = Path.GetFullPath(artifact.Path),
                bytes = output.Bytes,
                sha256 = output.Sha256,
                declaredBytes = artifact.ByteLength,
                declaredSha256 = artifact.Sha256
            },
            exactRangeMatch = output.Bytes == sourceLength &&
                string.Equals(output.Sha256, sourceRangeSha256, StringComparison.OrdinalIgnoreCase)
        };
    }

    private static void AssertRangeSnapshotMatches(object snapshot)
    {
        string json = JsonSerializer.Serialize(snapshot, EvidenceJsonOptions);
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("exactRangeMatch").GetBoolean(), json);
    }

    private static object ArtifactSnapshot(MediaArtifact artifact)
    {
        FileIdentity identity = CaptureFileIdentity(artifact.Path);
        return new
        {
            kind = artifact.Kind.ToString(),
            path = identity.Path,
            bytes = identity.Bytes,
            actualSha256 = identity.Sha256,
            declaredBytes = artifact.ByteLength,
            declaredSha256 = artifact.Sha256,
            sourceOffset = artifact.SourceOffset,
            imageContainer = artifact.ImageContainer.ToString(),
            videoContainer = artifact.VideoContainer.ToString()
        };
    }

    private static object? PreservationSnapshot(PreservationReport? report) => report is null
        ? null
        : new
        {
            outcome = report.OverallOutcome.ToString(),
            report.Summary,
            items = report.Items.Select(item => new
            {
                item.Name,
                status = item.Status.ToString(),
                item.Details
            }).ToArray()
        };

    private static IReadOnlyList<WorkspaceFileIdentity> CaptureWorkspaceFiles(string root)
    {
        if (!Directory.Exists(root))
        {
            return Array.Empty<WorkspaceFileIdentity>();
        }

        return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                FileIdentity identity = CaptureFileIdentity(path);
                return new WorkspaceFileIdentity(identity.Path, identity.Bytes, identity.Sha256);
            })
            .ToArray();
    }

    private static string[] DeclaredArtifactPaths(ExtractedMediaBundle? bundle, ProtocolCleanResult? cleanResult)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Add(bundle?.PrimaryImage);
        Add(bundle?.MotionVideo);
        Add(bundle?.GainMap);
        Add(bundle?.CleanupSource);
        Add(cleanResult?.CleanedImage);
        Add(cleanResult?.CleanedVideo);
        Add(cleanResult?.CleanedGainMap);
        return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();

        void Add(MediaArtifact? artifact)
        {
            if (artifact is not null)
            {
                paths.Add(Path.GetFullPath(artifact.Path));
            }
        }
    }

    private static string[] FindUnexplainedWorkspaceFiles(
        IReadOnlyList<WorkspaceFileIdentity> files,
        IEnumerable<string> declaredArtifactPaths)
    {
        var allowed = new HashSet<string>(declaredArtifactPaths, StringComparer.OrdinalIgnoreCase);
        return files.Where(file => !allowed.Contains(Path.GetFullPath(file.Path)))
            .Select(file => file.Path)
            .ToArray();
    }

    private static object ExceptionSnapshot(Exception exception) => new
    {
        type = exception.GetType().FullName,
        exception.Message
    };

    private sealed record FileIdentity(string Path, long Bytes, string Sha256);

    private sealed record WorkspaceFileIdentity(string Path, long Bytes, string Sha256);
}

// ==================== Merged from Media/P7R1MiCameraCarrierTests.cs ====================

public sealed class P7R1MiCameraCarrierTests
{
    private const string GCameraNamespace = "http://ns.google.com/photos/1.0/camera/";
    private const string MiCameraNamespace = "http://ns.xiaomi.com/photos/1.0/camera/";
    private const string WrongMiCameraNamespace = "https://example.invalid/not-micamera/";

    private static readonly JsonSerializerOptions EvidenceJsonOptions = new()
    {
        WriteIndented = true
    };

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_ValidMiCameraClaimReturnsTwoEmbeddedPrimaryOwnedAuxiliaries()
    {
        Candidate candidate = CreateCandidate("valid");
        SourceMediaFacts? facts = null;
        Exception? error = null;
        try
        {
            facts = await new SourceInspector().InspectAsync(candidate.Path);
        }
        catch (Exception exception)
        {
            error = exception;
        }

        bool onlyInputExists = Directory.GetFiles(candidate.DirectoryPath).SequenceEqual(new[] { candidate.Path }, StringComparer.OrdinalIgnoreCase);
        WriteEvidence("05-micamera-valid.json", new
        {
            caseId = "MiCamera-valid",
            input = FileIdentitySnapshot(candidate.Path),
            expectedPrimaryEnd = candidate.VideoStart,
            expectedVideoStart = candidate.VideoStart,
            expectedSubimage = new { offset = candidate.SubimageStart, length = candidate.SubimageLength, sha256 = candidate.SubimageSha256 },
            expectedLenswatermark = new { offset = candidate.LenswatermarkStart, length = candidate.LenswatermarkLength, sha256 = candidate.LenswatermarkSha256 },
            facts = FactsSnapshot(facts),
            noProductOutput = onlyInputExists,
            operationError = error is null ? null : new { type = error.GetType().FullName, error.Message }
        });

        try
        {
            Assert.Null(error);
            Assert.NotNull(facts);
            Assert.Equal(SourceProtocol.GoogleMicroVideoV1, facts.Protocol);
            Assert.Equal(candidate.VideoStart, facts.PrimaryImage.ByteLength);
            Assert.Equal(candidate.VideoStart, facts.MotionVideo?.ByteOffset);
            Assert.Equal(2, facts.AuxiliaryItems.Count);
            AssertAuxiliary(facts.AuxiliaryItems.Single(item => item.Semantic == "MiCameraSubimage"),
                "MiCameraSubimage", "micamera:xmpmeta:subimage", "micamera-xmpmeta-subimage",
                AuxiliaryCodec.Jpeg, candidate.SubimageStart, candidate.SubimageLength, candidate.SubimageSha256);
            AssertAuxiliary(facts.AuxiliaryItems.Single(item => item.Semantic == "MiCameraLensWatermark"),
                "MiCameraLensWatermark", "micamera:xmpmeta:lenswatermark", "micamera-xmpmeta-lenswatermark",
                AuxiliaryCodec.Copy, candidate.LenswatermarkStart, candidate.LenswatermarkLength, candidate.LenswatermarkSha256);
            Assert.True(onlyInputExists, "Inspector created an undeclared product output for a source-only check.");
        }
        finally
        {
            RemoveCandidate(candidate);
        }
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_MalformedOrIncompleteXmpMetaFailsClosed()
    {
        var malformed = await InspectRejectedAsync("malformed", new CandidateOptions { MalformedInnerXml = true });
        var incomplete = await InspectRejectedAsync("incomplete", new CandidateOptions { OmitLenswatermark = true });
        WriteEvidence("06-micamera-malformed-incomplete.json", new
        {
            caseId = "MiCamera-malformed-and-incomplete",
            malformed,
            incomplete
        });
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_WrongNamespaceXmpMetaFailsClosed()
    {
        var result = await InspectRejectedAsync("wrong-namespace", new CandidateOptions { WrongNamespace = true });
        WriteEvidence("07-micamera-wrong-namespace.json", result);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_DuplicateXmpMetaOwnershipFailsClosed()
    {
        var result = await InspectRejectedAsync("duplicate-owner", new CandidateOptions { DuplicateOwner = true });
        WriteEvidence("08-micamera-duplicate-owner.json", result);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_OutOfFileRangeFailsClosed()
    {
        var result = await InspectRejectedAsync("out-of-file", new CandidateOptions { SubimageOffsetOverride = 1_000_000_000 });
        WriteEvidence("09-micamera-out-of-file.json", result);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_OverlappingRangesFailClosed()
    {
        var result = await InspectRejectedAsync("overlap", new CandidateOptions { SubimageOffsetDelta = -1 });
        WriteEvidence("10-micamera-overlap.json", result);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_UnexpectedElementFailsClosed()
    {
        var result = await InspectRejectedAsync("unexpected-element", new CandidateOptions { IncludeUnexpectedElement = true });
        WriteEvidence("11-micamera-unexpected-element.json", result);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_UnclassifiedGapFailsClosed()
    {
        var result = await InspectRejectedAsync("unclassified-gap", new CandidateOptions { PrefixGapBytes = 1 });
        WriteEvidence("12-micamera-unclassified-gap.json", result);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_ClaimedNonJpegBytesFailClosed()
    {
        var result = await InspectRejectedAsync("not-a-jpeg", new CandidateOptions { InvalidSubimage = true });
        WriteEvidence("13-micamera-invalid-jpeg.json", result);
    }

    [Fact]
    [Trait("P7", "Unit2-BX007")]
    public async Task Inspector_MalformedOrTruncatedPngFailsClosed()
    {
        var malformed = await InspectRejectedAsync("malformed-png", new CandidateOptions { InvalidLenswatermarkPng = true });
        var truncated = await InspectRejectedAsync("truncated-png", new CandidateOptions { TruncatedLenswatermarkPng = true });
        WriteEvidence("14-micamera-invalid-png.json", new
        {
            caseId = "MiCamera-malformed-and-truncated-png",
            malformed,
            truncated
        });
    }

    private static async Task<object> InspectRejectedAsync(string caseName, CandidateOptions options)
    {
        Candidate candidate = CreateCandidate(caseName, options);
        Exception? error = null;
        try
        {
            await new SourceInspector().InspectAsync(candidate.Path);
        }
        catch (Exception exception)
        {
            error = exception;
        }

        bool onlyInputExists = Directory.GetFiles(candidate.DirectoryPath).SequenceEqual(new[] { candidate.Path }, StringComparer.OrdinalIgnoreCase);
        var result = new
        {
            caseId = $"MiCamera-{caseName}",
            input = FileIdentitySnapshot(candidate.Path),
            rejected = error is not null,
            errorType = error?.GetType().FullName,
            errorMessage = error?.Message,
            noProductOutput = onlyInputExists
        };
        try
        {
            Assert.NotNull(error);
            Assert.True(onlyInputExists, "Malformed MiCamera claims must fail before producing any product output.");
        }
        finally
        {
            RemoveCandidate(candidate);
        }
        return result;
    }

    private static Candidate CreateCandidate(string name, CandidateOptions? options = null)
    {
        options ??= new CandidateOptions();
        string workspace = RequiredEnvironment("P7_R1_BX007_WORKSPACE");
        string directory = Path.Combine(workspace, "mi-camera-cases", name);
        if (Directory.Exists(directory))
        {
            throw new IOException($"P7 MiCamera test input collision: '{directory}'.");
        }
        Directory.CreateDirectory(directory);

        byte[] subimage = options.InvalidSubimage ? [0x11, 0x22, 0x33, 0x44, 0x55] : SyntheticProtocolFixtures.CreateMinimalJpeg();
        byte[] lenswatermark = CreateMinimalPng();
        if (options.InvalidLenswatermarkPng) lenswatermark[0] = 0;
        if (options.TruncatedLenswatermarkPng) lenswatermark = lenswatermark[..^12];
        byte[] video = SyntheticProtocolFixtures.CreateMinimalMp4();
        byte[] prefixGap = Enumerable.Repeat((byte)0xA5, options.PrefixGapBytes).ToArray();
        byte[] betweenGap = Enumerable.Repeat((byte)0x5A, options.BetweenGapBytes).ToArray();
        byte[] suffixGap = Enumerable.Repeat((byte)0x3C, options.SuffixGapBytes).ToArray();

        long subimageOffset = checked((long)subimage.Length + betweenGap.Length + lenswatermark.Length + suffixGap.Length + video.Length);
        if (options.SubimageOffsetOverride is long overridden)
        {
            subimageOffset = overridden;
        }
        else
        {
            subimageOffset = checked(subimageOffset + options.SubimageOffsetDelta);
        }
        long lenswatermarkOffset = checked((long)lenswatermark.Length + suffixGap.Length + video.Length);
        string innerXml = BuildInnerXml(subimageOffset, subimage.Length, lenswatermarkOffset,
            lenswatermark.Length, options);
        string xmp = BuildOuterXmp(innerXml, options.WrongNamespace, options.DuplicateOwner, video.Length);
        byte[] jpeg = SyntheticProtocolFixtures.CreateJpegWithXmp(xmp);
        long subimageStart = checked((long)jpeg.Length + prefixGap.Length);
        long lenswatermarkStart = checked(subimageStart + subimage.Length + betweenGap.Length);
        long videoStart = checked(lenswatermarkStart + lenswatermark.Length + suffixGap.Length);

        string path = Path.Combine(directory, "candidate.jpg");
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(jpeg);
            output.Write(prefixGap);
            output.Write(subimage);
            output.Write(betweenGap);
            output.Write(lenswatermark);
            output.Write(suffixGap);
            output.Write(video);
            output.Flush(flushToDisk: true);
        }

        return new Candidate(
            directory,
            path,
            jpeg.Length,
            videoStart,
            subimageStart,
            subimage.Length,
            Hash(subimage),
            lenswatermarkStart,
            lenswatermark.Length,
            Hash(lenswatermark));
    }

    private static string BuildInnerXml(
        long subimageOffset,
        int subimageLength,
        long lenswatermarkOffset,
        int lenswatermarkLength,
        CandidateOptions options)
    {
        if (options.MalformedInnerXml)
        {
            return $"<?xml version='1.0' encoding='UTF-8'?><subimage offset='{subimageOffset}' length='{subimageLength}'/><lenswatermark";
        }

        var elements = new StringBuilder();
        if (!options.OmitSubimage)
        {
            elements.Append($"<subimage offset='{subimageOffset}' length='{subimageLength}' width='16' height='16' paddingx='0' paddingy='0' rotation='0'/>");
        }
        if (!options.OmitLenswatermark)
        {
            elements.Append($"<lenswatermark offset='{lenswatermarkOffset}' length='{lenswatermarkLength}' width='16' height='16' paddingx='0' paddingy='0'/>");
        }
        if (options.IncludeUnexpectedElement)
        {
            elements.Append("<thumbnail offset='1' length='1' width='1' height='1'/>");
        }
        return $"<?xml version='1.0' encoding='UTF-8' standalone='yes' ?>{elements}";
    }

    private static string BuildOuterXmp(string innerXml, bool wrongNamespace, bool duplicateOwner, int videoLength)
    {
        XNamespace xmp = "adobe:ns:meta/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace google = GCameraNamespace;
        XNamespace miCamera = wrongNamespace ? WrongMiCameraNamespace : MiCameraNamespace;

        XElement Description(bool includeGoogleFields) => new(rdf + "Description",
            new XAttribute(rdf + "about", string.Empty),
            new XAttribute(XNamespace.Xmlns + "MiCamera", miCamera.NamespaceName),
            new XAttribute(miCamera + "XMPMeta", innerXml),
            includeGoogleFields ? new XAttribute(XNamespace.Xmlns + "GCamera", google.NamespaceName) : null,
            includeGoogleFields ? new XAttribute(google + "MicroVideo", "1") : null,
            includeGoogleFields ? new XAttribute(google + "MicroVideoVersion", "1") : null,
            includeGoogleFields ? new XAttribute(google + "MicroVideoOffset", "" ) : null);

        XElement primaryDescription = Description(includeGoogleFields: true);
        // Google MicroVideoOffset is the EOF-relative MP4 range length. The XML
        // packet may change size without affecting this suffix length.
        primaryDescription.SetAttributeValue(google + "MicroVideoOffset", videoLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
        XElement rdfElement = new(rdf + "RDF",
            new XAttribute(XNamespace.Xmlns + "rdf", rdf.NamespaceName),
            primaryDescription);
        if (duplicateOwner)
        {
            rdfElement.Add(Description(includeGoogleFields: false));
        }

        return new XElement(xmp + "xmpmeta",
            new XAttribute(XNamespace.Xmlns + "x", xmp.NamespaceName),
            rdfElement).ToString(SaveOptions.DisableFormatting);
    }

    private static void AssertAuxiliary(
        AuxiliaryMediaFacts item,
        string semantic,
        string stableIdentity,
        string relationship,
        AuxiliaryCodec codec,
        long offset,
        long length,
        string sha256)
    {
        Assert.True(item.IsPresent);
        Assert.Equal(semantic, item.Semantic);
        Assert.Equal(stableIdentity, item.StableIdentity);
        Assert.Equal(relationship, item.Relationship);
        Assert.Equal("primary:0", item.OwnerIdentity);
        Assert.Equal(0, item.SourceIndex);
        Assert.Equal(ImageContainer.Jpeg, item.Container);
        Assert.Equal(codec, item.Codec);
        Assert.Equal(AuxiliaryRepresentation.Embedded, item.Representation);
        Assert.Equal(AuxiliaryOwnership.Primary, item.Ownership);
        Assert.Equal(offset, item.ByteOffset);
        Assert.Equal(length, item.ByteLength);
        Assert.Equal(sha256, item.Sha256);
    }

    private static object FactsSnapshot(SourceMediaFacts? facts) => facts is null
        ? new { returned = false }
        : new
        {
            returned = true,
            protocol = facts.Protocol.ToString(),
            primaryImage = new { facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength },
            motionVideo = facts.MotionVideo is null ? null : new { facts.MotionVideo.ByteOffset, facts.MotionVideo.ByteLength },
            auxiliaryItems = facts.AuxiliaryItems.Select(item => new
            {
                item.Semantic,
                item.StableIdentity,
                item.OwnerIdentity,
                item.Relationship,
                item.SourceIndex,
                container = item.Container.ToString(),
                codec = item.Codec.ToString(),
                representation = item.Representation.ToString(),
                ownership = item.Ownership.ToString(),
                item.ByteOffset,
                item.ByteLength,
                item.Sha256
            }).ToArray()
        };

    private static object FileIdentitySnapshot(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return new { path = Path.GetFullPath(path), bytes = stream.Length, sha256 = Convert.ToHexString(sha.ComputeHash(stream)) };
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] CreateMinimalPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGBgAAAABQABpfZFQAAAAABJRU5ErkJggg==");

    private static string RequiredEnvironment(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"Required environment variable '{name}' is missing.");
        return Path.GetFullPath(value);
    }

    private static void WriteEvidence(string fileName, object value)
    {
        string directory = RequiredEnvironment("P7_R1_BX007_EVIDENCE_DIRECTORY");
        string path = Path.Combine(directory, fileName);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, value, EvidenceJsonOptions);
        stream.Flush(flushToDisk: true);
    }

    private static void RemoveCandidate(Candidate candidate)
    {
        if (Directory.Exists(candidate.DirectoryPath)) Directory.Delete(candidate.DirectoryPath, recursive: true);
    }

    private sealed record Candidate(
        string DirectoryPath,
        string Path,
        long JpegEnd,
        long VideoStart,
        long SubimageStart,
        long SubimageLength,
        string SubimageSha256,
        long LenswatermarkStart,
        long LenswatermarkLength,
        string LenswatermarkSha256);

    private sealed record CandidateOptions
    {
        public bool MalformedInnerXml { get; init; }
        public bool OmitSubimage { get; init; }
        public bool OmitLenswatermark { get; init; }
        public bool WrongNamespace { get; init; }
        public bool DuplicateOwner { get; init; }
        public bool IncludeUnexpectedElement { get; init; }
        public bool InvalidSubimage { get; init; }
        public bool InvalidLenswatermarkPng { get; init; }
        public bool TruncatedLenswatermarkPng { get; init; }
        public int PrefixGapBytes { get; init; }
        public int BetweenGapBytes { get; init; }
        public int SuffixGapBytes { get; init; }
        public long SubimageOffsetDelta { get; init; }
        public long? SubimageOffsetOverride { get; init; }
    }
}

// ==================== Merged from Media/P9R8OpaqueCarrierCaptureTests.cs ====================

public sealed class P9R8OpaqueCarrierCaptureTests
{
    [Theory]
    [InlineData("一加.jpg",846375,8275393)]
    [InlineData("一加-改了封面照片.jpg",828956,7939533)]
    [InlineData("oppo.jpg",402,3905023)]
    [Trait("Category","RealSamples")]
    public async Task ExplicitCarrierOutputKeepsWholeRecordBlockAndCreatingHandleIdentity(string name,long size,long videoSize)
    {
        string source=Source(name);string sourceHash=Hash(source);
        using var inspected=await new SourceInspector().InspectWithPlanAsync(source);
        var carrier=Assert.Single(inspected.Facts.PreservationCarriers);
        Assert.Equal("OpaqueCameraRecords",carrier.Semantic);Assert.Equal("primary:0",carrier.OwnerIdentity);
        Assert.Equal("self-relative-record-directory-v1",carrier.Relationship);
        Assert.Equal(size,carrier.SourceLength);Assert.Equal(videoSize,inspected.Facts.MotionVideo!.ByteLength);
        Assert.Equal(24,Marshal.SizeOf<NativeCarrierExtractionOutputV1>());
        Assert.Equal(16,Marshal.OffsetOf<NativeCarrierExtractionOutputV1>(nameof(NativeCarrierExtractionOutputV1.OutputPath)).ToInt32());
        using var folder=new P9TargetTestInputs.Folder(nameof(ExplicitCarrierOutputKeepsWholeRecordBlockAndCreatingHandleIdentity)+size);
        string image=Path.Combine(folder.Path,"image.jpg"),video=Path.Combine(folder.Path,"motion.mp4"),metadata=Path.Combine(folder.Path,"ordinary.bin");
        string? gain=inspected.Facts.GainMap is {IsPresent:true}?Path.Combine(folder.Path,"gain.jpg"):null;
        var auxiliary=Auxiliaries(inspected.Facts,folder.Path);
        using(var attempt=inspected.ExtractionPlan.BeginExtractionAttempt(CancellationToken.None))
        {
            await NativeMediaService.ExtractMediaWithCarrierOutputsAsync(attempt,source,null,image,video,gain,null,auxiliary,[new(0,metadata)],null);
            var expected=new List<NativeMediaService.NativeExtractionOutputBinding>
            {
                new(MediaArtifactKind.PrimaryImage,uint.MaxValue,image),new(MediaArtifactKind.MotionVideo,uint.MaxValue,video),
                new(MediaArtifactKind.MetadataCarrier,0,metadata)
            };
            if(gain is not null)expected.Add(new(MediaArtifactKind.GainMap,uint.MaxValue,gain));
            expected.AddRange(auxiliary.Select(x=>new NativeMediaService.NativeExtractionOutputBinding(MediaArtifactKind.AuxiliaryItem,x.AuxiliaryIndex,x.Path)));
            var receipts=NativeMediaService.CaptureExtractionOutputEvidence(attempt,expected);
            var receipt=Assert.Single(receipts,x=>x.ArtifactRole==MediaArtifactKind.MetadataCarrier);
            Assert.Equal(carrier.SourceSha256,receipt.Sha256);Assert.Equal(carrier.SourceLength,receipt.ByteLength);Assert.Equal(1U,receipt.FileIdentity.LinkCount);
            byte[] original=File.ReadAllBytes(source);
            Assert.Equal(original.AsSpan(checked((int)carrier.SourceOffset),checked((int)carrier.SourceLength)).ToArray(),ReadRetained(metadata));
            var motion=inspected.Facts.MotionVideo;
            Assert.Equal(original.AsSpan(checked((int)motion.ByteOffset),checked((int)motion.ByteLength)).ToArray(),ReadRetained(video));
            Assert.Equal(NativeResult.Ok,NativeMethods.VerifyExtractionOutputs(attempt.ContextLease.Handle,attempt.NativeHandle,attempt.Generation));
            Assert.Equal(NativeResult.Ok,NativeMethods.RollbackExtractionOutputs(attempt.ContextLease.Handle,attempt.NativeHandle,attempt.Generation));
            Assert.Empty(Directory.GetFileSystemEntries(folder.Path));
        }
        Assert.Equal(sourceHash,Hash(source));
    }

    [Theory]
    [InlineData("omitted")]
    [InlineData("invalid-index")]
    [InlineData("duplicate")]
    [InlineData("source-alias")]
    [InlineData("aux-alias")]
    [InlineData("existing")]
    [InlineData("missing-parent")]
    [InlineData("injected-write-after-carrier")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task CarrierCoverageAndTransactionFailuresKeepOriginalAndNoPartialOutputs(string defect)
    {
        string source=Source("一加.jpg"),sourceHash=Hash(source);
        using var inspected=await new SourceInspector().InspectWithPlanAsync(source);
        using var folder=new P9TargetTestInputs.Folder(nameof(CarrierCoverageAndTransactionFailuresKeepOriginalAndNoPartialOutputs)+defect);
        string metadata=Path.Combine(folder.Path,"ordinary.bin"),image=Path.Combine(folder.Path,"image.jpg"),video=Path.Combine(folder.Path,"motion.mp4"),gain=Path.Combine(folder.Path,"gain.jpg");
        var outputs=new List<NativeMediaService.NativeCarrierOutputBinding>{new(0,metadata)};
        if(defect=="omitted")outputs.Clear();
        if(defect=="invalid-index")outputs[0]=new(1,metadata);
        if(defect=="duplicate")outputs.Add(new(0,Path.Combine(folder.Path,"duplicate.bin")));
        if(defect=="source-alias")outputs[0]=new(0,source);
        if(defect=="aux-alias")outputs[0]=new(0,gain);
        if(defect=="existing")File.WriteAllText(metadata,"keep existing file");
        if(defect=="missing-parent")image=Path.Combine(folder.Path,"missing-parent","image.jpg");
        using(var attempt=inspected.ExtractionPlan.BeginExtractionAttempt(CancellationToken.None))
        {
            Action<NativeContext>? configure=defect=="injected-write-after-carrier"
                ?ctx=>TestNativeHarness.SetExtractorFault(ctx,NativeExtractorFault.WriteFail,targetArtifact:0,triggerAfterBytes:0):null;
            var error=await Record.ExceptionAsync(()=>NativeMediaService.ExtractMediaWithCarrierOutputsAsync(attempt,source,null,image,video,gain,null,[],outputs,configure));
            if(defect!="omitted") {
                Assert.NotNull(error);
            }
            if(defect is "invalid-index" or "duplicate")Assert.Contains("[AuthorityViolation]",error.Message);
            if(defect=="injected-write-after-carrier")
            {
                // Aligned with cb1235df (NativeContext.cs:254-267): native extraction failures now surface
                // as typed ExtractionException with Category rather than an inline "[OutputWriteFailed]" prefix.
                var extractionError=Assert.IsType<ExtractionException>(error);
                Assert.Equal(ExtractionFailureCategory.OutputWriteFailed,extractionError.Category);
            }
        }
        if(defect=="existing")
        {
            Assert.Equal(metadata,Assert.Single(Directory.GetFileSystemEntries(folder.Path)));Assert.Equal("keep existing file",File.ReadAllText(metadata));
        }
        else if (defect != "omitted") Assert.Empty(Directory.GetFileSystemEntries(folder.Path));
        Assert.Equal(sourceHash,Hash(source));
    }

    [Fact]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task SourceChangeAfterInspectionCannotAuthorizeCarrierCapture()
    {
        using var folder=new P9TargetTestInputs.Folder(nameof(SourceChangeAfterInspectionCannotAuthorizeCarrierCapture));
        string source=Path.Combine(folder.Path,"source.jpg");File.Copy(Source("一加.jpg"),source);
        using var inspected=await new SourceInspector().InspectWithPlanAsync(source);
        using(var stream=new FileStream(source,FileMode.Append,FileAccess.Write))stream.WriteByte(0x51);
        string changed=Hash(source);
        using(var attempt=inspected.ExtractionPlan.BeginExtractionAttempt(CancellationToken.None))
        {
            var error=await Record.ExceptionAsync(()=>NativeMediaService.ExtractMediaWithCarrierOutputsAsync(attempt,source,null,
                Path.Combine(folder.Path,"image.jpg"),Path.Combine(folder.Path,"motion.mp4"),Path.Combine(folder.Path,"gain.jpg"),null,[],
                [new(0,Path.Combine(folder.Path,"ordinary.bin"))],null));
            Assert.NotNull(error);Assert.Contains("[SourceChanged]",error.Message);
        }
        Assert.Equal(source,Assert.Single(Directory.GetFileSystemEntries(folder.Path)));Assert.Equal(changed,Hash(source));
    }
    [Theory]
    [InlineData("version")]
    [InlineData("size")]
    [InlineData("reserved")]
    [InlineData("null-pointer")]
    [InlineData("count-overflow")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task MalformedAdditiveTransportCannotCreateOutputs(string defect)
    {
        string source=Source("一加.jpg"),hash=Hash(source);
        using var inspected=await new SourceInspector().InspectWithPlanAsync(source);
        using var folder=new P9TargetTestInputs.Folder(nameof(MalformedAdditiveTransportCannotCreateOutputs)+defect);
        using(var attempt=inspected.ExtractionPlan.BeginExtractionAttempt())
        {
            var result=BadTransport(attempt,source,folder.Path,defect);
            Assert.Equal(NativeResult.AuthorityViolation,result);
            Assert.Contains("[AuthorityViolation]",attempt.Context.GetLastError());
        }
        Assert.Empty(Directory.GetFileSystemEntries(folder.Path));Assert.Equal(hash,Hash(source));
    }
    private static unsafe NativeResult BadTransport(ExtractionPlanAttempt attempt,string source,string folder,string defect)
    {
        nint path=Marshal.StringToCoTaskMemUTF8(Path.Combine(folder,"ordinary.bin"));
        try
        {
            var descriptor=new NativeCarrierExtractionOutputV1{StructSize=24,Version=1,OutputPath=path};
            if(defect=="size")descriptor.StructSize=23;
            if(defect=="version")descriptor.Version=2;
            if(defect=="reserved")descriptor.Reserved=1;
            return NativeMethods.ExtractMediaWithPlanOutputsV3(attempt.ContextLease.Handle,attempt.NativeHandle,source,null,
                Path.Combine(folder,"image.jpg"),Path.Combine(folder,"motion.mp4"),Path.Combine(folder,"gain.jpg"),null,null,0,
                defect=="null-pointer"?null:&descriptor,defect=="count-overflow"?9U:1U);
        }
        finally{Marshal.FreeCoTaskMem(path);}
    }
    private static NativeMediaService.NativeAuxiliaryOutputBinding[] Auxiliaries(SourceMediaFacts facts,string folder)=>
        facts.AuxiliaryItems.Select((item,index)=>(item,index)).Where(x=>x.item.IsPresent&&x.item.Representation==AuxiliaryRepresentation.Materialized&&
            !(facts.GainMap is {IsPresent:true} gain&&gain.AuxiliaryIndex==(uint)x.index))
            .Select(x=>new NativeMediaService.NativeAuxiliaryOutputBinding((uint)x.index,Path.Combine(folder,$"aux-{x.index}.jpg"))).ToArray();
    private static string Source(string name){string path=TestSampleResolver.ResolveSample(name);Assert.True(File.Exists(path),"Required cached original missing");return path;}
    private static string Hash(string path){using var stream=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(stream));}
    private static byte[] ReadRetained(string path){using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);byte[] b=new byte[checked((int)stream.Length)];stream.ReadExactly(b);return b;}
}

// ==================== Merged from Media/P9R8OpaqueSourceProtectionTests.cs ====================

public sealed class P9R8OpaqueSourceProtectionTests
{
    [Theory]
    [InlineData("一加.jpg",846375)]
    [InlineData("一加-改了封面照片.jpg",801)]
    [InlineData("oppo.jpg",402)]
    [Trait("Category","RealSamples")]
    public async Task OldExtractionCannotDiscardUnrepresentedOrdinaryTrailer(string name,long tailLength)
    {
        string source=TestSampleResolver.ResolveSample(name);
        Assert.True(File.Exists(source),"Required original cached source missing");
        string hash=Hash(source);
        using var inspected=await new SourceInspector().InspectWithPlanAsync(source);
        Assert.Equal(SourceProtocol.OppoLivePhoto,inspected.Facts.Protocol);
        Assert.Equal(tailLength,inspected.Facts.ProtocolTailLength);
        using var folder=new P9TargetTestInputs.Folder(nameof(OldExtractionCannotDiscardUnrepresentedOrdinaryTrailer)+tailLength);
        string image=Path.Combine(folder.Path,"image.jpg"),video=Path.Combine(folder.Path,"motion.mp4"),gain=Path.Combine(folder.Path,"gain.jpg");
        var auxiliary=inspected.Facts.AuxiliaryItems.Select((item,index)=>(item,index))
            .Where(row=>row.item.IsPresent&&row.item.Representation==AuxiliaryRepresentation.Materialized&&
                !(inspected.Facts.GainMap is {IsPresent:true} gm&&gm.AuxiliaryIndex==(uint)row.index))
            .Select(row=>new NativeMediaService.NativeAuxiliaryOutputBinding((uint)row.index,Path.Combine(folder.Path,$"aux-{row.index}.jpg"))).ToArray();
        Exception? error;
        using(var attempt=inspected.ExtractionPlan.BeginExtractionAttempt(CancellationToken.None))
            error=await Record.ExceptionAsync(()=>NativeMediaService.ExtractMediaAsync(attempt,source,null,image,video,gain,auxiliary,null,null));
        Assert.NotNull(error);Assert.Contains("no authorized preservation handoff",error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(folder.Path));Assert.Equal(hash,Hash(source));
        var replay=await Record.ExceptionAsync(()=>NativeMediaService.ExtractMediaAsync(inspected.ExtractionPlan,source,null,image,video,gain));
        Assert.NotNull(replay);Assert.Empty(Directory.GetFileSystemEntries(folder.Path));Assert.Equal(hash,Hash(source));
    }
    private static string Hash(string path){using var stream=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(stream));}
}

// ==================== Merged from Media/P9R8OrdinaryMetadataNeutralTests.cs ====================

public sealed class P9R8OrdinaryMetadataNeutralTests
{
    [Theory]
    [InlineData("一加.jpg",846375)]
    [InlineData("一加-改了封面照片.jpg",828956)]
    [InlineData("oppo.jpg",402)]
    [Trait("Category","RealSamples")]
    public async Task NeutralCarriesExactOrdinaryRecordsAsSeparateSemanticAndOwnedArtifact(string name,long expectedLength)
    {
        string source=Source(name);byte[] original=File.ReadAllBytes(source);string hash=Hash(original);
        using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,null,workspace,null,PreservationPolicy.Strict);
        var carrier=Assert.Single(bundle.PreservationCarriers,c=>c.Semantic==OrdinaryMetadataPreservation.Semantic);
        var artifact=await OrdinaryMetadataPreservation.VerifyAsync(carrier,CancellationToken.None);
        Assert.Equal(expectedLength,artifact.ByteLength);
        byte[] expected=original.AsSpan(checked((int)carrier.SourceOffset),checked((int)carrier.SourceLength)).ToArray();
        Assert.Equal(expected,File.ReadAllBytes(artifact.Path));Assert.Equal(Hash(expected),carrier.SourceSha256);
        var row=Assert.Single(bundle.Manifest,x=>x.Role=="OrdinaryMetadata");
        Assert.Equal(artifact.Path,row.Path);Assert.Equal(carrier.SourceSha256,row.Sha256);Assert.Equal(artifact.ByteLength,row.ByteLength);
        Assert.Equal(carrier.StableIdentity,row.StableIdentity);Assert.Equal("primary:0",row.OwnerIdentity);
        Assert.Equal(NeutralAuxiliaryRepresentation.Materialized,row.SemanticRepresentation);Assert.Null(row.OwnerByteOffset);
        var semantic=Assert.Single(bundle.Semantics.OrdinaryMetadata);
        Assert.Equal(row.Sha256,semantic.Sha256);Assert.Equal(row.ByteLength,semantic.ByteLength);Assert.Equal(row.Relationship,semantic.Relationship);
        Assert.Equal(NeutralEvidenceState.VerifiedPreserved,semantic.EvidenceState);
        var preservation=Assert.Single(bundle.Semantics.Preservation.OrdinaryMetadata);
        Assert.Equal(row.StableIdentity,preservation.SemanticIdentity);Assert.Equal(PreservationOutcome.Preserved,preservation.Outcome);
        Assert.DoesNotContain(bundle.Semantics.AuxiliaryMedia,x=>x.Semantic==carrier.Semantic);
        Assert.DoesNotContain(bundle.AuxiliaryMedia,x=>x.Semantic==carrier.Semantic);
        Assert.Equal(hash,Hash(File.ReadAllBytes(source)));
    }

    [Theory]
    [InlineData("tamper")]
    [InlineData("replacement")]
    [InlineData("missing-artifact")]
    [InlineData("wrong-owner")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task OrdinaryCarrierRequiresActualUnchangedOwnedBytes(string defect)
    {
        string source=Source("oppo.jpg");string hash=Hash(File.ReadAllBytes(source));
        using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,null,workspace,null,PreservationPolicy.Strict);
        var carrier=Assert.Single(bundle.PreservationCarriers);var artifact=Assert.IsType<MediaArtifact>(carrier.MaterializedArtifact);
        byte[] original=File.ReadAllBytes(artifact.Path);string saved=artifact.Path+".retained";
        try
        {
            if(defect=="tamper"){byte[] changed=(byte[])original.Clone();changed[0]^=1;File.WriteAllBytes(artifact.Path,changed);}
            if(defect=="replacement"){File.Move(artifact.Path,saved);File.WriteAllBytes(artifact.Path,original);}
            if(defect=="missing-artifact")carrier=carrier with{MaterializedArtifact=null};
            if(defect=="wrong-owner")carrier=carrier with{OwnerIdentity="primary:9"};
            await Assert.ThrowsAsync<InvalidDataException>(()=>OrdinaryMetadataPreservation.VerifyAsync(carrier,CancellationToken.None));
        }
        finally
        {
            if(defect=="tamper")File.WriteAllBytes(artifact.Path,original);
            if(defect=="replacement"){File.Delete(artifact.Path);File.Move(saved,artifact.Path);}
        }
        Assert.Equal(hash,Hash(File.ReadAllBytes(source)));
    }
    [Theory]
    [InlineData("write")]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("namespace")]
    [Trait("Category","RealSamples")]
    public async Task FinalNativeObservationKeepsOrdinaryCarrierUnwritableAndUnreplaceable(string attack)
    {
        using var workspace=new MediaWorkspace();var cleaner=new CapturingCleaner();var probe=new AttackingProbe(cleaner,workspace,attack);
        var bundle=await new NeutralMediaService(cleaner:cleaner,videoConverter:probe)
            .CreateNeutralBundleAsync(Source("oppo.jpg"),null,workspace,null,PreservationPolicy.Strict);
        Assert.True(probe.Attempted);Assert.True(probe.Blocked);
        await OrdinaryMetadataPreservation.VerifyAsync(Assert.Single(bundle.PreservationCarriers),CancellationToken.None);
    }
    [Fact]
    [Trait("Category","RealSamples")]
    public async Task CarrierFinalObservationRejectsExistingWriterAndReleasesPartialLeases()
    {
        using var workspace=new MediaWorkspace();var cleaner=new CapturingCleaner(true);
        try
        {
            await Assert.ThrowsAsync<IOException>(()=>new NeutralMediaService(cleaner:cleaner)
                .CreateNeutralBundleAsync(Source("oppo.jpg"),null,workspace,null,PreservationPolicy.Strict));
            Assert.NotNull(cleaner.Carrier);
            await Assert.ThrowsAsync<IOException>(()=>OrdinaryMetadataPreservation.VerifyAsync(cleaner.Carrier!,CancellationToken.None));
        }
        finally{cleaner.Writer?.Dispose();}
        await OrdinaryMetadataPreservation.VerifyAsync(cleaner.Carrier!,CancellationToken.None);
        using var exclusive=File.Open(cleaner.Carrier!.MaterializedArtifact!.Path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
    }
    private sealed class CapturingCleaner(bool keepWriter=false):ISourceProtocolCleaner
    {
        internal PreservationCarrier? Carrier {get;private set;}
        internal FileStream? Writer {get;private set;}
        public async Task<ProtocolCleanResult> CleanAsync(ProtocolCleanRequest request,IMediaWorkspace workspace,CancellationToken token=default)
        {
            var result=await new SourceProtocolCleaner().CleanAsync(request,workspace,token);
            Carrier=Assert.Single(result.PreservationCarriers);
            if(keepWriter)Writer=File.Open(Carrier.MaterializedArtifact!.Path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);
            return result;
        }
    }
    private sealed class AttackingProbe(CapturingCleaner cleaner,IMediaWorkspace workspace,string attack):IVideoConverter
    {
        internal bool Attempted {get;private set;}internal bool Blocked {get;private set;}
        private readonly VideoConverter inner=new();
        public Task<VideoConversionResult> ConvertAsync(VideoConversionRequest request,CancellationToken token=default)=>inner.ConvertAsync(request,token);
        public async Task<VideoFacts> ProbeAsync(string path,CancellationToken token=default)
        {
            Attempted=true;string metadata=cleaner.Carrier!.MaterializedArtifact!.Path;
            try
            {
                switch(attack)
                {
                    case "write":using(File.Open(metadata,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete)){}break;
                    case "delete":File.Delete(metadata);break;
                    case "rename":File.Move(metadata,metadata+".foreign");break;
                    case "namespace":Directory.Move(workspace.RootDirectory,workspace.RootDirectory+"-foreign");break;
                    default:throw new ArgumentOutOfRangeException(nameof(attack));
                }
            }
            catch(IOException){Blocked=true;}
            return await inner.ProbeAsync(path,token);
        }
    }
    private static string Source(string name){string path=TestSampleResolver.ResolveSample(name);Assert.True(File.Exists(path),"Required cached original missing");return path;}
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
}

// ==================== Merged from Media/P9R8OrdinaryMetadataTargetTests.cs ====================

public sealed class P9R8OrdinaryMetadataTargetTests
{
    [Fact]
    public void AdditiveOrdinaryMetadataAbiHasExplicitLayouts()
    {
        Assert.Equal(1520,Marshal.SizeOf<NativeTargetOrdinaryMetadataV1>());
        Assert.Equal(408,Marshal.OffsetOf<NativeTargetOrdinaryMetadataV1>(nameof(NativeTargetOrdinaryMetadataV1.Materialized)).ToInt32());
        Assert.Equal(1304,Marshal.SizeOf<NativeTargetWriterRequestV4>());
        Assert.Equal(1288,Marshal.OffsetOf<NativeTargetWriterRequestV4>(nameof(NativeTargetWriterRequestV4.Metadata)).ToInt32());
        Assert.Equal(64,Marshal.SizeOf<NativeTargetOrdinaryMetadataExpectationV1>());
        Assert.Equal(208,Marshal.SizeOf<NativeTargetValidationRequestV4>());
        Assert.Equal(56,Marshal.SizeOf<NativeTargetOrdinaryMetadataObservedV1>());
        Assert.Equal(408,Marshal.SizeOf<NativeTargetValidationResultV3>());
    }

    [Theory]
    [InlineData("oppo.jpg",OutputMediaFormat.JpegMp4)]
    [InlineData("oppo.jpg",OutputMediaFormat.JpegMov)]
    [InlineData("一加.jpg",OutputMediaFormat.JpegMp4)]
    [InlineData("一加.jpg",OutputMediaFormat.JpegMov)]
    [InlineData("一加-改了封面照片.jpg",OutputMediaFormat.JpegMp4)]
    [InlineData("一加-改了封面照片.jpg",OutputMediaFormat.JpegMov)]
    [Trait("Category","RealSamples")]
    public async Task SharedProductPathPublishesActualOrdinaryRecordsWithFreshV4Validation(string name,OutputMediaFormat format)
    {
        string source=Source(name),sourceHash=Hash(source);
        using var folder=new P9TargetTestInputs.Folder(nameof(SharedProductPathPublishesActualOrdinaryRecordsWithFreshV4Validation)+name+format);
        var result=await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(source,"","target",1,new LivePhotoMergeRunOptions
        {
            OutputDirectory=folder.Path,OutputProfile=OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2,format),
            // MOV preparation uses the existing compatible encoder. This test
            // verifies exact ordinary records, independently of video reencoding.
            StructuredOptions=new(){PreservationPolicy=format == OutputMediaFormat.JpegMov ? PreservationPolicy.BestEffort : PreservationPolicy.Strict}
        },CancellationToken.None);
        Assert.True(result.IsSuccess,result.Details);var output=Assert.Single(result.CommittedOutputs);
        Assert.Equal(Hash(output.Path),output.Sha256);Assert.Equal(new FileInfo(output.Path).Length,output.ByteLength);
        var row=Assert.Single(result.PreparationManifest,x=>x.Role=="OrdinaryMetadata");
        var semantics=Assert.IsType<NeutralMediaSemantics>(result.PreparationSemantics);
        Assert.Equal(row.Sha256,Assert.Single(semantics.OrdinaryMetadata).Sha256);
        var expected=new TargetValidationExpectations(2,(uint)format,(uint)semantics.MotionVideo!.VideoCodec,semantics.Timing.CoverTimestampUs)
        {
            UseV2=true,TargetVersion=1,
            OrdinaryMetadata=[new((ulong)row.ByteLength,row.Sha256,1)],
            Auxiliaries=result.PreparationManifest.Where(x=>x.Role is "GainMap" or "Auxiliary")
                .Select(x=>new TargetAuxiliaryExpectation(x.Semantic=="GainMap"?1U:x.Semantic=="Original"?2U:throw new InvalidDataException("Unexpected fixture auxiliary"),(uint)x.ImageContainer,(ulong)x.ByteLength,x.Sha256)).ToArray()
        };
        using var reader=File.OpenRead(output.Path);var report=NativeTargetValidator.Observe(reader,expected,CancellationToken.None);
        NativeTargetValidator.RequirePass(report,expected);var actual=Assert.IsType<NativeTargetValidationResultV3>(report.ObservedV3);
        Assert.Equal(1U,actual.MetadataPreservationStatus);Assert.Equal(1U,actual.MetadataCount);
        Assert.Equal(row.Sha256,actual.Metadata.GetSha256());Assert.Equal((ulong)row.ByteLength,actual.Metadata.ByteLength);
        Assert.Equal(0U,report.Observed.PreservationStatus);Assert.Equal(0U,report.Observed.DeviceStatus);
        Assert.Equal(sourceHash,Hash(source));Assert.Single(Directory.GetFiles(folder.Path));
        // Metadata proof cannot be dropped or forged while retaining a green
        // generic target/media result.
        Assert.Throws<TargetValidationException>(()=>NativeTargetValidator.RequirePass(report with{ObservedV3=null},expected));
        var broken=actual;broken.MetadataPreservationStatus=0;
        Assert.Throws<TargetValidationException>(()=>NativeTargetValidator.RequirePass(report with{ObservedV3=broken},expected));
        broken=actual;broken.Metadata.OwnerIndex=1;
        Assert.Throws<TargetValidationException>(()=>NativeTargetValidator.RequirePass(report with{ObservedV3=broken},expected));
        Assert.Throws<TargetValidationException>(()=>NativeTargetValidator.RequirePass(report,expected with{OrdinaryMetadata=[]}));
    }
    [Theory]
    [InlineData("size")]
    [InlineData("version")]
    [InlineData("flags")]
    [InlineData("owner")]
    [InlineData("kind")]
    [InlineData("relationship")]
    [InlineData("artifact-role")]
    [InlineData("artifact-container")]
    [InlineData("artifact-hash")]
    [InlineData("metadata-count")]
    [InlineData("metadata-pointer")]
    [InlineData("outer-reserved")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task PublicWriterV4RejectsMalformedOwnershipAndTransportBeforeStaging(string defect)
    {
        using var workspace=new MediaWorkspace();
        var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(Source("oppo.jpg"),null,workspace,null,PreservationPolicy.Strict);
        using var folder=new P9TargetTestInputs.Folder(nameof(PublicWriterV4RejectsMalformedOwnershipAndTransportBeforeStaging)+defect);
        using var context=NativeContext.Create();
        var result=PrepareMalformed(context,bundle,folder.Path,defect,out var plan);
        try{Assert.NotEqual(NativeResult.Ok,result);Assert.Equal(nint.Zero,plan);Assert.Empty(Directory.GetFileSystemEntries(folder.Path));}
        finally{if(plan!=0)NativeMethods.TargetWriterRelease(context.Handle,plan);}
    }
    private static unsafe NativeResult PrepareMalformed(NativeContext context,LivePhotoBox.Protocols.Cleaning.NeutralMediaBundle bundle,string folder,string defect,out nint plan)
    {
        NativeTargetWriterArtifactV1* artifacts=stackalloc NativeTargetWriterArtifactV1[2];
        artifacts[0]=Artifact(bundle.PrimaryImage,0);artifacts[1]=Artifact(bundle.MotionVideo!,1);
        var request=new NativeTargetWriterRequestV1{StructSize=1080,Version=1,TargetProfile=2,TargetVersion=1,MediaFormat=0,ArtifactCount=2,Artifacts=(nint)artifacts,
            CoverTimestampPresent=1,CoverTimestampUs=bundle.Semantics.Timing.CoverTimestampUs!.Value};
        Text(folder,request.StagingDirectoryUtf8,1024);
        var v2=new NativeTargetWriterRequestV2{StructSize=1248,Version=2,Base=request};Text("primary:0",v2.PrimaryIdentity,128);
        var row=Assert.Single(bundle.Manifest,x=>x.Role=="OrdinaryMetadata");var carrier=Assert.Single(bundle.PreservationCarriers);
        var metadata=new NativeTargetOrdinaryMetadataV1{StructSize=1520,Version=1,Kind=1,Materialized=Artifact(carrier.MaterializedArtifact!,5)};
        Text(row.StableIdentity,metadata.StableIdentity,128);Text("primary:0",metadata.OwnerIdentity,128);
        Text("OpaqueCameraRecords",metadata.Semantic,32);Text("self-relative-record-directory-v1",metadata.Relationship,96);
        if(defect=="size")metadata.StructSize--;
        if(defect=="version")metadata.Version=2;
        if(defect=="flags")metadata.Flags=1;
        if(defect=="owner")metadata.OwnerIndex=1;
        if(defect=="kind")metadata.Kind=2;
        if(defect=="relationship")Text("unowned-records",metadata.Relationship,96);
        if(defect=="artifact-role")metadata.Materialized.Role=0;
        if(defect=="artifact-container")metadata.Materialized.Container=1;
        if(defect=="artifact-hash")metadata.Materialized.Sha256[0]^=1;
        var v4=new NativeTargetWriterRequestV4{StructSize=1304,Version=4,Base=new NativeTargetWriterRequestV3{StructSize=1272,Version=3,Base=v2},MetadataCount=1,Metadata=(nint)(&metadata)};
        if(defect=="metadata-count")v4.MetadataCount=0;
        if(defect=="metadata-pointer")v4.Metadata=0;
        if(defect=="outer-reserved")v4.Reserved=1;
        return NativeMethods.TargetWriterPrepareV4(context.Handle,&v4,out plan);
    }
    private static unsafe NativeTargetWriterArtifactV1 Artifact(MediaArtifact artifact,uint role)
    {
        var identity=artifact.FileIdentity!;
        var result=new NativeTargetWriterArtifactV1{StructSize=1112,Version=1,Role=role,Container=role==0?(uint)artifact.ImageContainer:role==1?(uint)artifact.VideoContainer:0,
            VideoCodec=role==1?(uint)artifact.VideoCodec:0,ExpectedIdentity=new NativeFileIdentity{
                VolumeSerial=identity.VolumeSerialNumber,FileIndex=identity.FileIndex,FileSize=(ulong)artifact.ByteLength,LinkCount=identity.LinkCount}};
        byte[] hash=Convert.FromHexString(artifact.Sha256!);for(int i=0;i<32;i++)result.Sha256[i]=hash[i];Text(artifact.Path,result.PathUtf8,1024);return result;
    }
    [Theory]
    [InlineData("missing-capsule")]
    [InlineData("wrong-hash")]
    [InlineData("early-rule")]
    [InlineData("late-media")]
    [Trait("Category","RealSamplesAndDerived")]
    public async Task ActualNativeV4RejectionNeverPublishesPartialOrdinaryPreservationProof(string defect)
    {
        string source=Source(defect=="missing-capsule"?"小米.jpg":"oppo.jpg");
        using var folder=new TestFixtureWorkspace();
        var result=await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(source,"","target",1,new LivePhotoMergeRunOptions
        {OutputDirectory=folder.RootDirectory,OutputProfile=OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2,OutputMediaFormat.JpegMp4),StructuredOptions=new(){PreservationPolicy=PreservationPolicy.Strict}},CancellationToken.None);
        if (defect == "missing-capsule")
        {
            Assert.Equal(ProductCompletionKind.CompatibleCompleted, result.CompletionKind);
            Assert.Equal(ProductOperationStatus.Warning, result.Status);
            Assert.Null(result.SourceActionGuard);
            Assert.NotEmpty(result.Warnings);
        }
        else Assert.True(result.IsSuccess,result.Details);
        string path=Assert.Single(result.CommittedOutputs).Path;
        var semantics=Assert.IsType<NeutralMediaSemantics>(result.PreparationSemantics);
        var row=result.PreparationManifest.SingleOrDefault(x=>x.Role=="OrdinaryMetadata");
        string expectedHash=row?.Sha256??"BAA1EDB00F0158B4BDB43CE0F9A5BA6655AA799209D34A53E91BD240E1DF4BA2";
        if(defect=="wrong-hash")expectedHash=new string('1',64);
        var expected=new TargetValidationExpectations(2,defect=="early-rule"?255U:0U,(uint)semantics.MotionVideo!.VideoCodec,semantics.Timing.CoverTimestampUs)
        {
            UseV2=true,OrdinaryMetadata=[new((ulong)(row?.ByteLength??402),expectedHash,1)],
            Auxiliaries=result.PreparationManifest.Where(x=>x.Role is "GainMap" or "Auxiliary")
                .Select(x=>new TargetAuxiliaryExpectation(x.Semantic=="GainMap"?1U:2U,(uint)x.ImageContainer,(ulong)x.ByteLength,x.Sha256)).ToArray()
        };
        if(defect=="late-media")
        {
            TargetValidationReport valid;using(var input=File.OpenRead(path))valid=NativeTargetValidator.Observe(input,expected,CancellationToken.None);
            NativeTargetValidator.RequirePass(valid,expected);byte[] bytes=File.ReadAllBytes(path);
            int at=checked((int)valid.Observed.VideoOffset);Assert.Equal("ftyp",System.Text.Encoding.ASCII.GetString(bytes,at+4,4));
            System.Text.Encoding.ASCII.GetBytes("zzzz").CopyTo(bytes,at+4);File.WriteAllBytes(path,bytes);
        }
        using var reader=File.OpenRead(path);var failed=NativeTargetValidator.Observe(reader,expected,CancellationToken.None);
        Assert.False(failed.CanPublish);Assert.Throws<TargetValidationException>(()=>NativeTargetValidator.RequirePass(failed,expected));
        var observed=Assert.IsType<NativeTargetValidationResultV3>(failed.ObservedV3);
        Assert.Equal(0U,observed.MetadataPreservationStatus);Assert.Equal(0U,observed.MetadataCount);Assert.Equal(0U,observed.Metadata.Kind);
        Assert.Equal(0UL,observed.Metadata.ByteLength);Assert.Equal(0U,observed.Metadata.ChunkCount);Assert.Equal(new string('0',64),observed.Metadata.GetSha256());
    }
    private static unsafe void Text(string value,byte* destination,int capacity){new Span<byte>(destination,capacity).Clear();byte[] b=System.Text.Encoding.UTF8.GetBytes(value);Assert.InRange(b.Length,1,capacity-1);b.CopyTo(new Span<byte>(destination,capacity));}
    private static string Source(string name){string path=TestSampleResolver.ResolveSample(name);Assert.True(File.Exists(path),"Required cached original missing");return path;}
    private static string Hash(string path){using var stream=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(stream));}
}

// ==================== Merged from Media/P9R8OriginalFileResourceTests.cs ====================

public sealed class P9R8OriginalFileResourceTests
{
    [Fact]
    [Trait("Category","RealSamples")]
    public async Task WholeHistoricalOriginalSurvivesHeifWriterAndAuthorizedExtraction()
    {
        string source=TestSampleResolver.ResolveSample("一加-改了封面照片.jpg");
        Assert.True(File.Exists(source),"Required edited Original real sample is missing.");
        string initial=Hash(source);
        var inspector=new SourceInspector();
        using var inspectedSource=await inspector.InspectWithPlanAsync(source);
        var original=Assert.Single(inspectedSource.Facts.AuxiliaryItems,x=>x.Semantic=="Original");
        byte[] sourceBytes=await File.ReadAllBytesAsync(source);
        byte[] expected=sourceBytes.AsSpan(checked((int)original.ByteOffset),checked((int)original.ByteLength)).ToArray();
        Assert.Equal(original.Sha256,Convert.ToHexString(SHA256.HashData(expected)));
        using var folder=new P9TargetTestInputs.Folder(nameof(WholeHistoricalOriginalSurvivesHeifWriterAndAuthorizedExtraction));
        var outcome=await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(source,"","target",1,new LivePhotoMergeRunOptions
        {
            OutputDirectory=folder.Path,OutputProfile=OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2,OutputMediaFormat.HeicMov),
            StructuredOptions=new(){PreservationPolicy=PreservationPolicy.Strict}
        },CancellationToken.None);
        Assert.True(outcome.IsSuccess,outcome.Details);
        var output=Assert.Single(outcome.CommittedOutputs);Assert.Equal(output.Sha256,Hash(output.Path));
        using var inspected=await inspector.InspectWithPlanAsync(output.Path);
        Assert.Equal(2,inspected.Facts.AuxiliaryItems.Count);
        var stored=Assert.Single(inspected.Facts.AuxiliaryItems,x=>x.Semantic=="Original");
        Assert.Equal("uri ",stored.ItemType);Assert.True(stored.GraphComplete);
        Assert.Equal(ImageContainer.Jpeg,stored.Container);Assert.Equal(AuxiliaryCodec.Jpeg,stored.Codec);
        Assert.Equal("primary:0",stored.OwnerIdentity);Assert.Equal("Original",stored.Relationship);
        Assert.Equal(original.ByteLength,stored.ByteLength);Assert.Equal(original.Sha256,stored.Sha256);
        using var workspace=new MediaWorkspace();
        var extracted=await new SourceExtractor().ExtractAsync(inspected.ExtractionPlan,output.Path,null,workspace);
        var descriptor=Assert.Single(extracted.AuxiliaryMedia,x=>x.Semantic=="Original");
        Assert.Equal(AuxiliaryRepresentation.Embedded,descriptor.Representation);
        Assert.Null(descriptor.MaterializedArtifact);
        Assert.Equal(stored.ByteOffset,descriptor.SourceOffset);Assert.Equal(stored.ByteLength,descriptor.SourceLength);
        Assert.Equal(stored.Sha256,descriptor.SourceSha256);
        byte[] extractedOwner=await File.ReadAllBytesAsync(extracted.PrimaryImage.Path);
        Assert.Equal(expected,extractedOwner.AsSpan(checked((int)descriptor.SourceOffset),checked((int)descriptor.SourceLength)).ToArray());
        Assert.Equal(initial,Hash(source));Assert.Equal(output.Sha256,Hash(output.Path));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    private static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}

// ==================== Merged from Media/P9R8SourceNeutralCoverageTests.cs ====================

public sealed class P9R8SourceNeutralCoverageTests
{
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("红米老款-GV1.JPG", null)]
    [InlineData("小米.jpg", null)]
    [InlineData("oppo.jpg", null)]
    [InlineData("vivo.jpg", null)]
    [InlineData("三星.jpg", null)]
    [InlineData("三星.heic", null)]
    [InlineData("一加.jpg", null)]
    [InlineData("一加-改了封面照片.jpg", null)]
    [InlineData("华为-Mate80.jpg", null)]
    [InlineData("华为Mate80.heic", null)]
    [InlineData("荣耀.jpg", null)]
    [InlineData("vivo双文件.jpg", "vivo双文件.mp4")]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV")]
    [InlineData("苹果双文件.HEIC", "苹果双文件.MOV")]
    public async Task EveryRealSourceStillCreatesNeutralWithoutChangingOriginal(string primaryName, string? companionName)
    {
        string primary = Cached(primaryName); string? companion = companionName is null ? null : Cached(companionName);
        string imageHash = Hash(primary);
        string? companionHash = companion is null ? null : Hash(companion);
        using var workspace = new MediaWorkspace();
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(primary, companion, workspace, null, PreservationPolicy.BestEffort);
        Assert.NotNull(bundle.PrimaryImage); Assert.NotNull(bundle.MotionVideo);
        Assert.True(File.Exists(bundle.PrimaryImage.Path)); Assert.True(File.Exists(bundle.MotionVideo.Path));
        Assert.NotEmpty(bundle.Manifest);
        Assert.All(bundle.Manifest, artifact => Assert.True(File.Exists(artifact.Path), "Missing declared artifact: " + artifact.Path));
        Assert.Equal(imageHash, Hash(primary));
        if (companion is not null) Assert.Equal(companionHash, Hash(companion));
        PersistSnapshot(bundle, primaryName);
    }
    private static void PersistSnapshot(NeutralMediaBundle bundle, string name)
    {
        string? root = Environment.GetEnvironmentVariable("LPB_P9R8_NEUTRAL_SNAPSHOT_ROOT");
        if (string.IsNullOrEmpty(root)) return;
        string destination = Path.Combine(root, name);
        if (Directory.Exists(destination)) throw new IOException("Snapshot is create-only: " + destination);
        Directory.CreateDirectory(destination);
        var assets = new List<object>();
        foreach (string path in bundle.Manifest.Select(a => a.Path).Concat(new[] { bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, bundle.GainMap?.Path })
            .Concat(bundle.AuxiliaryMedia.Select(a => a.MaterializedArtifact?.Path)).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase)!)
        {
            string copy = "asset-" + assets.Count + Path.GetExtension(path);
            string output = Path.Combine(destination, copy); File.Copy(path, output, false);
            Assert.Equal(Hash(path), Hash(output));
            assets.Add(new { sourcePath = path, copy, sha256 = Hash(output), length = new FileInfo(output).Length });
        }
        var modules = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
            .Where(m => m.ModuleName.Equals("LivePhotoBox.Native.dll", StringComparison.OrdinalIgnoreCase) || m.ModuleName.Equals("LivePhotoBox.Native.TestHarness.dll", StringComparison.OrdinalIgnoreCase) || m.ModuleName.Equals("LivePhotoBox.Video.Libav.dll", StringComparison.OrdinalIgnoreCase))
            .Select(m => new { name = m.ModuleName, path = m.FileName, sha256 = Hash(m.FileName), length = new FileInfo(m.FileName).Length }).ToArray();
        Assert.Contains(modules, m => m.name.Equals("LivePhotoBox.Native.dll", StringComparison.OrdinalIgnoreCase));
        File.WriteAllText(Path.Combine(destination, "neutral.json"), JsonSerializer.Serialize(new { bundle.Manifest, bundle.Semantics, bundle.AuxiliaryMedia, bundle.PreservationCarriers, bundle.PreparationExecution, assets, loadedNativeModules = modules }, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
    }
    private static string Cached(string name)
    {
        string path = TestSampleResolver.ResolveSample(name);
        Assert.True(File.Exists(path), "Required RealSample is missing: " + path); return path;
    }
    private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
}
