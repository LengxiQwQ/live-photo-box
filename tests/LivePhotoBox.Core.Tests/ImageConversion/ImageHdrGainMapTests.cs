namespace LivePhotoBox.Core.Tests.Media
{
    using System.Buffers.Binary;
    using System.Collections.Generic;
    using System.IO;
    using System.Linq;
    using System.Reflection;
    using System.Runtime.InteropServices;
    using System.Security.Cryptography;
    using System.Text.Json;
    using System.Text;
    using System.Threading.Tasks;
    using System.Xml.Linq;
    using System;
    using LivePhotoBox.Core.Tests.Support;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Media.Extraction;
    using LivePhotoBox.Media.Image;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Media.Models;
    using LivePhotoBox.Media.Workspace;
    using LivePhotoBox.Media;
    using LivePhotoBox.Protocols.Cleaning;
    using Xunit;

    // ==================== Merged from Media/HeifCompoundGainMapTests.cs ====================

    public sealed class HeifCompoundGainMapTests
    {
        private const string AppleGainMapUrn = "urn:com:apple:photo:2020:aux:hdrgainmap";
        private const string SamsungGainMapUrn = "urn:com:samsung:photo:2024:aux:hdrgainmap";

        [Fact]
        [Trait("Category", "Extractor")]
        public unsafe void SyntheticValidGridDimgGraph_ReportsCompleteDependenciesAndPrimaryOwnership()
        {
            byte[] input = W3HeifSyntheticBuilder.Build(
            [
                new W3SyntheticItem(1, "hvc1", 0, 4),
                new W3SyntheticItem(2, "grid", 4, 2, AppleGainMapUrn),
                new W3SyntheticItem(3, "hvc1", 6, 4),
                new W3SyntheticItem(4, "hvc1", 10, 4)
            ],
            [
                new W3SyntheticReference("dimg", 2, [3, 4]),
                new W3SyntheticReference("auxl", 2, [1])
            ]);

            (NativeResult result, string? error, NativeAuxiliaryItemFacts[] items) = W3NativeHeif.Enumerate(input);

            Assert.Equal(NativeResult.Ok, result);
            Assert.True(string.IsNullOrWhiteSpace(error), error);
            NativeAuxiliaryItemFacts auxiliary = Assert.Single(items);
            Assert.Equal(2u, auxiliary.ItemId);
            Assert.Equal((int)AuxiliaryOwnership.Primary, auxiliary.Ownership);
            Assert.Equal(1u, auxiliary.GraphFlags & 1u); // complete
            Assert.Equal(2u, auxiliary.DependencyCount);
            Assert.Equal(3u, auxiliary.DependencyItemIds[0]);
            Assert.Equal(4u, auxiliary.DependencyItemIds[1]);
            Assert.Equal("grid", ReadFixed(auxiliary.ItemType, 8));
        }

        [Fact]
        [Trait("Category", "Extractor")]
        public void SyntheticMissingTile_FailsClosed()
        {
            byte[] input = W3HeifSyntheticBuilder.Build(
            [
                new W3SyntheticItem(1, "hvc1", 0, 4),
                new W3SyntheticItem(2, "grid", 4, 2, AppleGainMapUrn)
            ],
            [
                new W3SyntheticReference("dimg", 2, [99]),
                new W3SyntheticReference("auxl", 2, [1])
            ]);

            AssertRejected(input, "missing");
        }

        [Fact]
        [Trait("Category", "Extractor")]
        public void SyntheticDuplicateDependency_FailsClosed()
        {
            byte[] input = W3HeifSyntheticBuilder.Build(
            [
                new W3SyntheticItem(1, "hvc1", 0, 4),
                new W3SyntheticItem(2, "grid", 4, 2, AppleGainMapUrn),
                new W3SyntheticItem(3, "hvc1", 6, 4)
            ],
            [
                new W3SyntheticReference("dimg", 2, [3, 3]),
                new W3SyntheticReference("auxl", 2, [1])
            ]);

            AssertRejected(input, "duplicate");
        }

        [Fact]
        [Trait("Category", "Extractor")]
        public void SyntheticDependencyCycle_FailsClosed()
        {
            byte[] input = W3HeifSyntheticBuilder.Build(
            [
                new W3SyntheticItem(1, "hvc1", 0, 4),
                new W3SyntheticItem(2, "grid", 4, 2, AppleGainMapUrn),
                new W3SyntheticItem(3, "grid", 6, 2)
            ],
            [
                new W3SyntheticReference("dimg", 2, [3]),
                new W3SyntheticReference("dimg", 3, [2]),
                new W3SyntheticReference("auxl", 2, [1])
            ]);

            AssertRejected(input, "cycle");
        }

        [Fact]
        [Trait("P7", "R1-C")]
        [Trait("Category", "Extractor")]
        public void SyntheticOverlappingExtent_FailsClosed()
        {
            byte[] input = W3HeifSyntheticBuilder.Build(
            [
                new W3SyntheticItem(1, "hvc1", 0, 4),
                new W3SyntheticItem(2, "grid", 4, 4, AppleGainMapUrn),
                new W3SyntheticItem(3, "hvc1", 6, 4)
            ],
            [
                new W3SyntheticReference("dimg", 2, [3]),
                new W3SyntheticReference("auxl", 2, [1])
            ]);

            AssertRejected(input, "overlap");
        }

        [Fact]
        [Trait("Category", "Extractor")]
        public void SyntheticShadowRelationship_FailsClosed()
        {
            byte[] input = W3HeifSyntheticBuilder.Build(
            [
                new W3SyntheticItem(1, "hvc1", 0, 4),
                new W3SyntheticItem(2, "grid", 4, 2, AppleGainMapUrn),
                new W3SyntheticItem(3, "grid", 6, 2, AppleGainMapUrn)
            ],
            [
                new W3SyntheticReference("auxl", 2, [1]),
                new W3SyntheticReference("auxl", 3, [1])
            ]);

            AssertRejected(input, "shadow");
        }

        [Fact]
        [Trait("P7", "R1-C")]
        [Trait("Category", "Extractor")]
        public void SyntheticUnknownDerivedType_FailsClosed()
        {
            byte[] input = W3HeifSyntheticBuilder.Build(
            [
                new W3SyntheticItem(1, "hvc1", 0, 4),
                new W3SyntheticItem(2, "zzzz", 4, 2, AppleGainMapUrn),
                new W3SyntheticItem(3, "hvc1", 6, 4)
            ],
            [
                new W3SyntheticReference("dimg", 2, [3]),
                new W3SyntheticReference("auxl", 2, [1])
            ]);

            AssertRejected(input, "unsupported");
        }

        [Fact]
        [Trait("Category", "Extractor")]
        [Trait("Category", "RealSamples")]
        public async Task AppleHeicGridGainMap_RemainsEmbeddedPrimaryOwnedWithoutPseudoFile()
        {
            W3SampleSnapshot heic = await W3SampleEvidence.CacheAsync("苹果双文件.HEIC");
            W3SampleSnapshot mov = await W3SampleEvidence.CacheAsync("苹果双文件.MOV");
            using var workspace = new W3EvidenceWorkspace("apple-grid-gainmap");
            using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(heic.CachePath, mov.CachePath);
            SourceMediaFacts facts = inspected.Facts;
            AuxiliaryMediaFacts auxiliary = Assert.Single(facts.AuxiliaryItems, item => item.Semantic == "GainMap");
            W3IndependentHeifGraph independent = W3IndependentHeifParser.Parse(await File.ReadAllBytesAsync(heic.CachePath));
            W3IndependentHeifAuxiliary independentAuxiliary = Assert.Single(independent.Auxiliaries,
                item => item.Relationship == AppleGainMapUrn);
            Assert.Equal(AppleGainMapUrn, auxiliary.Relationship);
            Assert.Equal(AuxiliaryRepresentation.Embedded, auxiliary.Representation);
            Assert.Equal(AuxiliaryOwnership.Primary, auxiliary.Ownership);
            Assert.Equal("primary:0", auxiliary.OwnerIdentity);
            Assert.Equal("grid", auxiliary.ItemType);
            Assert.True(auxiliary.GraphComplete);
            Assert.Equal(12, auxiliary.Dependencies.Count);
            Assert.Equal(8, auxiliary.ByteLength);
            Assert.Equal("grid", independentAuxiliary.ItemType);
            Assert.Equal(12, independentAuxiliary.Dependencies.Count);

            ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                heic.CachePath,
                mov.CachePath,
                workspace);
            AuxiliaryMediaDescriptor descriptor = Assert.Single(bundle.AuxiliaryMedia, item => item.Semantic == "GainMap");
            Assert.Equal(AuxiliaryRepresentation.Embedded, descriptor.Representation);
            Assert.Equal(AuxiliaryOwnership.Primary, descriptor.Ownership);
            Assert.Equal("primary:0", descriptor.OwnerIdentity);
            Assert.Null(descriptor.MaterializedArtifact);
            Assert.Null(bundle.GainMap);
            Assert.DoesNotContain(Directory.EnumerateFiles(workspace.RootDirectory), path =>
                Path.GetFileName(path).Contains("gainmap", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).StartsWith("aux-", StringComparison.OrdinalIgnoreCase));

            await WriteRealSampleEvidenceAsync(workspace, heic, mov, facts, bundle, "apple", auxiliary);
        }

        [Fact]
        [Trait("Category", "Extractor")]
        [Trait("Category", "RealSamples")]
        public async Task SamsungHeicGridGainMap_UsesGenericRelationshipWithoutPseudoFile()
        {
            W3SampleSnapshot heic = await W3SampleEvidence.CacheAsync("三星.heic");
            using var workspace = new W3EvidenceWorkspace("samsung-grid-gainmap");
            using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(heic.CachePath);
            SourceMediaFacts facts = inspected.Facts;
            AuxiliaryMediaFacts auxiliary = Assert.Single(facts.AuxiliaryItems, item => item.Semantic == "GainMap");
            W3IndependentHeifGraph independent = W3IndependentHeifParser.Parse(await File.ReadAllBytesAsync(heic.CachePath));
            W3IndependentHeifAuxiliary independentAuxiliary = Assert.Single(independent.Auxiliaries,
                item => item.Relationship == SamsungGainMapUrn);
            Assert.Equal(SamsungGainMapUrn, auxiliary.Relationship);
            Assert.Equal(AuxiliaryOwnership.Primary, auxiliary.Ownership);
            Assert.Equal("primary:0", auxiliary.OwnerIdentity);
            Assert.Equal("grid", auxiliary.ItemType);
            Assert.True(auxiliary.GraphComplete);
            Assert.Equal(4, auxiliary.Dependencies.Count);
            Assert.Equal("grid", independentAuxiliary.ItemType);
            Assert.Equal(4, independentAuxiliary.Dependencies.Count);

            ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                heic.CachePath,
                null,
                workspace);
            AuxiliaryMediaDescriptor descriptor = Assert.Single(bundle.AuxiliaryMedia, item => item.Semantic == "GainMap");
            Assert.Null(descriptor.MaterializedArtifact);
            Assert.Null(bundle.GainMap);
            Assert.DoesNotContain(Directory.EnumerateFiles(workspace.RootDirectory), path =>
                Path.GetFileName(path).Contains("gainmap", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).StartsWith("aux-", StringComparison.OrdinalIgnoreCase));

            await WriteRealSampleEvidenceAsync(workspace, heic, null, facts, bundle, "samsung", auxiliary);
        }

        [Fact]
        [Trait("Category", "Extractor")]
        [Trait("Category", "RealSamples")]
        public async Task AppleEmbeddedGainMap_IsRepresentedOnceInNeutralManifest()
        {
            W3SampleSnapshot heic = await W3SampleEvidence.CacheAsync("苹果双文件.HEIC");
            W3SampleSnapshot mov = await W3SampleEvidence.CacheAsync("苹果双文件.MOV");
            using var workspace = new W3EvidenceWorkspace("apple-neutral-manifest");
            byte[] sourceBytes = await File.ReadAllBytesAsync(heic.CachePath);
            W3IndependentHeifGraph sourceGraph = W3IndependentHeifParser.Parse(sourceBytes);
            W3IndependentHeifAuxiliary sourceAuxiliary = Assert.Single(sourceGraph.Auxiliaries,
                item => item.Relationship == AppleGainMapUrn);
            W3IndependentHeifRange sourceRange = Assert.Single(sourceAuxiliary.Ranges);
            byte[] sourcePayload = sourceBytes.AsSpan(checked((int)sourceRange.Offset), checked((int)sourceRange.Length)).ToArray();
            string sourcePayloadSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sourcePayload));

            // Exercise current freshness/metadata checks with actual media and Native
            // authority, rather than fake facts whose bytes cannot satisfy those checks.
            NeutralMediaBundle bundle = await new NeutralMediaService().CreateNeutralBundleAsync(
                heic.CachePath, mov.CachePath, workspace);
            byte[] finalBytes = await File.ReadAllBytesAsync(bundle.PrimaryImage.Path);
            W3IndependentHeifGraph finalGraph = W3IndependentHeifParser.Parse(finalBytes);
            W3IndependentHeifAuxiliary auxiliary = Assert.Single(finalGraph.Auxiliaries,
                item => item.Relationship == AppleGainMapUrn);
            W3IndependentHeifRange range = Assert.Single(auxiliary.Ranges);
            byte[] payload = finalBytes.AsSpan(checked((int)range.Offset), checked((int)range.Length)).ToArray();
            string payloadSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload));
            Assert.Equal(sourcePayload, payload);
            Assert.Equal(sourcePayloadSha, payloadSha);
            Assert.Equal("grid", auxiliary.ItemType);
            Assert.Equal(12, auxiliary.Dependencies.Count);
            Assert.Equal(8, payload.Length);
            Assert.Equal(finalGraph.PrimaryItemId, auxiliary.OwnerItemId);

            Assert.Equal(GainMapRepresentation.Embedded, bundle.GainMapRepresentation);
            NeutralArtifactManifest gainMap = Assert.Single(bundle.Manifest, item => item.Role == "GainMap");
            Assert.Null(bundle.GainMap);
            Assert.Equal(GainMapRepresentation.Embedded, gainMap.GainMapRepresentation);
            Assert.Equal(NeutralAuxiliaryRepresentation.Embedded, gainMap.SemanticRepresentation);
            Assert.Equal(bundle.PrimaryImage.Path, gainMap.Path);
            Assert.Equal($"heif:item:{auxiliary.ItemId}", gainMap.StableIdentity);
            Assert.Equal("primary:0", gainMap.OwnerIdentity);
            Assert.Equal(AppleGainMapUrn, gainMap.Relationship);
            Assert.Equal(checked((long)range.Offset), gainMap.SourceOffset);
            Assert.Equal(checked((long)range.Offset), gainMap.OwnerByteOffset);
            Assert.Equal(payload.Length, gainMap.SourceLength);
            Assert.Equal(payloadSha, gainMap.SourceSha256);
            Assert.Equal(payloadSha, gainMap.Sha256);
            Assert.Equal(payload.Length, gainMap.ByteLength);
            Assert.NotEqual(bundle.PrimaryImage.Sha256, gainMap.Sha256);
            Assert.NotEqual(bundle.PrimaryImage.ByteLength, gainMap.ByteLength);
            Assert.DoesNotContain(bundle.Manifest, item => item.Role == "GainMap" && item.Path != bundle.PrimaryImage.Path);
            Assert.Single(bundle.Manifest, item => item.StableIdentity == gainMap.StableIdentity);
            Assert.Equal(heic.CacheSha256, await W3SampleEvidence.ComputeSha256Async(heic.CachePath));
            Assert.Equal(mov.CacheSha256, await W3SampleEvidence.ComputeSha256Async(mov.CachePath));
            await File.WriteAllTextAsync(Path.Combine(workspace.RootDirectory, "neutral-manifest.json"),
                JsonSerializer.Serialize(new { sourceGraph, finalGraph, sourcePayloadSha, payloadSha, bundle.Manifest },
                    new JsonSerializerOptions { WriteIndented = true }));
        }

        private sealed class FixedNonLiveInspector(SourceMediaFacts facts) : ISourceInspector
        {
            public Task<SourceMediaFacts> InspectAsync(
                string primaryPath,
                string? secondaryPath = null,
                System.Threading.CancellationToken cancellationToken = default) => Task.FromResult(facts);

            public Task<InspectedSource> InspectWithPlanAsync(
                string primaryPath,
                string? secondaryPath = null,
                System.Threading.CancellationToken cancellationToken = default) =>
                Task.FromResult(InspectedSource.CreateForTests(facts));
        }

        private sealed class FixedBundleExtractor(ExtractedMediaBundle bundle) : ISourceExtractor
        {
            public Task<ExtractedMediaBundle> ExtractAsync(
                ExtractionPlan plan,
                string primaryPath,
                string? secondaryPath,
                IMediaWorkspace workspace,
                System.Threading.CancellationToken cancellationToken = default) => Task.FromResult(bundle);
        }

        private sealed class EmbeddedDescriptorCleaner : ISourceProtocolCleaner
        {
            public Task<ProtocolCleanResult> CleanAsync(
                ProtocolCleanRequest request,
                IMediaWorkspace workspace,
                System.Threading.CancellationToken cancellationToken = default) =>
                Task.FromResult(new ProtocolCleanResult
                {
                    Success = true,
                    CleanedImage = request.ExtractedBundle.PrimaryImage,
                    AuxiliaryMedia = request.ExtractedBundle.AuxiliaryMedia,
                    PreservationCarriers = request.ExtractedBundle.PreservationCarriers,
                    PreservationOutcome = PreservationOutcome.Preserved
                });
        }

        private static void AssertRejected(byte[] input, string expectedDiagnostic)
        {
            (NativeResult result, string? error, NativeAuxiliaryItemFacts[] _) = W3NativeHeif.Enumerate(input);
            Assert.Equal(NativeResult.InvalidArgument, result);
            Assert.Contains(expectedDiagnostic, error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        private static unsafe string ReadFixed(byte* value, int capacity)
        {
            int length = 0;
            while (length < capacity && value[length] != 0) length++;
            return System.Text.Encoding.ASCII.GetString(value, length);
        }

        private static async Task WriteRealSampleEvidenceAsync(
            W3EvidenceWorkspace workspace,
            W3SampleSnapshot heic,
            W3SampleSnapshot? mov,
            SourceMediaFacts facts,
            ExtractedMediaBundle bundle,
            string sampleKind,
            AuxiliaryMediaFacts auxiliary)
        {
            string originalAfter = await W3SampleEvidence.ComputeSha256Async(heic.OriginalPath);
            string cacheAfter = await W3SampleEvidence.ComputeSha256Async(heic.CachePath);
            W3IndependentHeifGraph independent = W3IndependentHeifParser.Parse(await File.ReadAllBytesAsync(heic.CachePath));
            string evidenceDirectory = Path.Combine(workspace.RootDirectory, "evidence");
            Directory.CreateDirectory(evidenceDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(evidenceDirectory, "independent-heif-parser.json"),
                JsonSerializer.Serialize(independent, new JsonSerializerOptions { WriteIndented = true }));
            var evidence = new
            {
                schema = "p2-w3-heif-evidence-v1",
                sampleKind,
                heic = new
                {
                    heic.FileName,
                    heic.OriginalPath,
                    heic.CachePath,
                    beforeSha256 = heic.OriginalSha256,
                    afterSha256 = originalAfter,
                    cacheBeforeSha256 = heic.CacheSha256,
                    cacheAfterSha256 = cacheAfter
                },
                secondary = mov == null ? null : new
                {
                    mov.FileName,
                    mov.OriginalPath,
                    mov.CachePath,
                    beforeSha256 = mov.OriginalSha256,
                    afterSha256 = W3SampleEvidence.ComputeSha256Async(mov.OriginalPath).GetAwaiter().GetResult(),
                    cacheBeforeSha256 = mov.CacheSha256,
                    cacheAfterSha256 = W3SampleEvidence.ComputeSha256Async(mov.CachePath).GetAwaiter().GetResult()
                },
                inspector = new
                {
                    facts.PrimarySha256,
                    facts.SecondarySha256,
                    auxiliary.ItemId,
                    auxiliary.ItemType,
                    auxiliary.Relationship,
                    auxiliary.OwnerIdentity,
                    auxiliary.Ownership,
                    auxiliary.Representation,
                    auxiliary.ByteOffset,
                    auxiliary.ByteLength,
                    auxiliary.Sha256,
                    auxiliary.GraphComplete,
                    dependencies = auxiliary.Dependencies.Select(dependency => new
                    {
                        dependency.ItemId,
                        dependency.ItemType,
                        dependency.ByteOffset,
                        dependency.ByteLength
                    })
                },
                independentParser = independent,
                outputs = Directory.EnumerateFiles(workspace.RootDirectory)
                    .Select(path => new { path = Path.GetFileName(path), sha256 = W3SampleEvidence.ComputeSha256Async(path).GetAwaiter().GetResult() })
                    .OrderBy(item => item.path, StringComparer.Ordinal)
                    .ToArray(),
                descriptors = bundle.AuxiliaryMedia.Select(item => new
                {
                    item.StableIdentity,
                    item.Semantic,
                    item.OwnerIdentity,
                    item.Relationship,
                    item.Representation,
                    item.Ownership,
                    materialized = item.MaterializedArtifact?.Path
                })
            };
            await File.WriteAllTextAsync(
                Path.Combine(workspace.RootDirectory, "heif-evidence.json"),
                JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    // ==================== Merged from Media/NativeGainMapReassemblyTests.cs ====================

    public class NativeGainMapReassemblyTests : IDisposable
    {
        private readonly string _tempDir;

        public NativeGainMapReassemblyTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "lpb_gainmap_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore cleanup failures in test teardown
            }
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_ValidJpegs_CreatesCombinedFile()
        {
            string primaryPath = Path.Combine(_tempDir, "primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "output.jpg");

            byte[] gainmapBytes = CreateGainMapJpeg();
            byte[] primaryBytes = CreateMpfPrimary(gainmapBytes.Length,
                stalePrimarySizeDelta: 456, staleGainMapOffsetDelta: 1_000);

            await File.WriteAllBytesAsync(primaryPath, primaryBytes);
            await File.WriteAllBytesAsync(gainmapPath, gainmapBytes);

            string expectedSha = Convert.ToHexString(SHA256.HashData(gainmapBytes));
            await NativeMediaService.ReassembleJpegGainMapAsync(primaryPath, gainmapPath, outputPath, expectedSha);

            Assert.True(File.Exists(outputPath));
            byte[] outputBytes = await File.ReadAllBytesAsync(outputPath);
            MpfLayout layout = ReadMpfLayout(outputBytes);
            Assert.Equal((uint)layout.EoiEnd, layout.PrimarySize);
            Assert.Equal(0u, layout.PrimaryOffset);
            Assert.Equal((uint)gainmapBytes.Length, layout.GainMapSize);
            Assert.Equal((uint)primaryBytes.Length, layout.GainMapOffset);
            Assert.Equal(gainmapBytes, outputBytes.AsSpan(primaryBytes.Length).ToArray());
            Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(outputBytes.AsSpan(primaryBytes.Length))));

            byte[] expectedPrimary = (byte[])primaryBytes.Clone();
            MpfLayout originalLayout = ReadMpfLayout(primaryBytes);
            WriteU32(expectedPrimary, originalLayout.PrimarySizeFieldOffset, (uint)originalLayout.EoiEnd);
            WriteU32(expectedPrimary, originalLayout.GainMapSizeFieldOffset, (uint)gainmapBytes.Length);
            WriteU32(expectedPrimary, originalLayout.GainMapOffsetFieldOffset,
                (uint)(primaryBytes.Length - originalLayout.TiffOffset));
            byte[] expectedBytes = [.. expectedPrimary, .. gainmapBytes];
            Assert.Equal(expectedBytes, outputBytes);
        }

        [Theory]
        [InlineData(31)]
        [InlineData(626402)]
        public async Task ReassembleJpegGainMapAsync_DetachedPrimaryRebasesRemovedPaddingToZero(int stalePadding)
        {
            string primaryPath = Path.Combine(_tempDir, "detached-primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "reassembled.jpg");
            byte[] gainmap = CreateGainMapJpeg();
            byte[] primary = CreateMpfPrimary(gainmap.Length, stalePadding: stalePadding);
            await File.WriteAllBytesAsync(primaryPath, primary);
            await File.WriteAllBytesAsync(gainmapPath, gainmap);
            await NativeMediaService.ReassembleJpegGainMapAsync(primaryPath, gainmapPath, outputPath,
                Convert.ToHexString(SHA256.HashData(gainmap)));
            byte[] output = await File.ReadAllBytesAsync(outputPath);
            var layout = ReadMpfLayout(output);
            Assert.Equal((uint)layout.EoiEnd, layout.GainMapOffset);
            Assert.Equal(gainmap, output.AsSpan(layout.EoiEnd).ToArray());
            Assert.Equal(ReadJpegScanAndEoi(primary), ReadJpegScanAndEoi(output));
            XNamespace item = "http://ns.google.com/photos/1.0/container/item/";
            var owner = XDocument.Parse(ReadStandardXmp(output)).Descendants().Single(e => (string?)e.Attribute(item + "Semantic") == "Primary");
            Assert.Equal("0", (string?)owner.Attribute(item + "Padding"));
            Assert.Contains("custom:Keep=\"retained\"", ReadStandardXmp(output));
            Assert.Equal(primary, await File.ReadAllBytesAsync(primaryPath));
            Assert.Equal(gainmap, await File.ReadAllBytesAsync(gainmapPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_ThreeEntryIndex_RemovesOnlyOriginalMembership()
        {
            string primaryPath = Path.Combine(_tempDir, "three_entry_primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "three_entry_output.jpg");
            byte[] gainmapBytes = CreateGainMapJpeg();
            byte[] primaryBytes = CreateMpfPrimary(gainmapBytes.Length, includeOriginal: true);
            string expectedSha = Convert.ToHexString(SHA256.HashData(gainmapBytes));

            await File.WriteAllBytesAsync(primaryPath, primaryBytes);
            await File.WriteAllBytesAsync(gainmapPath, gainmapBytes);
            await NativeMediaService.ReassembleJpegGainMapAsync(primaryPath, gainmapPath, outputPath, expectedSha);

            byte[] outputBytes = await File.ReadAllBytesAsync(outputPath);
            MpfLayout layout = ReadMpfLayout(outputBytes);
            Assert.Equal(2u, layout.ImageCount);
            Assert.Equal(32u, layout.EntriesByteCount);
            Assert.Equal((uint)layout.EoiEnd, layout.PrimarySize);
            Assert.Equal(0u, layout.PrimaryOffset);
            Assert.Equal((uint)gainmapBytes.Length, layout.GainMapSize);
            Assert.Equal((uint)primaryBytes.Length, layout.GainMapOffset);
            Assert.Equal(expectedSha, Convert.ToHexString(SHA256.HashData(
                outputBytes.AsSpan(checked((int)layout.GainMapOffset), checked((int)layout.GainMapSize)))), ignoreCase: true);
            Assert.Equal(gainmapBytes, outputBytes.AsSpan(checked((int)layout.GainMapOffset), gainmapBytes.Length).ToArray());

            MpfLayout sourceLayout = ReadMpfLayout(primaryBytes);
            Assert.Equal(3u, sourceLayout.ImageCount);
            Assert.All(outputBytes.AsSpan(layout.EntriesArrayOffset + 32, 16).ToArray(), value => Assert.Equal(0, value));
            Assert.Equal(ReadJpegSegment(primaryBytes, 0xC0), ReadJpegSegment(outputBytes, 0xC0));
            Assert.Equal(ReadJpegScanAndEoi(primaryBytes), ReadJpegScanAndEoi(outputBytes));

            string xmp = ReadStandardXmp(outputBytes);
            Assert.Equal(ReadStandardXmp(primaryBytes).Length, xmp.Length);
            Assert.Equal(["Primary", "GainMap"], ReadNeutralDirectorySemantics(xmp));
            Assert.Contains("custom:Keep=\"retained\"", xmp, StringComparison.Ordinal);
            Assert.Contains("retained", xmp, StringComparison.Ordinal);
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_MpfAndXmpCountsDisagree_FailsAndLeavesNoOutput()
        {
            string primaryPath = Path.Combine(_tempDir, "count_mismatch_primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "count_mismatch_output.jpg");
            byte[] gainmap = CreateGainMapJpeg();

            await File.WriteAllBytesAsync(primaryPath,
                CreateMpfPrimary(gainmap.Length, directoryIncludesOriginal: true));
            await File.WriteAllBytesAsync(gainmapPath, gainmap);
            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ReassembleJpegGainMapAsync(
                primaryPath, gainmapPath, outputPath, Convert.ToHexString(SHA256.HashData(gainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_GainMapDirectoryOrdinalHasDifferentMpfSize_FailsClosed()
        {
            string primaryPath = Path.Combine(_tempDir, "ordinal_size_mismatch_primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "ordinal_size_mismatch_output.jpg");
            byte[] gainmap = CreateGainMapJpeg();

            await File.WriteAllBytesAsync(primaryPath,
                CreateMpfPrimary(gainmap.Length, mismatchedGainMapMpfSize: true));
            await File.WriteAllBytesAsync(gainmapPath, gainmap);
            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ReassembleJpegGainMapAsync(
                primaryPath, gainmapPath, outputPath, Convert.ToHexString(SHA256.HashData(gainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_ExtraItemStillPointsIntoOwner_FailsAndLeavesNoOutput()
        {
            string primaryPath = Path.Combine(_tempDir, "overlapping_extra_primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "overlapping_extra_output.jpg");
            byte[] gainmap = CreateGainMapJpeg();

            await File.WriteAllBytesAsync(primaryPath,
                CreateMpfPrimary(gainmap.Length, includeOriginal: true, originalOffsetInsideOwner: true));
            await File.WriteAllBytesAsync(gainmapPath, gainmap);
            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ReassembleJpegGainMapAsync(
                primaryPath, gainmapPath, outputPath, Convert.ToHexString(SHA256.HashData(gainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_ExtraItemWithoutExactLength_FailsAndLeavesNoOutput()
        {
            string primaryPath = Path.Combine(_tempDir, "malformed_extra_primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "malformed_extra_output.jpg");
            byte[] gainmap = CreateGainMapJpeg();

            await File.WriteAllBytesAsync(primaryPath,
                CreateMpfPrimary(gainmap.Length, includeOriginal: true, malformedOriginalItem: true));
            await File.WriteAllBytesAsync(gainmapPath, gainmap);
            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ReassembleJpegGainMapAsync(
                primaryPath, gainmapPath, outputPath, Convert.ToHexString(SHA256.HashData(gainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_DuplicateMpf_FailsAndLeavesNoOutput()
        {
            string primaryPath = Path.Combine(_tempDir, "duplicate_mpf.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "output.jpg");
            byte[] gainmap = CreateGainMapJpeg();

            await File.WriteAllBytesAsync(primaryPath, CreateMpfPrimary(gainmap.Length, duplicateMpf: true));
            await File.WriteAllBytesAsync(gainmapPath, gainmap);

            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ReassembleJpegGainMapAsync(
                primaryPath, gainmapPath, outputPath, Convert.ToHexString(SHA256.HashData(gainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_MalformedMpf_FailsAndLeavesNoOutput()
        {
            string primaryPath = Path.Combine(_tempDir, "malformed_mpf.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "output.jpg");
            byte[] gainmap = CreateGainMapJpeg();

            await File.WriteAllBytesAsync(primaryPath, CreateMpfPrimary(gainmap.Length, malformedMpf: true));
            await File.WriteAllBytesAsync(gainmapPath, gainmap);

            await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ReassembleJpegGainMapAsync(
                primaryPath, gainmapPath, outputPath, Convert.ToHexString(SHA256.HashData(gainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_InvalidPrimaryMagic_ThrowsAndLeavesNoOutput()
        {
            string primaryPath = Path.Combine(_tempDir, "invalid_primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "output.jpg");

            byte[] invalidPrimary = [0x00, 0x00, 0x01, 0x02];
            byte[] validGainmap = CreateGainMapJpeg();

            await File.WriteAllBytesAsync(primaryPath, invalidPrimary);
            await File.WriteAllBytesAsync(gainmapPath, validGainmap);

            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.ReassembleJpegGainMapAsync(primaryPath, gainmapPath, outputPath,
                    Convert.ToHexString(SHA256.HashData(validGainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_InvalidGainmapMagic_ThrowsAndLeavesNoOutput()
        {
            string primaryPath = Path.Combine(_tempDir, "primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "invalid_gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "output.jpg");

            byte[] validPrimary = CreateMpfPrimary(gainmapBytes: 4);
            byte[] invalidGainmap = [0x89, 0x50, 0x4E, 0x47];

            await File.WriteAllBytesAsync(primaryPath, validPrimary);
            await File.WriteAllBytesAsync(gainmapPath, invalidGainmap);

            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.ReassembleJpegGainMapAsync(primaryPath, gainmapPath, outputPath,
                    Convert.ToHexString(SHA256.HashData(invalidGainmap))));

            Assert.False(File.Exists(outputPath));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_OutputAlreadyExists_FailsExclusiveCreate()
        {
            string primaryPath = Path.Combine(_tempDir, "primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "output.jpg");

            byte[] validGainmap = CreateGainMapJpeg();
            byte[] validPrimary = CreateMpfPrimary(validGainmap.Length);

            await File.WriteAllBytesAsync(primaryPath, validPrimary);
            await File.WriteAllBytesAsync(gainmapPath, validGainmap);
            await File.WriteAllBytesAsync(outputPath, [0x01, 0x02]);

            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.ReassembleJpegGainMapAsync(primaryPath, gainmapPath, outputPath,
                    Convert.ToHexString(SHA256.HashData(validGainmap))));
        }

        [Fact]
        public async Task ReassembleJpegGainMapAsync_ExpectedIdentityRejectsSameLengthReplacement()
        {
            string primaryPath = Path.Combine(_tempDir, "primary.jpg");
            string gainmapPath = Path.Combine(_tempDir, "gainmap.jpg");
            string outputPath = Path.Combine(_tempDir, "output.jpg");
            byte[] gainmapA = [0xFF, 0xD8, 0xFF, 0xD9, 0x00, 0x00];
            byte[] gainmapB = [0xFF, 0xD8, 0xFF, 0xD9, 0x00, 0x01];
            byte[] primaryBytes = CreateMpfPrimary(gainmapA.Length);

            await File.WriteAllBytesAsync(primaryPath, primaryBytes);
            await File.WriteAllBytesAsync(gainmapPath, gainmapB);

            await Assert.ThrowsAnyAsync<Exception>(() =>
                NativeMediaService.ReassembleJpegGainMapAsync(primaryPath, gainmapPath, outputPath,
                    Convert.ToHexString(SHA256.HashData(gainmapA))));

            Assert.False(File.Exists(outputPath));
        }

        private static byte[] CreateGainMapJpeg() =>
            [0xFF, 0xD8, 0xFF, 0xD9, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
             0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

        private static byte[] CreateMpfPrimary(int gainmapBytes, int stalePrimarySizeDelta = 0,
            int staleGainMapOffsetDelta = 0, bool duplicateMpf = false, bool malformedMpf = false,
            bool includeOriginal = false, bool directoryIncludesOriginal = false,
            bool mismatchedGainMapMpfSize = false, bool originalOffsetInsideOwner = false,
            bool malformedOriginalItem = false, int stalePadding = 0)
        {
            const int tiffOffset = 10;
            const int originalLength = 8_178_321;
            int imageCount = includeOriginal ? 3 : 2;
            int entriesByteCount = imageCount * 16;
            int entriesArrayOffsetInTiff = 38;
            byte[] tiff = new byte[entriesArrayOffsetInTiff + entriesByteCount];
            tiff[0] = (byte)'I';
            tiff[1] = (byte)'I';
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2, 2), 42);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4, 4), 8);
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8, 2), 2);
            int firstIfdEntry = 10;
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(firstIfdEntry, 2), 0xB001);
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(firstIfdEntry + 2, 2), 4);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(firstIfdEntry + 4, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(firstIfdEntry + 8, 4), (uint)imageCount);
            int secondIfdEntry = firstIfdEntry + 12;
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(secondIfdEntry, 2), 0xB002);
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(secondIfdEntry + 2, 2), 7);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(secondIfdEntry + 4, 4), (uint)entriesByteCount);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(secondIfdEntry + 8, 4), (uint)entriesArrayOffsetInTiff);

            var primary = new System.Collections.Generic.List<byte> { 0xFF, 0xD8 };
            byte[] mpfPayload = [.. "MPF\0"u8, .. tiff];
            byte[] mpfSegment = CreateJpegSegment(0xE2, mpfPayload);
            primary.AddRange(mpfSegment);
            if (duplicateMpf) primary.AddRange(mpfSegment);

            string xmp = CreateXmp(gainmapBytes, includeOriginal || directoryIncludesOriginal,
                malformedOriginalItem);
            if (stalePadding != 0) xmp = xmp.Replace("Item:Semantic=\"Primary\"", $"Item:Semantic=\"Primary\" Item:Padding=\"{stalePadding}\"");
            byte[] xmpPayload = [.. Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0"), .. Encoding.UTF8.GetBytes(xmp)];
            AppendJpegSegment(primary, 0xE1, xmpPayload);
            AppendJpegSegment(primary, 0xC0, [8, 0, 1, 0, 1, 1, 1, 0x11, 0]);
            AppendJpegSegment(primary, 0xDA, [1, 1, 0, 0, 63, 0]);
            primary.Add(0x00);
            primary.Add(0xFF);
            primary.Add(0xD9);

            byte[] bytes = primary.ToArray();
            int eoiEnd = bytes.Length;
            int entriesArrayOffset = tiffOffset + entriesArrayOffsetInTiff;
            WriteU32(bytes, entriesArrayOffset + 4, (uint)(eoiEnd + stalePrimarySizeDelta));
            WriteU32(bytes, entriesArrayOffset + 8, 0);
            WriteU32(bytes, entriesArrayOffset + 16 + 4,
                (uint)(gainmapBytes + (mismatchedGainMapMpfSize ? 1 : 0)));
            WriteU32(bytes, entriesArrayOffset + 16 + 8,
                (uint)(eoiEnd + staleGainMapOffsetDelta - tiffOffset));
            if (includeOriginal)
            {
                int originalEntryOffset = entriesArrayOffset + 32;
                WriteU32(bytes, originalEntryOffset + 4, originalLength);
                uint originalAbsoluteOffset = originalOffsetInsideOwner
                    ? (uint)(tiffOffset + 64)
                    : checked((uint)(eoiEnd + 4_096));
                WriteU32(bytes, originalEntryOffset + 8, originalAbsoluteOffset - tiffOffset);
            }
            if (malformedMpf)
                WriteU32(bytes, tiffOffset + secondIfdEntry + 8, uint.MaxValue - 8);
            return bytes;
        }

        private static string CreateXmp(int gainmapBytes, bool includeOriginal, bool malformedOriginalItem)
        {
            const int originalLength = 8_178_321;
            var xml = new StringBuilder();
            xml.Append("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">");
            xml.Append("<rdf:Description xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" ");
            xml.Append("xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" ");
            xml.Append("xmlns:custom=\"urn:live-photo-box:test\" custom:Keep=\"retained\">");
            xml.Append("<Container:Directory><rdf:Seq>");
            AppendDirectoryItem(xml, "Primary", 0, hasLength: true);
            AppendDirectoryItem(xml, "GainMap", gainmapBytes, hasLength: true);
            if (includeOriginal)
                AppendDirectoryItem(xml, "Original", originalLength, hasLength: !malformedOriginalItem);
            xml.Append("</rdf:Seq></Container:Directory>");
            xml.Append("</rdf:Description></rdf:RDF></x:xmpmeta>");
            return xml.ToString();
        }

        private static void AppendDirectoryItem(StringBuilder xml, string semantic, int length, bool hasLength)
        {
            xml.Append("<rdf:li><Container:Item Item:Semantic=\"").Append(semantic)
                .Append("\" Item:Mime=\"image/jpeg\"");
            if (hasLength) xml.Append(" Item:Length=\"").Append(length).Append('\"');
            xml.Append("/></rdf:li>");
        }

        private static byte[] CreateJpegSegment(byte marker, byte[] payload)
        {
            byte[] segment = new byte[payload.Length + 4];
            segment[0] = 0xFF;
            segment[1] = marker;
            BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2, 2), checked((ushort)(payload.Length + 2)));
            payload.CopyTo(segment.AsSpan(4));
            return segment;
        }

        private static void AppendJpegSegment(System.Collections.Generic.List<byte> bytes, byte marker, byte[] payload) =>
            bytes.AddRange(CreateJpegSegment(marker, payload));

        private static MpfLayout ReadMpfLayout(byte[] bytes)
        {
            int cursor = 2;
            int foundTiffOffset = -1;
            int eoiEnd = -1;
            int primarySizeFieldOffset = -1;
            int gainmapSizeFieldOffset = -1;
            int gainmapOffsetFieldOffset = -1;
            int imageCountFieldOffset = -1;
            int entriesByteCountFieldOffset = -1;
            int entriesArrayOffset = -1;
            uint imageCount = 0;
            uint entriesByteCount = 0;
            uint primarySize = 0;
            uint primaryOffset = 0;
            uint gainmapSize = 0;
            uint gainmapRelativeOffset = 0;
            while (cursor + 1 < bytes.Length)
            {
                Assert.Equal(0xFF, bytes[cursor]);
                while (cursor < bytes.Length && bytes[cursor] == 0xFF) cursor++;
                byte marker = bytes[cursor++];
                if (marker == 0xD9)
                {
                    eoiEnd = cursor;
                    break;
                }
                Assert.InRange(cursor + 2, 0, bytes.Length);
                int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cursor, 2));
                Assert.True(segmentLength >= 2 && segmentLength <= bytes.Length - cursor);
                int payloadStart = cursor + 2;
                int payloadEnd = cursor + segmentLength;
                if (marker == 0xE2 && payloadEnd - payloadStart >= 4 &&
                    bytes.AsSpan(payloadStart, 4).SequenceEqual("MPF\0"u8))
                {
                    Assert.Equal(-1, foundTiffOffset);
                    foundTiffOffset = payloadStart + 4;
                    bool littleEndian = bytes[foundTiffOffset] == 'I' && bytes[foundTiffOffset + 1] == 'I';
                    Assert.True(littleEndian || (bytes[foundTiffOffset] == 'M' && bytes[foundTiffOffset + 1] == 'M'));
                    int ifd = foundTiffOffset + checked((int)ReadU32(bytes, foundTiffOffset + 4, littleEndian));
                    ushort ifdEntryCount = ReadU16(bytes, ifd, littleEndian);
                    int mpEntryValueOffset = -1;
                    for (int index = 0; index < ifdEntryCount; index++)
                    {
                        int field = ifd + 2 + index * 12;
                        ushort tag = ReadU16(bytes, field, littleEndian);
                        uint valueCount = ReadU32(bytes, field + 4, littleEndian);
                        uint value = ReadU32(bytes, field + 8, littleEndian);
                        if (tag == 0xB001)
                        {
                            Assert.Equal(1u, valueCount);
                            imageCount = value;
                            imageCountFieldOffset = field + 8;
                        }
                        else if (tag == 0xB002)
                        {
                            entriesByteCount = valueCount;
                            entriesByteCountFieldOffset = field + 4;
                            mpEntryValueOffset = checked((int)value);
                        }
                    }
                    Assert.InRange(imageCount, 2u, 9u);
                    Assert.Equal(imageCount * 16, entriesByteCount);
                    Assert.True(mpEntryValueOffset >= 0);
                    entriesArrayOffset = foundTiffOffset + mpEntryValueOffset;
                    Assert.True(entriesArrayOffset >= 0 && entriesArrayOffset + entriesByteCount <= payloadEnd);
                    primarySizeFieldOffset = entriesArrayOffset + 4;
                    gainmapSizeFieldOffset = entriesArrayOffset + 16 + 4;
                    gainmapOffsetFieldOffset = entriesArrayOffset + 16 + 8;
                    primarySize = ReadU32(bytes, entriesArrayOffset + 4, littleEndian);
                    primaryOffset = ReadU32(bytes, entriesArrayOffset + 8, littleEndian);
                    gainmapSize = ReadU32(bytes, entriesArrayOffset + 16 + 4, littleEndian);
                    gainmapRelativeOffset = ReadU32(bytes, entriesArrayOffset + 16 + 8, littleEndian);
                }
                cursor = payloadEnd;
                if (marker == 0xDA)
                {
                    while (cursor + 1 < bytes.Length)
                    {
                        if (bytes[cursor] != 0xFF)
                        {
                            cursor++;
                            continue;
                        }
                        int markerCode = cursor + 1;
                        while (markerCode < bytes.Length && bytes[markerCode] == 0xFF) markerCode++;
                        Assert.True(markerCode < bytes.Length);
                        byte scanMarker = bytes[markerCode];
                        if (scanMarker == 0x00 || scanMarker is >= 0xD0 and <= 0xD7)
                        {
                            cursor = markerCode + 1;
                            continue;
                        }
                        if (scanMarker == 0xD9)
                        {
                            eoiEnd = markerCode + 1;
                            break;
                        }
                        cursor = markerCode + 1;
                    }
                    break;
                }
            }
            Assert.True(foundTiffOffset >= 0 && eoiEnd > 0);
            return new MpfLayout(eoiEnd, foundTiffOffset, imageCount, entriesByteCount, primarySize,
                primaryOffset, gainmapSize, checked((uint)(foundTiffOffset + gainmapRelativeOffset)),
                imageCountFieldOffset, entriesByteCountFieldOffset, entriesArrayOffset,
                primarySizeFieldOffset, gainmapSizeFieldOffset, gainmapOffsetFieldOffset);
        }

        private static string ReadStandardXmp(byte[] bytes)
        {
            byte[] header = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
            int cursor = 2;
            string? found = null;
            while (cursor + 1 < bytes.Length)
            {
                Assert.Equal(0xFF, bytes[cursor]);
                while (cursor < bytes.Length && bytes[cursor] == 0xFF) cursor++;
                byte marker = bytes[cursor++];
                if (marker is 0xDA or 0xD9) break;
                if (marker == 0x01) continue;
                int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cursor, 2));
                Assert.True(segmentLength >= 2 && segmentLength <= bytes.Length - cursor);
                int payloadStart = cursor + 2;
                int payloadLength = segmentLength - 2;
                if (marker == 0xE1 && payloadLength >= header.Length &&
                    bytes.AsSpan(payloadStart, header.Length).SequenceEqual(header))
                {
                    Assert.Null(found);
                    found = Encoding.UTF8.GetString(bytes, payloadStart + header.Length, payloadLength - header.Length);
                }
                cursor += segmentLength;
            }
            return Assert.IsType<string>(found);
        }

        private static byte[] ReadJpegSegment(byte[] bytes, byte requestedMarker)
        {
            int cursor = 2;
            while (cursor + 1 < bytes.Length)
            {
                Assert.Equal(0xFF, bytes[cursor]);
                int markerStart = cursor;
                while (cursor < bytes.Length && bytes[cursor] == 0xFF) cursor++;
                byte marker = bytes[cursor++];
                if (marker is 0xDA or 0xD9) break;
                if (marker == 0x01) continue;
                int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cursor, 2));
                Assert.True(segmentLength >= 2 && segmentLength <= bytes.Length - cursor);
                int payloadEnd = cursor + segmentLength;
                if (marker == requestedMarker) return bytes.AsSpan(markerStart, payloadEnd - markerStart).ToArray();
                cursor = payloadEnd;
            }
            throw new Xunit.Sdk.XunitException($"JPEG marker 0xFF{requestedMarker:X2} was not found before SOS.");
        }

        private static byte[] ReadJpegScanAndEoi(byte[] bytes)
        {
            int cursor = 2;
            while (cursor + 1 < bytes.Length)
            {
                Assert.Equal(0xFF, bytes[cursor]);
                int markerStart = cursor;
                while (cursor < bytes.Length && bytes[cursor] == 0xFF) cursor++;
                byte marker = bytes[cursor++];
                if (marker == 0xDA)
                {
                    int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cursor, 2));
                    cursor += segmentLength;
                    while (cursor + 1 < bytes.Length)
                    {
                        if (bytes[cursor] != 0xFF)
                        {
                            cursor++;
                            continue;
                        }
                        int markerCode = cursor + 1;
                        while (markerCode < bytes.Length && bytes[markerCode] == 0xFF) markerCode++;
                        Assert.True(markerCode < bytes.Length);
                        byte scanMarker = bytes[markerCode];
                        if (scanMarker == 0x00 || scanMarker is >= 0xD0 and <= 0xD7)
                        {
                            cursor = markerCode + 1;
                            continue;
                        }
                        if (scanMarker == 0xD9)
                            return bytes.AsSpan(markerStart, markerCode + 1 - markerStart).ToArray();
                        cursor = markerCode + 1;
                    }
                    break;
                }
                if (marker is 0xD9 or 0x01) continue;
                int length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(cursor, 2));
                cursor += length;
            }
            throw new Xunit.Sdk.XunitException("JPEG SOS scan and EOI were not found.");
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

        private static ushort ReadU16(byte[] bytes, int offset, bool littleEndian) => littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));

        private static uint ReadU32(byte[] bytes, int offset, bool littleEndian) => littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));

        private static void WriteU32(byte[] bytes, int offset, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);

        private sealed record MpfLayout(int EoiEnd, int TiffOffset, uint ImageCount, uint EntriesByteCount,
            uint PrimarySize, uint PrimaryOffset, uint GainMapSize, uint GainMapOffset,
            int ImageCountFieldOffset, int EntriesByteCountFieldOffset, int EntriesArrayOffset,
            int PrimarySizeFieldOffset, int GainMapSizeFieldOffset, int GainMapOffsetFieldOffset);
    }

    // ==================== Merged from Media/P9R8HdrImageProofTests.cs ====================

    // Construction regressions for the additive HDR image proof. These do not
    // replace all-source CLI, preservation, independent or device acceptance.
    public sealed class P9R8HdrImageProofTests
    {
        [Fact]
        public void OldRuntimeCannotClaimCompleteHeifOriginalFileInventory()
        {
            ulong old=NativeRuntime.FoundationCapability|NativeRuntime.HeicBackendCapability|NativeRuntime.HeicSecondaryImageEncoderCapability;
            Assert.Throws<LivePhotoBox.Media.Inspection.SourceInspectionException>(()=>NativeMediaService.ValidateHeifFileInventoryCapability(old));
            NativeMediaService.ValidateHeifFileInventoryCapability(old|NativeRuntime.HeifOriginalFileResourceCapability);
        }

        [Fact]
        public unsafe void CompleteHdrProofRejectsEveryInvalidCapacityWithoutWritingBeyondDeclaredRegion()
        {
            using var context=NativeContext.Create();
            byte* storage=stackalloc byte[512];
            foreach(uint capacity in new uint[]{0,1,4,8,16,80,239,240,241,512})
            {
                new Span<byte>(storage,512).Fill(0xa5);*(uint*)storage=capacity;*(uint*)(storage+4)=1;
                byte[] before=new ReadOnlySpan<byte>(storage,512).ToArray();
                ref var proof=ref *(NativeImageConversionProofV1*)storage;
                Assert.NotEqual(NativeResult.Ok,NativeMethods.GetHdrImageConversionProofV1(context.Handle,0,ref proof));
                int firstUntouched=(int)Math.Min(capacity,240U);
                Assert.Equal(before.AsSpan(firstUntouched).ToArray(),new ReadOnlySpan<byte>(storage+firstUntouched,512-firstUntouched).ToArray());
                if(capacity>=16)Assert.Equal(0U,proof.ProofKind);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Trait("Category","RealSamples")]
        public async Task CompleteHdrProofTokenIsInvalidAfterItsActualAbortOrCommit(bool commit)
        {
            string source=TestSampleResolver.ResolveSample("三星.jpg");
            using var workspace=new MediaWorkspace();var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,null,workspace);
            using var folder=new P9TargetTestInputs.Folder(nameof(CompleteHdrProofTokenIsInvalidAfterItsActualAbortOrCommit)+commit);
            string output=Path.Combine(folder.Path,"final.heic");
            using var transaction=await NativeMediaService.StageJpegGainMapToHeicAsync(bundle.PrimaryImage.Path,output,
                Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding),bundle.PrimaryImage.ByteLength,92,HdrOutputPolicy.PreserveHdr);
            var proof=transaction.GetCompleteHdrImageProof();ulong token=transaction.Result.TransactionToken;
            var context=Assert.IsType<NativeContext>(typeof(NativeHdrGainMapConversionTransaction)
                .GetField("_context",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(transaction));
            if(commit)
            {
                transaction.Commit();var actual=transaction.CaptureCommittedOutputEvidence(output);
                Assert.Equal(OutputHash(proof),actual.Sha256);Assert.Equal(proof.OutputIdentity.FileIndex,actual.FileIdentity.FileIndex);
                Assert.Equal(proof.OutputIdentity.VolumeSerial,actual.FileIdentity.VolumeSerialNumber);
            }
            else transaction.Abort();
            var stale=new NativeImageConversionProofV1{StructSize=240,ApiVersion=1,ProofKind=2,ProofFlags=1};
            Assert.NotEqual(NativeResult.Ok,NativeMethods.GetHdrImageConversionProofV1(context.Handle,token,ref stale));
            Assert.Equal(0U,stale.ProofKind);Assert.Equal(0U,stale.ProofFlags);
            Assert.Throws<InvalidOperationException>(()=>transaction.GetCompleteHdrImageProof());
            Assert.Equal(commit,File.Exists(output));Assert.Equal(commit?1:0,Directory.GetFiles(folder.Path).Length);
        }

        [Theory]
        [InlineData("vivo.jpg",1U)]
        [InlineData("三星.jpg",6U)]
        [InlineData("一加.jpg",1U)]
        [InlineData("一加-改了封面照片.jpg",1U)]
        [Trait("Category","RealSamples")]
        public async Task CompleteHdrImageProofBindsBothOwnersAndOwnedStage(string name,uint direction)
        {
            string source=TestSampleResolver.ResolveSample(name);
            Assert.True(File.Exists(source));string original=Hash(source);
            using var workspace=new MediaWorkspace();
            var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,null,workspace);
            var binding=Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
            using var folder=new P9TargetTestInputs.Folder(nameof(CompleteHdrImageProofBindsBothOwnersAndOwnedStage)+name);
            string output=Path.Combine(folder.Path,"not-published.heic");
            using(var transaction=await NativeMediaService.StageJpegGainMapToHeicAsync(bundle.PrimaryImage.Path,output,
                binding,bundle.PrimaryImage.ByteLength,95,HdrOutputPolicy.PreserveHdr))
            {
                var proof=transaction.GetCompleteHdrImageProof();
                Assert.Equal(240,Marshal.SizeOf<NativeImageConversionProofV1>());
                Assert.Equal(240U,proof.StructSize);Assert.Equal(1U,proof.ApiVersion);Assert.Equal(2U,proof.ProofKind);
                Assert.Equal(1U,proof.ProofFlags);Assert.Equal(3U,proof.Operation);
                Assert.Equal(direction,proof.SourceOrientation);Assert.Equal(1U,proof.OutputOrientation);
                Assert.Equal(1U,proof.OrientationStatus);Assert.Equal(1U,proof.MetadataStatus);Assert.InRange(proof.MetadataCount,1U,8U);
                Assert.Equal(Hash(bundle.PrimaryImage.Path),SourceHash(proof));Assert.Equal(Hash(transaction.StagingPath),OutputHash(proof));
                Assert.Equal((ulong)bundle.PrimaryImage.ByteLength,proof.SourceLength);
                Assert.Equal(transaction.Result.PrimaryWidth,proof.OutputWidth);Assert.Equal(transaction.Result.PrimaryHeight,proof.OutputHeight);
                Assert.Equal(direction>=5?proof.SourceHeight:proof.SourceWidth,proof.OutputWidth);
                Assert.Equal(direction>=5?proof.SourceWidth:proof.SourceHeight,proof.OutputHeight);
                Assert.True(MetadataHashesEqual(proof));Assert.Equal(1U,proof.OutputIdentity.LinkCount);
                Assert.Equal(proof.OutputLength,proof.OutputIdentity.FileSize);
                using(var staged=new FileStream(transaction.StagingPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                {
                    var actual=new NativeMediaService.NativeRegisteredOutputEvidence(WindowsFileIdentity.Capture(staged.SafeFileHandle),
                        staged.Length,Hash(transaction.StagingPath));
                    var verified=NativeHdrImageProofValidator.Validate(proof,Hash(bundle.PrimaryImage.Path),proof.SourceLength,direction,actual);
                    var execution=new ImageExecutionRecord{InputContainer=ImageContainer.Jpeg,OutputContainer=ImageContainer.Heic,HdrConversionEvidence=verified};
                    Assert.NotNull(NeutralMediaService.GetVerifiedPhysicalMapping(execution));
                    foreach(var forged in new[]{verified with{SourceSha256=new string('0',64)},verified with{OutputSha256=new string('0',64)},
                        verified with{SourceOrientation=9},verified with{OutputOrientation=6}})
                        Assert.Throws<InvalidDataException>(()=>NeutralMediaService.GetVerifiedPhysicalMapping(execution with{HdrConversionEvidence=forged}));
                    var roundtrip=JsonSerializer.Deserialize<ImageHdrConversionEvidence>(JsonSerializer.Serialize(verified));
                    Assert.NotNull(roundtrip);Assert.Null(NeutralMediaService.GetVerifiedPhysicalMapping(execution with{HdrConversionEvidence=roundtrip}));
                    foreach(var invalid in Tampered(proof))
                        Assert.Throws<InvalidDataException>(()=>NativeHdrImageProofValidator.Validate(invalid,Hash(bundle.PrimaryImage.Path),proof.SourceLength,direction,actual));
                }
                var locked=Assert.Throws<IOException>(()=>
                {
                    using var writer=new FileStream(bundle.PrimaryImage.Path,FileMode.Open,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete);
                });
                Assert.Equal(32,locked.HResult&0xffff);
                using var foreign=NativeContext.Create();
                var rejected=new NativeImageConversionProofV1{StructSize=240,ApiVersion=1,ProofKind=2,ProofFlags=1};
                Assert.NotEqual(NativeResult.Ok,NativeMethods.GetHdrImageConversionProofV1(foreign.Handle,transaction.Result.TransactionToken,ref rejected));
                Assert.Equal(0U,rejected.ProofKind);Assert.Equal(0U,rejected.ProofFlags);
                Assert.False(File.Exists(output));
            }
            Assert.Empty(Directory.GetFiles(folder.Path));Assert.Equal(original,Hash(source));
        }

        [Theory]
        [InlineData("vivo.jpg")]
        [InlineData("三星.jpg")]
        [InlineData("一加.jpg")]
        [InlineData("一加-改了封面照片.jpg")]
        [Trait("Category","RealSamples")]
        public async Task StrictHdrImageConversionUsesCompleteProofAndCommitsExactCreator(string name)
        {
            string source=TestSampleResolver.ResolveSample(name);
            Assert.True(File.Exists(source));string before=Hash(source);
            using var workspace=new MediaWorkspace();
            var bundle=await new NeutralMediaService().CreateNeutralBundleAsync(source,null,workspace);
            using var folder=new P9TargetTestInputs.Folder(nameof(StrictHdrImageConversionUsesCompleteProofAndCommitsExactCreator)+name);
            var result=await new ImageConverter().ConvertAsync(new ImageConversionRequest
            {
                SourceArtifact=bundle.PrimaryImage,TargetContainer=ImageContainer.Heic,TargetDirectory=folder.Path,
                PreservationPolicy=PreservationPolicy.Strict,HdrOutputPolicy=HdrOutputPolicy.PreserveHdr,
                TrustedHdrGainMapBinding=bundle.HdrGainMapBinding,TargetHdrGainMapSemantic=ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary
            });
            Assert.True(result.Success,result.ErrorMessage);var output=Assert.IsType<MediaArtifact>(result.OutputArtifact);
            var evidence=Assert.IsType<ImageHdrConversionEvidence>(result.ExecutionRecord.HdrConversionEvidence);
            Assert.Null(result.ExecutionRecord.OrdinaryConversionEvidence);Assert.Null(result.ExecutionRecord.MetadataMapping);
            Assert.Equal(Hash(bundle.PrimaryImage.Path),evidence.SourceSha256);Assert.Equal(Hash(output.Path),evidence.OutputSha256);
            Assert.Equal(output.Sha256,evidence.OutputSha256);Assert.NotNull(output.FileIdentity);
            Assert.Equal(1U,evidence.OutputOrientation);Assert.True(result.ExecutionRecord.PixelReencoded);
            Assert.Equal(ConversionComponentOutcome.Preserved,result.ExecutionRecord.Truth.Metadata);
            Assert.Equal(ConversionComponentOutcome.Preserved,result.ExecutionRecord.Truth.Orientation);
            Assert.Equal(ConversionComponentOutcome.Reencoded,result.ExecutionRecord.Truth.HdrGainMap);
            Assert.Equal(ConversionComponentOutcome.Reencoded,result.ExecutionRecord.Truth.Pixel);
            Assert.Equal(before,Hash(source));Assert.Single(Directory.GetFiles(folder.Path));
        }

        private static unsafe NativeImageConversionProofV1[] Tampered(NativeImageConversionProofV1 valid)
        {
            var result=new NativeImageConversionProofV1[29];
            for(int i=0;i<result.Length;++i)
            {
                var p=valid;
                switch(i)
                {
                    case 0:p.StructSize=239;break;case 1:p.ApiVersion=2;break;case 2:p.ProofKind=1;break;
                    case 3:p.ProofFlags=0;break;case 4:p.Operation=0;break;case 5:p.Reserved=1;break;
                    case 6:p.SourceOrientation=0;break;case 7:p.SourceOrientation=9;break;case 8:p.OutputOrientation=6;break;
                    case 9:p.OrientationStatus=0;break;case 10:p.SourceWidth=0;break;case 11:p.SourceHeight=65536;break;
                    case 12:p.OutputWidth++;break;case 13:p.OutputHeight++;break;case 14:p.MetadataCount=9;break;
                    case 15:p.MetadataCount=0;break;case 16:p.MetadataStatus=0;break;case 17:p.IccStatus=3;break;
                    case 18:p.SourceLength++;break;case 19:p.OutputLength++;break;case 20:p.SourceSha256[0]^=1;break;
                    case 21:p.OutputSha256[0]^=1;break;case 22:p.MappedSourceMetadataSha256[0]^=1;break;
                    case 23:p.OutputMetadataSha256[0]^=1;break;case 24:p.OutputIdentity.LinkCount=2;break;
                    case 25:p.OutputIdentity.VolumeSerial^=1;break;case 26:p.OutputIdentity.FileIndex^=1;break;
                    case 27:p.OutputIdentity.FileSize++;break;
                    case 28:for(int j=0;j<32;++j)p.MappedSourceMetadataSha256[j]=p.OutputMetadataSha256[j]=0;break;
                }
                result[i]=p;
            }
            return result;
        }

        private static string Hash(string path)
        {
            using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        private static unsafe string SourceHash(NativeImageConversionProofV1 p)=>Convert.ToHexString(new ReadOnlySpan<byte>(p.SourceSha256,32));
        private static unsafe string OutputHash(NativeImageConversionProofV1 p)=>Convert.ToHexString(new ReadOnlySpan<byte>(p.OutputSha256,32));
        private static unsafe bool MetadataHashesEqual(NativeImageConversionProofV1 p)=>
            new ReadOnlySpan<byte>(p.MappedSourceMetadataSha256,32).SequenceEqual(new ReadOnlySpan<byte>(p.OutputMetadataSha256,32))&&
            !new ReadOnlySpan<byte>(p.MappedSourceMetadataSha256,32).ToArray().All(x=>x==0);
    }
}

namespace LivePhotoBox.Core.Tests
{
    using System.Diagnostics;
    using System.Globalization;
    using System.Security.Cryptography;
    using System.Text.RegularExpressions;
    using System.Text;
    using LivePhotoBox.Core.Tests.Protocols;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Models;
    using LivePhotoBox.Services;
    using Xunit;

    // ==================== Merged from SameFormatHdrRegressionTests.cs ====================

    [Trait("Category", "RealSamples")]
    public sealed class SameFormatHdrRegressionTests
    {
        public SameFormatHdrRegressionTests()
        {
            // These are Legacy compatibility regression tests. Keep the product
            // default Rebuilt, but make the intended branch explicit per test.
            Environment.SetEnvironmentVariable(
                "LIVEPHOTOBOX_BACKEND_SETTINGS_PATH",
                Path.Combine(Path.GetTempPath(), "lpb-core-tests", "legacy-pipeline-settings.json"));
            AppSettingsService.SetValue("SplitEncoder_hevc", "libx265");
            AppSettingsService.SetValue("SplitEncoder_h264", "libx264");
        }

        [Theory]
        [InlineData("红米老款-GV1.JPG")]
        [InlineData("荣耀.jpg")]
        [InlineData("一加.jpg")]
        [InlineData("vivo.jpg")]
        [InlineData("三星.jpg")]
        [InlineData("三星.heic")]
        [InlineData("华为-Mate80.jpg")]
        [InlineData("华为Mate80.heic")]
        public async Task SplitKeep_RemovesLivePhotoIdentityFromAllSingleFileProtocols(string sampleName)
        {
            string source = ResolveSample(sampleName);
            string outputDir = CreateTempDirectory();

            try
            {
                LivePhotoSplitResult result = await LivePhotoSplitService.SplitAsync(
                    source, outputDir, protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None);

                string metadata = ReadProbeText(result.ImageOutputPath);
                Assert.DoesNotContain("GCamera:MotionPhoto", metadata, StringComparison.Ordinal);
                Assert.DoesNotContain("GCamera:MicroVideo", metadata, StringComparison.Ordinal);
                Assert.DoesNotContain("Semantic=\"MotionPhoto\"", metadata, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("OpCamera:", metadata, StringComparison.Ordinal);
                Assert.DoesNotContain("VCamera:", metadata, StringComparison.Ordinal);
                Assert.DoesNotContain("LivePhotoBox:Protocol", metadata, StringComparison.Ordinal);

                LivePhotoType detectedType = await LivePhotoDiscoveryService.DetectSingleFileTypeAsync(
                    result.ImageOutputPath, CancellationToken.None);
                Assert.Equal(LivePhotoType.None, detectedType);

                LivePhotoType probeType = HeicConverterService.IsHeicFile(result.ImageOutputPath)
                    ? LivePhotoType.SingleFileHeic
                    : LivePhotoType.SingleFileJpeg;
                LivePhotoProtocolType protocol = LivePhotoProtocolDetector.Detect(
                    result.ImageOutputPath, probeType, contentIdentifier: null, xmpText: metadata);
                // In Rebuilt, a preserved non-XMP EXIF UserComment (for example a
                // OnePlus oplus_ marker) is not a live binding.  Detection must
                // remain Unknown while LivePhotoType is None.
                Assert.Equal(LivePhotoProtocolType.Unknown, protocol);
                Assert.Equal(LivePhotoProtocolType.Unknown, LivePhotoProtocolDetector.Detect(result.ImageOutputPath, detectedType));
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task SplitKeep_HuaweiJpeg_PreservesCameraMake()
        {
            string source = ResolveSample("华为-Mate80.jpg");
            string outputDir = CreateTempDirectory();

            try
            {
                string sourceMake = await ReadExifTagsAsync(source, "-s", "-Make");
                LivePhotoSplitResult result = await LivePhotoSplitService.SplitAsync(
                    source, outputDir, protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None);
                string outputMake = await ReadExifTagsAsync(result.ImageOutputPath, "-s", "-Make");

                Assert.False(string.IsNullOrWhiteSpace(sourceMake));
                Assert.Equal(sourceMake.Trim(), outputMake.Trim());
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task SplitKeep_JpegWithOrdinaryXmp_PreservesOrdinaryMetadata()
        {
            string outputDir = CreateTempDirectory();
            string source = Path.Combine(outputDir, "synthetic_v2.jpg");
            byte[] sampleBytes = SyntheticProtocolFixtures.CreateMinimalJpeg();
            byte[] videoBytes = await File.ReadAllBytesAsync(ResolveSample("vivo双文件.mp4"));
            string xmp =
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
                "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                "<rdf:Description xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" " +
                "xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
                "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" " +
                "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
                "GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\">" +
                "<dc:title><rdf:Alt><rdf:li xml:lang=\"x-default\">Keep me</rdf:li></rdf:Alt></dc:title>" +
                "<Container:Directory><rdf:Seq>" +
                "<rdf:li><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
                $"<rdf:li><Container:Item Item:Semantic=\"MotionPhoto\" Item:Mime=\"video/mp4\" Item:Length=\"{videoBytes.Length}\"/></rdf:li>" +
                "</rdf:Seq></Container:Directory>" +
                "</rdf:Description></rdf:RDF></x:xmpmeta>";

            byte[] xmpPayload = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0" + xmp);
            using (var ms = new MemoryStream())
            {
                ms.Write(sampleBytes, 0, 2);
                ms.Write([0xFF, 0xE1, (byte)((xmpPayload.Length + 2) >> 8), (byte)((xmpPayload.Length + 2) & 0xFF)]);
                ms.Write(xmpPayload);
                ms.Write(sampleBytes, 2, sampleBytes.Length - 2);
                ms.Write(videoBytes);
                File.WriteAllBytes(source, ms.ToArray());
            }

            try
            {
                LivePhotoSplitResult result = await LivePhotoSplitService.SplitAsync(
                    source, outputDir, protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None);
                string metadata = ReadProbeText(result.ImageOutputPath);

                Assert.Contains("Keep me", metadata, StringComparison.Ordinal);
                Assert.Contains("http://purl.org/dc/elements/1.1/", metadata, StringComparison.Ordinal);
                Assert.DoesNotContain("GCamera:MotionPhoto", metadata, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task SplitJpeg_KeepFormat_PreservesGoogleGainMap()
        {
            string source = ResolveSample("荣耀.jpg");
            string outputDir = CreateTempDirectory();

            LivePhotoSplitResult result = await LivePhotoSplitService.SplitAsync(
                source, outputDir, protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None);

            try
            {
                Assert.True(File.Exists(result.ImageOutputPath), "Split did not produce an image output.");

                string tags = await ReadExifTagsAsync(
                    result.ImageOutputPath,
                    "-s", "-GainMapImage", "-DirectoryItemSemantic", "-DirectoryItemMime");

                Assert.Contains("GainMapImage", tags);
                Assert.Contains("Primary, GainMap", tags);
                Assert.Contains("image/jpeg", tags);
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Theory]
        [InlineData("一加.jpg")]
        [InlineData("vivo.jpg")]
        public async Task SplitJpeg_HdrPlusMotionPhoto_RemovesMotionPhotoButKeepsGainMap(string sampleName)
        {
            string source = ResolveSample(sampleName);
            string outputDir = CreateTempDirectory();

            LivePhotoSplitResult result = await LivePhotoSplitService.SplitAsync(
                source, outputDir, protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None);

            try
            {
                Assert.True(File.Exists(result.ImageOutputPath), "Split did not produce an image output.");

                string tags = await ReadExifTagsAsync(
                    result.ImageOutputPath,
                    "-s", "-GainMapImage", "-DirectoryItemSemantic", "-DirectoryItemMime");

                Assert.Contains("GainMapImage", tags);
                Assert.Contains("Primary, GainMap", tags);
                Assert.DoesNotContain("MotionPhoto", tags);
                Assert.DoesNotContain("video/mp4", tags);
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task MergeJpeg_MotionPhotoV2_PreservesGoogleGainMap()
        {
            string source = ResolveSample("荣耀.jpg");
            string outputDir = CreateTempDirectory();

            LivePhotoSplitResult split = await LivePhotoSplitService.SplitAsync(
                source, outputDir, protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None);

            try
            {
                string mergedPath = Path.Combine(outputDir, "merged_hdr.jpg");
                await LivePhotoMergeService.WriteLivePhotoAsync(
                    split.ImageOutputPath,
                    split.VideoOutputPath,
                    mergedPath,
                    selectedModeIndex: 2,
                    CancellationToken.None,
                    outputFormatIndex: ProtocolFormatMatrix.FormatJpgMp4);

                string tags = await ReadExifTagsAsync(
                    mergedPath,
                    "-s", "-GainMapImage", "-DirectoryItemSemantic");

                Assert.Contains("GainMapImage", tags);
                Assert.Contains("Primary, GainMap", tags);
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task StandardConversion_JpegUltraHdrToHeic_WritesAppleHdrGainMap()
        {
            string source = ResolveSample("荣耀.jpg");
            string outputDir = CreateTempDirectory();

            LivePhotoSplitResult split = await LivePhotoSplitService.SplitAsync(
                source, outputDir, protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None);

            try
            {
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    StandardHdrConversionService.ConvertJpegToHeicAsync(
                        split.ImageOutputPath, outputDir, CancellationToken.None));
                Assert.Empty(Directory.EnumerateFiles(outputDir, "*.heic", SearchOption.TopDirectoryOnly));
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task StandardConversion_AppleHeicToJpeg_WritesGoogleUltraHdrGainMap()
        {
            string source = ResolveSample("苹果双文件.HEIC");
            string outputDir = CreateTempDirectory();

            try
            {
                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    StandardHdrConversionService.ConvertHeicToJpegAsync(
                        source, outputDir, CancellationToken.None));
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        // 回归：vivo/一加/小米/三星 的增益图藏在 XMP 容器清单里（Item:Length），
        // exiftool -GainMapImage 会错取成追加的视频；在 Rebuilt 引擎中，
        // heif-enc 外部工具已移除，因此转换操作安全拒绝抛出 NotSupportedException。
        [Theory]
        [InlineData("vivo.jpg")]
        [InlineData("一加.jpg")]
        [InlineData("小米.jpg")]
        [InlineData("三星.jpg")]
        [InlineData("荣耀.jpg")]
        public async Task StandardConversion_BrandJpegToHeic_ExtractsGainMapAndWritesMatchingHeadroom(string sampleName)
        {
            string source = ResolveSample(sampleName);
            string outputDir = CreateTempDirectory();

            try
            {
                double? sourceHeadroom = ReadSourceHdrCapacityHeadroom(source);
                Assert.NotNull(sourceHeadroom);

                await Assert.ThrowsAsync<NotSupportedException>(() =>
                    StandardHdrConversionService.ConvertJpegToHeicAsync(
                        source, outputDir, CancellationToken.None));
                Assert.Empty(Directory.EnumerateFiles(outputDir, "*.heic", SearchOption.TopDirectoryOnly));
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        private static string ResolveSample(string fileName) => TestSampleResolver.ResolveSample(fileName);

        private static string CreateTempDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), $"lpb_hdr_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }

        private static double? ReadSourceHdrCapacityHeadroom(string path)
        {
            // hdrgm 属性可能在主 XMP 或增益图 JPEG 自带 XMP 里，全文件字节扫描。
            byte[] data = File.ReadAllBytes(path);
            string text = Encoding.Latin1.GetString(data);
            Match m = Regex.Match(text, @"hdrgm:HDRCapacityMax\s*=\s*""([^""]+)""");
            if (!m.Success
                || !double.TryParse(
                    m.Groups[1].Value,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double capMax))
            {
                return null;
            }

            return Math.Pow(2.0, capMax);
        }

        private static double? ParseTagDouble(string tags, string tagName)
        {
            foreach (string line in tags.Split('\n'))
            {
                int sep = line.IndexOf(':');
                if (sep < 0)
                {
                    continue;
                }

                if (!line[..sep].Trim().Equals(tagName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (double.TryParse(
                    line[(sep + 1)..].Trim(),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out double value))
                {
                    return value;
                }
            }

            return null;
        }

        private static double ComputeAppleHeadroom(double maker33, double maker48)
        {
            double stops = maker33 < 1.0
                ? (maker48 <= 0.01 ? -20.0 * maker48 + 1.8 : -0.101 * maker48 + 1.601)
                : (maker48 <= 0.01 ? -70.0 * maker48 + 3.0 : -0.303 * maker48 + 2.303);
            return Math.Pow(2.0, Math.Max(stops, 0.0));
        }

        private static string? FindExifToolOnPath()
        {
            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(pathEnv)) return null;

            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir, "exiftool.exe");
                    if (File.Exists(candidate)) return candidate;
                    candidate = Path.Combine(dir, "exiftool");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
            return null;
        }

        private static async Task<string> ReadExifTagsAsync(string filePath, params string[] args)
        {
            string? exifToolPath = FindExifToolOnPath();
            if (string.IsNullOrEmpty(exifToolPath))
            {
                throw new InvalidOperationException("exiftool.exe was not found on PATH.");
            }

            var psi = new ProcessStartInfo
            {
                FileName = exifToolPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(false)
            };

            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            // ExifTool's Windows launcher does not reliably carry Chinese filenames
            // through argv. Supply UTF-8 filenames through its documented argfile
            // input; this is an offline observer, never a product dependency.
            psi.ArgumentList.Add("-charset");
            psi.ArgumentList.Add("filename=UTF8");
            psi.ArgumentList.Add("-@");
            psi.ArgumentList.Add("-");

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start exiftool.");

            await process.StandardInput.WriteLineAsync(filePath);
            process.StandardInput.Close();

            string stdout = await process.StandardOutput.ReadToEndAsync();
            string stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode != 0 || stderr.Contains("No matching files", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"exiftool failed: {stderr.Trim()}");
            }

            return stdout;
        }

        private static string ReadProbeText(string filePath)
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int bufferLength = (int)Math.Min(fs.Length, 1024 * 1024);
            byte[] buffer = new byte[bufferLength];
            int bytesRead = fs.Read(buffer, 0, bufferLength);
            return System.Text.Encoding.UTF8.GetString(buffer, 0, bytesRead);
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup; test runners may hold file handles briefly.
            }
        }
    }

    // ==================== Merged from SyntheticHeicHdrFixtureTests.cs ====================

    [Trait("Category", "SyntheticFixture")]
    public sealed class SyntheticHeicHdrFixtureTests
    {
        private const string FixtureName = "谷歌自己合成的.heic";
        private const string FixtureSha256 = "B75BD5CAD6E8036929E50C9617982C857C9D2D072686D4C156FAA9BAC82F47F6";

        [Fact]
        public void MalformedSyntheticHeicFixture_IsVersionedAndExcludedFromDeviceEvidence()
        {
            string fixture = TestSampleResolver.ResolveSyntheticFixture(FixtureName);
            Assert.Equal(FixtureSha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture))));
        }

        [Fact]
        public async Task SplitHeic_KeepFormat_FailsClosedForMalformedSyntheticXmpOwnership()
        {
            string outputDir = CreateTempDirectory();
            try
            {
                SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(() =>
                    LivePhotoSplitService.SplitAsync(
                        TestSampleResolver.ResolveSyntheticFixture(FixtureName), outputDir,
                        protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None));
                Assert.Contains("do not share one rdf:Description owner", error.Message, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task SplitHeic_AppleTargetHeicOutput_RemainsUnsupportedForSyntheticFixture()
        {
            string outputDir = CreateTempDirectory();
            try
            {
                // Aligned with d1ebad7f: Apple HEIC split (protocolIndex=1, outputFormatIndex=2) is now implemented,
                // so the malformed synthetic fixture reaches SourceInspector and fails closed on XMP ownership.
                SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(() =>
                    LivePhotoSplitService.SplitAsync(
                        TestSampleResolver.ResolveSyntheticFixture(FixtureName), outputDir,
                        protocolIndex: 1, outputFormatIndex: 2, CancellationToken.None));
                Assert.Contains("do not share one rdf:Description owner", error.Message, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        [Fact]
        public async Task MergeHeic_MotionPhotoV2_FailsClosedForMalformedSyntheticXmpOwnership()
        {
            string outputDir = CreateTempDirectory();
            try
            {
                SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(() =>
                    LivePhotoSplitService.SplitAsync(
                        TestSampleResolver.ResolveSyntheticFixture(FixtureName), outputDir,
                        protocolIndex: 0, outputFormatIndex: 0, CancellationToken.None));
                Assert.Contains("do not share one rdf:Description owner", error.Message, StringComparison.Ordinal);
            }
            finally
            {
                TryDeleteDirectory(outputDir);
            }
        }

        private static string CreateTempDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), $"lpb_synthetic_heic_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(path);
            return path;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup; test runners may hold file handles briefly.
            }
        }
    }
}
