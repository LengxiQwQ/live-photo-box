using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Xml.Linq;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P9R3RealFamilyTests.cs ====================

// Every input is a frozen cache copy. These tests deliberately fail when the
// production Neutral pipeline cannot represent a required asset or timestamp.
// They never remove a carrier or fill unknown capture time from current cover.
public sealed class P9R3RealFamilyTests
{
    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("红米老款-GV1.JPG", TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMp4, false)]
    [InlineData("红米老款-GV1.JPG", TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMov, false)]
    [InlineData("红米老款-GV1.JPG", TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4, false)]
    [InlineData("小米.jpg", TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4, true)]
    [InlineData("oppo.jpg", TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4, false)]
    [InlineData("一加.jpg", TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4, true)]
    [InlineData("一加-改了封面照片.jpg", TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4, false)]
    [InlineData("一加-改了封面照片.jpg", TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4, false)]
    public async Task CachedRealSourceThroughActualNeutralPipelineAndStructuredFamily(
        string filename, TargetProtocol target, OutputMediaFormat format, bool requireGainMap)
    {
        string source = GetExistingSamplePath(filename);
        string before = Hash(source);
        string caseId = Safe(filename) + "-" + target + "-" + format;
        string evidence = CaseDirectory(caseId);
        using var workspace = new MediaWorkspace();
        NeutralMediaBundle? bundle = null;
        try
        {
            var profile = OutputProfile.Create(target, format);
            bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null,
                workspace, profile.MediaRequirement, PreservationPolicy.BestEffort);
            SavePrepared(bundle, evidence, "before");
            if (filename == "小米.jpg")
            {
                Assert.Null(bundle.Semantics.Orientation.PrimaryImage.ClockwiseRotationDegrees);
                Assert.Equal(NeutralReflection.Unknown, bundle.Semantics.Orientation.PrimaryImage.Reflection);
                Assert.Equal(NeutralEvidenceState.Unknown, bundle.Semantics.Orientation.PrimaryImage.RotationEvidence);
                Assert.Equal(NeutralEvidenceState.Unknown, bundle.Semantics.Orientation.PrimaryImage.ReflectionEvidence);
                Assert.Null(bundle.PreparationExecution?.Image);
            }
            Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path)).Protocol);
            if (requireGainMap) Assert.NotNull(bundle.Semantics.GainMap);
            if (filename.Contains("改了封面", StringComparison.Ordinal))
                Assert.Contains(bundle.Semantics.AuxiliaryMedia, row => row.Semantic == "Original");
            if (target == TargetProtocol.OppoLivePhoto)
                Assert.True(bundle.Semantics.Timing.PrimaryTimestampUs.HasValue,
                    "Actual Neutral preparation did not establish original capture time; do not invent it from cover.");
            if (target == TargetProtocol.GoogleMicroVideoV1)
                Assert.True(bundle.Semantics.Timing.CoverTimestampUs.HasValue,
                    "Actual Neutral preparation did not establish a V1 writable known cover.");
            await PublishAndCheck(bundle, profile, evidence);
            SavePrepared(bundle, evidence, "after");
        }
        catch (Exception ex)
        {
            SaveFailure(evidence, ex, bundle);
            throw;
        }
        finally
        {
            string after = Hash(source);
            WriteJson(Path.Combine(evidence, "source-before-after.json"), new
            { source, before, after, exactBytesUnchanged = before == after, classification = "RealSample cached original; production Neutral preparation" });
            Assert.Equal(before, after);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task RealEmbeddedGainMapAndMaterializedMirrorAreOneSemanticAsset()
    {
        string source = GetExistingSamplePath("小米.jpg"), before = Hash(source);
        string evidence = CaseDirectory(nameof(RealEmbeddedGainMapAndMaterializedMirrorAreOneSemanticAsset));
        using var workspace = new MediaWorkspace();
        NeutralMediaBundle? bundle = null;
        try
        {
            var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
            bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace,
                profile.MediaRequirement, PreservationPolicy.BestEffort);
            SavePrepared(bundle, evidence, "initial-neutral");
            NeutralAuxiliarySemantics gain = Assert.IsType<NeutralAuxiliarySemantics>(bundle.Semantics.GainMap);
            Assert.True(gain.Representation is NeutralAuxiliaryRepresentation.Embedded or NeutralAuxiliaryRepresentation.Both,
                "Required real source did not produce an embedded GainMap; cannot fabricate Both ownership.");
            var row = Assert.Single(bundle.Manifest, item => item.Semantic == "GainMap");
            Assert.True(row.OwnerByteOffset.HasValue);
            var facts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
            // Legacy JPEG facts do not populate the HEIF-specific GraphComplete
            // flag. Do not manufacture it: Native will independently reconstruct
            // JPEG Directory/MPF ownership before accepting the Both request.
            var actual = Assert.Single(facts.AuxiliaryItems, item => item.IsPresent &&
                (bundle.PrimaryImage.ImageContainer == ImageContainer.Jpeg || item.GraphComplete) &&
                item.Semantic == "GainMap" && item.OwnerIdentity == row.OwnerIdentity &&
                item.Relationship == row.Relationship && item.StableIdentity == row.StableIdentity &&
                item.ByteOffset == row.OwnerByteOffset && item.ByteLength == row.ByteLength &&
                string.Equals(item.Sha256, row.Sha256, StringComparison.OrdinalIgnoreCase));
            string mirror = Path.Combine(evidence, "gainmap-materialized.jpg");
            CopyRange(bundle.PrimaryImage.Path, actual.ByteOffset, actual.ByteLength, mirror);
            Assert.Equal(row.Sha256.ToUpperInvariant(), Hash(mirror));
            var artifact = new MediaArtifact
            {
                Path = mirror, Kind = MediaArtifactKind.GainMap, ImageContainer = row.ImageContainer,
                ImageCodec = row.ImageCodec, ByteLength = row.ByteLength, Sha256 = row.Sha256,
                FileIdentity = WindowsFileIdentity.Capture(mirror)
            };
            var descriptors = bundle.AuxiliaryMedia.Where(item => item.Semantic != "GainMap").ToList();
            descriptors.Add(new AuxiliaryMediaDescriptor
            {
                ArtifactRole = MediaArtifactKind.GainMap, StableIdentity = gain.StableIdentity,
                Semantic = gain.Semantic, OwnerIdentity = gain.OwnerIdentity, Relationship = gain.Relationship,
                SourceIndex = actual.SourceIndex, SourceOffset = actual.ByteOffset, SourceLength = actual.ByteLength,
                SourceSha256 = actual.Sha256, ImageContainer = actual.Container, Codec = actual.Codec,
                Representation = AuxiliaryRepresentation.Materialized, Ownership = actual.Ownership,
                GraphComplete = actual.GraphComplete, ItemType = actual.ItemType,
                Dependencies = actual.Dependencies, MaterializedArtifact = artifact,
                PreservationOutcome = row.PreservationOutcome
            });
            bundle = bundle with
            {
                GainMap = artifact, GainMapRepresentation = GainMapRepresentation.Both,
                AuxiliaryMedia = descriptors,
                Manifest = bundle.Manifest.Select(item => item.Semantic == "GainMap" ? item with
                {
                    Path = mirror, SemanticRepresentation = NeutralAuxiliaryRepresentation.Both,
                    GainMapRepresentation = GainMapRepresentation.Both
                } : item).ToArray(),
                Semantics = bundle.Semantics with { GainMap = gain with { Representation = NeutralAuxiliaryRepresentation.Both } }
            };
            SavePrepared(bundle, evidence, "before");
            var report = await PublishAndCheck(bundle, profile, evidence);
            Assert.Equal(1u, report.Observed.ObservedAuxiliaryCount);
            Assert.Equal(1u, report.ObservedV2!.Value.AuxiliaryCount);
            SavePrepared(bundle, evidence, "after");
            Assert.Equal(row.Sha256.ToUpperInvariant(), Hash(mirror));
        }
        catch (Exception ex) { SaveFailure(evidence, ex, bundle); throw; }
        finally
        {
            string after = Hash(source); WriteJson(Path.Combine(evidence, "source-before-after.json"), new { source, before, after });
            Assert.Equal(before, after);
        }
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task ApprovedProductionBackendPreparesRealHeicMovAndStructuredV2Publishes()
    {
        string evidence = CaseDirectory(nameof(ApprovedProductionBackendPreparesRealHeicMovAndStructuredV2Publishes));
        string image = Path.Combine(P9TargetTestInputs.Root, "neutral.jpg");
        string video = Path.Combine(P9TargetTestInputs.Root, "neutral.mov");
        Assert.True(File.Exists(image), image); Assert.True(File.Exists(video), video);
        string imageBefore = Hash(image), videoBefore = Hash(video);
        using var workspace = new MediaWorkspace();
        NeutralMediaBundle? bundle = null;
        try
        {
            var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.HeicMov);
            bundle = await new NeutralMediaService().CreateNeutralBundleAsync(image, video, workspace,
                profile.MediaRequirement, PreservationPolicy.BestEffort);
            Assert.Equal(ImageContainer.Heic, bundle.PrimaryImage.ImageContainer);
            Assert.Equal(VideoContainer.Mov, bundle.MotionVideo!.VideoContainer);
            Assert.NotNull(bundle.PreparationExecution?.Image);
            Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path)).Protocol);
            SavePrepared(bundle, evidence, "before");
            var report = await PublishAndCheck(bundle, profile, evidence);
            Assert.Equal(3u, report.Observed.ObservedMediaFormat);
            // Derived negative: retain the actual produced HEVC image and all
            // extents, changing only the same-width major brand to AVIF.
            byte[] wrongBrand = File.ReadAllBytes(Path.Combine(evidence, "target.heic"));
            Assert.Equal("ftyp"u8.ToArray(), wrongBrand.AsSpan(4, 4).ToArray());
            "avif"u8.CopyTo(wrongBrand.AsSpan(8, 4));
            string wrongPath = Path.Combine(evidence, "derived-avif-brand.heic");
            File.WriteAllBytes(wrongPath, wrongBrand);
            using (var wrongReader = File.OpenRead(wrongPath))
            {
                var expected = new TargetValidationExpectations(2, 3, (uint)bundle.MotionVideo.VideoCodec,
                    bundle.Semantics.Timing.CoverTimestampUs) { UseV2 = true };
                var rejected = NativeTargetValidator.Observe(wrongReader, expected, CancellationToken.None);
                Assert.False(rejected.CanPublish);
                Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(rejected, expected));
                WriteJson(Path.Combine(evidence, "derived-avif-brand-rejection.json"), new
                { classification = "Synthetic same-width brand mutation of actual prepared HEVC output; not an AVIF sample", rejected });
            }
            SavePrepared(bundle, evidence, "after");
        }
        catch (Exception ex) { SaveFailure(evidence, ex, bundle); throw; }
        finally
        {
            WriteJson(Path.Combine(evidence, "source-before-after.json"), new
            { image, imageBefore, imageAfter = Hash(image), video, videoBefore, videoAfter = Hash(video) });
            Assert.Equal(imageBefore, Hash(image)); Assert.Equal(videoBefore, Hash(video));
        }
    }

    private static async Task<TargetValidationReport> PublishAndCheck(NeutralMediaBundle bundle, OutputProfile profile, string evidence)
    {
        uint target = profile.TargetProtocol switch
        {
            TargetProtocol.GoogleMicroVideoV1 => 1u, TargetProtocol.GoogleMotionPhotoV2 => 2u,
            TargetProtocol.OppoLivePhoto => 3u, _ => throw new InvalidDataException()
        };
        var aux = bundle.Semantics.AuxiliaryMedia.ToList();
        if (bundle.Semantics.GainMap is { } gain) aux.Add(gain);
        // Only protocol-defined target assets have a v2 expectation enum.
        // Ordinary semantic assets remain in the original bundle submitted to
        // production; verify their observed output bytes separately below.
        var expectations = aux.Select(item =>
        {
            var row = Assert.Single(bundle.Manifest, row => row.StableIdentity == item.StableIdentity && row.Semantic == item.Semantic);
            uint code = item.Semantic switch { "GainMap" => 1u, "Original" => 2u,
                "MiCameraSubimage" => 3u, "MiCameraLensWatermark" => 4u, _ => throw new InvalidDataException() };
            return new TargetAuxiliaryExpectation(code,
                (uint)row.ImageContainer, checked((ulong)row.ByteLength), row.Sha256);
        }).ToArray();
        string final = Path.Combine(evidence, profile.Format == OutputMediaFormat.HeicMov ? "target.heic" : "target.jpg");
        var before = new[] { bundle.PrimaryImage, bundle.MotionVideo! }.Select(a => new { a.Path, hash = Hash(a.Path) }).ToArray();
        string staging = Path.Combine(evidence, "stage"); Directory.CreateDirectory(staging);
        bool fresh = false;
        using var hook = new P9TargetPublicationTests.ReaderHook((stage, reader) =>
        { Assert.True(reader.Length > 0); fresh = true; });
        var receipt = await StructuredTargetWriterService.WriteAsync(bundle, profile, final, staging, true, CancellationToken.None);
        Assert.True(fresh);
        using var output = File.OpenRead(final);
        var expected = new TargetValidationExpectations(target, (uint)profile.Format, (uint)bundle.MotionVideo!.VideoCodec,
            bundle.Semantics.Timing.CoverTimestampUs)
        {
            UseV2 = true, PrimaryTimestampUs = target == 3 ? bundle.Semantics.Timing.PrimaryTimestampUs : null,
            Auxiliaries = expectations
        };
        var report = NativeTargetValidator.Observe(output, expected, CancellationToken.None);
        NativeTargetValidator.RequirePass(report, expected);
        Assert.Equal(receipt.Sha256, Hash(final)); Assert.Equal(report.Sha256, Hash(final));
        Assert.Equal((uint)expectations.Length, report.Observed.ObservedAuxiliaryCount);
        Assert.Equal(Hash(bundle.MotionVideo.Path), HashRange(final, checked((long)report.Observed.VideoOffset), checked((long)report.Observed.VideoLength)));
        var ordinary = aux.Where(item => item.Semantic is not ("GainMap" or "Original")).ToArray();
        if (ordinary.Length != 0)
        {
            var actualFacts = await new SourceInspector().InspectAsync(final);
            foreach (var semantic in ordinary)
            {
                var wanted = Assert.Single(bundle.Manifest, row => row.StableIdentity == semantic.StableIdentity && row.Semantic == semantic.Semantic);
                var observed = Assert.Single(actualFacts.AuxiliaryItems, item => item.IsPresent &&
                    item.Semantic == semantic.Semantic && item.Relationship == semantic.Relationship &&
                    item.ByteLength == wanted.ByteLength && string.Equals(item.Sha256, wanted.Sha256, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(wanted.Sha256.ToUpperInvariant(), HashRange(final, observed.ByteOffset, observed.ByteLength));
            }
        }
        foreach (var item in before) Assert.Equal(item.hash, Hash(item.Path));
        Assert.Empty(Directory.GetFiles(staging));
        WriteJson(Path.Combine(evidence, "publication-and-fresh-validation.json"), new
        { receipt, expected, actual = report.Observed, actualV2 = report.ObservedV2, final, sha256 = Hash(final), fresh,
            classification = "Actual structured service publication plus separate fresh Native observation; device NotRun" });
        return report;
    }

    private static void SavePrepared(NeutralMediaBundle bundle, string evidence, string label)
    {
        var paths = new[] { bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, bundle.GainMap?.Path }
            .Concat(bundle.AuxiliaryMedia.Select(item => item.MaterializedArtifact?.Path)).Where(path => path is not null)
            .Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string directory = Path.Combine(evidence, "prepared"); Directory.CreateDirectory(directory);
        var retained = paths.Select((path, index) =>
        {
            string destination = Path.Combine(directory, index + Path.GetExtension(path));
            File.Copy(path, destination, true);
            return new { originalPath = path, retainedPath = destination, byteLength = new FileInfo(path).Length, sha256 = Hash(path) };
        }).ToArray();
        WriteJson(Path.Combine(evidence, label + "-neutral-manifest.json"), new
        { bundle.Manifest, bundle.Semantics, bundle.PreservationCarriers, bundle.AuxiliaryMedia, bundle.PreparationExecution, retained });
    }
    private static void SaveFailure(string evidence, Exception ex, NeutralMediaBundle? bundle) =>
        WriteJson(Path.Combine(evidence, "failure.json"), new { type = ex.GetType().FullName, ex.Message, ex.StackTrace,
            manifest = bundle?.Manifest, semantics = bundle?.Semantics, carriers = bundle?.PreservationCarriers,
            classification = "Actual failure retained; no metadata/asset removed to qualify the input" });
    private static void WriteJson(string path, object value) => File.WriteAllText(path, JsonSerializer.Serialize(value,
        new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
    private static string CaseDirectory(string id)
    {
        string configured = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R3_OUTPUTS") ??
            Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r3-real-family");
        string path = Path.Combine(Path.GetFullPath(configured), Safe(id)); Directory.CreateDirectory(path); return path;
    }
    private static string GetExistingSamplePath(string filename)
    {
        string path = Path.Combine(W2EvidencePaths.CacheRoot, filename);
        Assert.True(File.Exists(path), "Required cached original is missing: " + path);
        var record = RealSampleCorpusManifest.GetRequiredSample(filename);
        Assert.Equal(record.ByteSize, new FileInfo(path).Length);
        Assert.Equal(record.Sha256.ToUpperInvariant(), Hash(path));
        return path;
    }
    private static string Safe(string value) => string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
    private static string Hash(string path)
    { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
    private static string HashRange(string path, long offset, long length)
    {
        using var stream = File.OpenRead(path); stream.Position = offset;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); byte[] buffer = new byte[65536];
        while (length > 0) { int n = stream.Read(buffer, 0, (int)Math.Min(length, buffer.Length)); Assert.True(n > 0); hash.AppendData(buffer, 0, n); length -= n; }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    private static void CopyRange(string source, long offset, long length, string destination)
    {
        using var input = File.OpenRead(source); input.Position = offset;
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None); byte[] buffer = new byte[65536];
        while (length > 0) { int n = input.Read(buffer, 0, (int)Math.Min(length, buffer.Length)); Assert.True(n > 0); output.Write(buffer, 0, n); length -= n; }
    }
}

// ==================== Merged from Media/P9R3StructuredFamilyTests.cs ====================

public sealed class P9R3StructuredFamilyTests
{
    [Theory]
    [Trait("Category", "Synthetic")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KnownLiveKeyInTopMetadataRejectsBeforeWriteAndAtFreshObservation(bool wrapUdta)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(KnownLiveKeyInTopMetadataRejectsBeforeWriteAndAtFreshObservation) + wrapUdta);
        var bundle = P9TargetTestInputs.Bundle(folder.Path);
        const string liveKey = "com.apple.quicktime.content.identifier";
        string ordinaryKey = new('x', liveKey.Length);
        byte[] metadata = MdtaMetadata(ordinaryKey);
        if (wrapUdta) metadata = Atom("udta", metadata);
        string videoPath = bundle.MotionVideo!.Path;
        File.WriteAllBytes(videoPath, File.ReadAllBytes(videoPath).Concat(metadata).ToArray());
        bundle = RebindVideo(bundle);
        string good = Path.Combine(folder.Path, "ordinary.jpg");
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        await StructuredTargetWriterService.WriteAsync(bundle, profile, good, folder.Path, false, CancellationToken.None);
        var expected = new TargetValidationExpectations(2, 0, 2, 0) { UseV2 = true };
        byte[] changed = File.ReadAllBytes(good);
        byte[] ordinary = Encoding.ASCII.GetBytes(ordinaryKey), live = Encoding.ASCII.GetBytes(liveKey);
        int at = changed.AsSpan().IndexOf(ordinary);
        Assert.True(at > 0); Assert.Equal(at, changed.AsSpan().LastIndexOf(ordinary));
        live.CopyTo(changed, at); // Identical width: all box and target lengths remain valid.
        string mutated = Path.Combine(folder.Path, "mutated-for-fresh-validation.jpg");
        File.WriteAllBytes(mutated, changed);
        using (var fresh = File.OpenRead(mutated))
        {
            var rejected = NativeTargetValidator.Observe(fresh, expected, CancellationToken.None);
            Assert.Equal(NativeResult.Ok, rejected.InvocationResult);
            Assert.False(rejected.CanPublish); Assert.Equal(126u, rejected.Observed.RuleId);
            Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(rejected, expected));
        }
        byte[] badVideo = File.ReadAllBytes(videoPath);
        at = badVideo.AsSpan().IndexOf(ordinary); Assert.True(at > 0);
        live.CopyTo(badVideo, at); File.WriteAllBytes(videoPath, badVideo);
        bundle = RebindVideo(bundle);
        string[] files = Directory.GetFiles(folder.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        string imageHash = Hash(bundle.PrimaryImage.Path), videoHash = Hash(videoPath);
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => StructuredTargetWriterService.WriteAsync(
            bundle, profile, Path.Combine(folder.Path, "rejected.jpg"), folder.Path, false, CancellationToken.None));
        Assert.Contains("Live metadata key", error.Message, StringComparison.Ordinal);
        Assert.Equal(files, Directory.GetFiles(folder.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray());
        Assert.Equal(imageHash, Hash(bundle.PrimaryImage.Path)); Assert.Equal(videoHash, Hash(videoPath));
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task ConsistentlyForgedDetachedRelationshipCannotAuthorizeMutation()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ConsistentlyForgedDetachedRelationshipCannotAuthorizeMutation));
        var bundle = WithDetachedOriginal(P9TargetTestInputs.Bundle(folder.Path), folder.Path);
        bundle = bundle with
        {
            Semantics = bundle.Semantics with { AuxiliaryMedia = bundle.Semantics.AuxiliaryMedia.Select(a => a with { Relationship = "gain-map" }).ToArray() },
            AuxiliaryMedia = bundle.AuxiliaryMedia.Select(a => a with { Relationship = "gain-map" }).ToArray(),
            Manifest = bundle.Manifest.Select(r => r.Semantic == "Original" ? r with { Relationship = "gain-map" } : r).ToArray()
        };
        string[] files = Directory.GetFiles(folder.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray();
        var before = files.ToDictionary(p => p, Hash);
        var error = await Assert.ThrowsAsync<IOException>(() => StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
            Path.Combine(folder.Path, "rejected.jpg"), folder.Path, false, CancellationToken.None));
        Assert.Contains("semantic/relationship", error.Message, StringComparison.Ordinal);
        Assert.Equal(files, Directory.GetFiles(folder.Path).OrderBy(p => p, StringComparer.Ordinal).ToArray());
        foreach (var file in before) Assert.Equal(file.Value, Hash(file.Key));
    }

    private static NeutralMediaBundle RebindVideo(NeutralMediaBundle bundle)
    {
        var video = bundle.MotionVideo! with { ByteLength = new FileInfo(bundle.MotionVideo!.Path).Length,
            Sha256 = Hash(bundle.MotionVideo.Path), FileIdentity = WindowsFileIdentity.Capture(bundle.MotionVideo.Path) };
        return bundle with { MotionVideo = video, Manifest = bundle.Manifest.Select(r => r.Role == "MotionVideo"
            ? r with { ByteLength = video.ByteLength, Sha256 = video.Sha256! } : r).ToArray() };
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static byte[] Atom(string type, params byte[][] parts)
    {
        byte[] body = parts.SelectMany(p => p).ToArray(), result = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(result, checked((uint)result.Length));
        Encoding.ASCII.GetBytes(type).CopyTo(result, 4); body.CopyTo(result, 8); return result;
    }
    private static byte[] MdtaMetadata(string key)
    {
        byte[] handler = new byte[24]; Encoding.ASCII.GetBytes("mdta").CopyTo(handler, 8);
        return Atom("meta", new byte[4], Atom("hdlr", handler),
            Atom("keys", new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 }, Atom("mdta", Encoding.ASCII.GetBytes(key))),
            Atom("ilst", Atom("\0\0\0\u0001", Atom("data", new byte[] { 0, 0, 0, 1, 0, 0, 0, 0 }, Encoding.ASCII.GetBytes("pair-a")))));
    }

    [Theory]
    [InlineData(1u, 0, NeutralReflection.None)]
    [InlineData(2u, 0, NeutralReflection.Horizontal)]
    [InlineData(3u, 180, NeutralReflection.None)]
    [InlineData(4u, 180, NeutralReflection.Horizontal)]
    [InlineData(5u, 90, NeutralReflection.Horizontal)]
    [InlineData(6u, 90, NeutralReflection.None)]
    [InlineData(7u, 270, NeutralReflection.Horizontal)]
    [InlineData(8u, 270, NeutralReflection.None)]
    [InlineData(4u, 0, NeutralReflection.Vertical)]
    [InlineData(7u, 90, NeutralReflection.Vertical)]
    [InlineData(2u, 180, NeutralReflection.Vertical)]
    [InlineData(5u, 270, NeutralReflection.Vertical)]
    public void EachCanonicalOrientationHonorsSeparateKnownChannels(uint orientation, int rotation, NeutralReflection reflection)
    {
        var report = OrientationReport(orientation, orientation);
        var expected = new TargetValidationExpectations(2, 0, 2, 0)
        {
            ImageRotationDegrees = rotation, ImageReflection = reflection,
            VideoRotationDegrees = rotation, VideoReflection = reflection
        };
        NativeTargetValidator.RequirePass(report, expected);
        Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(report,
            expected with { ImageRotationDegrees = (rotation + 90) % 360 }));
        Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(report,
            expected with { VideoReflection = reflection == NeutralReflection.None ? NeutralReflection.Horizontal : NeutralReflection.None }));
    }

    [Theory]
    [InlineData(0u)] [InlineData(9u)]
    public void UnknownObservedOrientationCannotSatisfyKnownChannel(uint unknown)
    {
        var report = OrientationReport(unknown, unknown);
        NativeTargetValidator.RequirePass(report, new TargetValidationExpectations(2, 0, 2, 0));
        Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(report,
            new TargetValidationExpectations(2, 0, 2, 0) { ImageRotationDegrees = 0 }));
        Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(report,
            new TargetValidationExpectations(2, 0, 2, 0) { VideoReflection = NeutralReflection.None }));
    }

    [Theory]
    [InlineData(0, true)] [InlineData(90, false)]
    public async Task PartiallyKnownVideoRotationIsCheckedAtMandatoryFreshGate(int rotation, bool matches)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(PartiallyKnownVideoRotationIsCheckedAtMandatoryFreshGate) + rotation);
        var bundle = P9TargetTestInputs.Bundle(folder.Path);
        bundle = bundle with { Semantics = bundle.Semantics with
        { Orientation = new NeutralOrientationSemantics
        { MotionVideo = new NeutralOrientationTransform
        { ClockwiseRotationDegrees = rotation, RotationEvidence = NeutralEvidenceState.Verified,
            Reflection = NeutralReflection.Unknown, ReflectionEvidence = NeutralEvidenceState.Unknown } } } };
        string final = Path.Combine(folder.Path, "target.jpg");
        Task<StructuredTargetWriteReceipt> Write() => StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
            final, folder.Path, false, CancellationToken.None);
        if (matches)
        {
            await Write();
            Assert.True(File.Exists(final));
            using var reader = File.OpenRead(final);
            var expected = new TargetValidationExpectations(2, 0, 2, 0)
            { UseV2 = true, VideoRotationDegrees = 0 };
            NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader, expected, CancellationToken.None), expected);
        }
        else
        {
            // 2a71d8f1 (StructuredTargetWriterService.cs:220-229, matching TargetWriterCoreAndValidationTests.cs:137):
            // rotation mismatch is rejected from normal publication and quarantined with TargetValidationException.
            StructuredTargetWriteReceipt receipt = await Write();
            try
            {
                Assert.True(receipt.IsIsolatedCandidate);
                Assert.IsType<TargetValidationException>(receipt.ValidationFailure);
                Assert.False(File.Exists(final));
                Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
            }
            finally
            {
                if (!string.IsNullOrEmpty(receipt.IsolationDirectory) && Directory.Exists(receipt.IsolationDirectory))
                    Directory.Delete(receipt.IsolationDirectory, recursive: true);
            }
        }
    }

    private static TargetValidationReport OrientationReport(uint image, uint video) => new(NativeResult.Ok,
        new NativeTargetValidationResultV1
        {
            StructuralStatus = 1, GenericMediaStatus = 1,
            ObservedTargetProfile = 2, ObservedTargetVersion = 1, ObservedMediaFormat = 0,
            ObservedVideoCodec = 2, CoverEncoding = 1, ObservedCoverTimestampUs = 0,
            ImageOrientation = image, VideoOrientation = video
        }, string.Empty);

    [Fact]
    public void VersionTwoTransportLayoutsMatchPairedNativeX64Definitions()
    {
        Assert.Equal(1568, Marshal.SizeOf<NativeTargetAuxiliaryV2>());
        Assert.Equal(456, Marshal.OffsetOf<NativeTargetAuxiliaryV2>(nameof(NativeTargetAuxiliaryV2.Materialized)).ToInt32());
        Assert.Equal(1248, Marshal.SizeOf<NativeTargetWriterRequestV2>());
        Assert.Equal(8, Marshal.OffsetOf<NativeTargetWriterRequestV2>(nameof(NativeTargetWriterRequestV2.Base)).ToInt32());
        Assert.Equal(1104, Marshal.OffsetOf<NativeTargetWriterRequestV2>(nameof(NativeTargetWriterRequestV2.Auxiliaries)).ToInt32());
        Assert.Equal(56, Marshal.SizeOf<NativeTargetAuxiliaryExpectationV2>());
        Assert.Equal(104, Marshal.SizeOf<NativeTargetValidationRequestV2>());
        Assert.Equal(64, Marshal.SizeOf<NativeTargetAuxiliaryObservedV2>());
        Assert.Equal(328, Marshal.SizeOf<NativeTargetValidationResultV2>());
        Assert.Equal(200, Marshal.OffsetOf<NativeTargetValidationResultV2>(nameof(NativeTargetValidationResultV2.Auxiliary0)).ToInt32());
    }

    [Theory]
    [InlineData(TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMp4, 1u)]
    [InlineData(TargetProtocol.GoogleMicroVideoV1, OutputMediaFormat.JpegMov, 1u)]
    [InlineData(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4, 2u)]
    [InlineData(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMov, 2u)]
    [InlineData(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4, 3u)]
    public async Task ProductionFamilyChainComparesFreshBytesAndIndependentOriginalTime(
        TargetProtocol target, OutputMediaFormat format, uint nativeTarget)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ProductionFamilyChainComparesFreshBytesAndIndependentOriginalTime) + target + format);
        var bundle = P9TargetTestInputs.Bundle(folder.Path, 0, mov: format == OutputMediaFormat.JpegMov);
        if (target == TargetProtocol.OppoLivePhoto)
            bundle = bundle with { Semantics = bundle.Semantics with
            { Timing = bundle.Semantics.Timing with { PrimaryTimestampUs = 100000 } } };
        string final = Path.Combine(folder.Path, "target.jpg");
        var receipt = await StructuredTargetWriterService.WriteAsync(bundle, OutputProfile.Create(target, format),
            final, folder.Path, false, CancellationToken.None);
        using var reader = File.OpenRead(final);
        var expected = new TargetValidationExpectations(nativeTarget, (uint)format, 2, 0)
        { UseV2 = true, PrimaryTimestampUs = target == TargetProtocol.OppoLivePhoto ? 100000 : null };
        var report = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
        NativeTargetValidator.RequirePass(report, expected);
        Assert.NotNull(report.ObservedV2);
        Assert.Equal(receipt.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(final))));
        Assert.Equal(File.ReadAllBytes(bundle.MotionVideo!.Path),
            File.ReadAllBytes(final).AsSpan(checked((int)report.Observed.VideoOffset), checked((int)report.Observed.VideoLength)).ToArray());
        if (target == TargetProtocol.OppoLivePhoto)
        {
            reader.Position = 0;
            var wrong = expected with { PrimaryTimestampUs = 0 };
            Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(report, wrong));
        }
    }

    [Fact]
    public async Task UnknownOppoOriginalTimeCannotBeInventedFromKnownCover()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(UnknownOppoOriginalTimeCannotBeInventedFromKnownCover));
        var bundle = P9TargetTestInputs.Bundle(folder.Path, 0);
        string final = Path.Combine(folder.Path, "target.jpg");
        await Assert.ThrowsAsync<NotSupportedException>(() => StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4), final, folder.Path, false, CancellationToken.None));
        Assert.False(File.Exists(final));
        Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
    }

    [Fact]
    public async Task DetachedOriginalPublishesOnceAndFreshValidatorBindsItsBytes()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(DetachedOriginalPublishesOnceAndFreshValidatorBindsItsBytes));
        var bundle = WithDetachedOriginal(P9TargetTestInputs.Bundle(folder.Path), folder.Path);
        var original = bundle.AuxiliaryMedia.Single().MaterializedArtifact!;
        string final = Path.Combine(folder.Path, "target.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
            final, folder.Path, false, CancellationToken.None);
        using var reader = File.OpenRead(final);
        var expected = new TargetValidationExpectations(2, 0, 2, 0)
        {
            UseV2 = true,
            Auxiliaries = [new TargetAuxiliaryExpectation(2, 1, checked((ulong)original.ByteLength), original.Sha256!)]
        };
        var report = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
        NativeTargetValidator.RequirePass(report, expected);
        Assert.Equal(1u, report.ObservedV2!.Value.AuxiliaryCount);
        var observed = report.ObservedV2.Value.Auxiliary0;
        Assert.Equal(File.ReadAllBytes(original.Path), File.ReadAllBytes(final)
            .AsSpan(checked((int)observed.ByteOffset), checked((int)observed.ByteLength)).ToArray());
        var forged = expected with
        { Auxiliaries = [expected.Auxiliaries[0] with { Sha256 = new string('0', 64) }] };
        Assert.Throws<TargetValidationException>(() => NativeTargetValidator.RequirePass(report, forged));
    }

    [Theory]
    [InlineData(TargetProtocol.GoogleMotionPhotoV2)]
    [InlineData(TargetProtocol.VivoLivePhoto)]
    [InlineData(TargetProtocol.HuaweiMovingPhoto)]
    public async Task ForgedAuxiliaryOwnerCannotPublishOrOverwriteItsInput(TargetProtocol target)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(ForgedAuxiliaryOwnerCannotPublishOrOverwriteItsInput) + target);
        var bundle = WithDetachedOriginal(P9TargetTestInputs.Bundle(folder.Path), folder.Path);
        bundle = bundle with { Semantics = bundle.Semantics with
        { AuxiliaryMedia = [bundle.Semantics.AuxiliaryMedia.Single() with { OwnerIdentity = "auxiliary:other" }] } };
        string final = Path.Combine(folder.Path, "target.jpg");
        await Assert.ThrowsAsync<InvalidDataException>(() => StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(target, OutputMediaFormat.JpegMp4),
            final, folder.Path, false, CancellationToken.None));
        Assert.False(File.Exists(final));
        Assert.Equal(3, Directory.GetFiles(folder.Path).Length);
    }

    [Theory]
    [Trait("Category", "Synthetic")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalHistoryCapacityDoesNotBlockMainMediaButStillRejectsChangedBytes(bool changedHistory)
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(OptionalHistoryCapacityDoesNotBlockMainMediaButStillRejectsChangedBytes) + changedHistory);
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var bundle = P9TargetTestInputs.Bundle(folder.Path);
        foreach (string name in new[] { "first", "second", "third" })
            bundle = WithDetachedOriginal(bundle, folder.Path, name);
        string history = bundle.AuxiliaryMedia.Last().MaterializedArtifact!.Path;
        if (changedHistory)
        {
            byte[] bytes = File.ReadAllBytes(history);
            bytes[^1] ^= 1;
            File.WriteAllBytes(history, bytes);
        }
        string final = Path.Combine(folder.Path, "target.jpg");
        if (changedHistory)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => StructuredTargetWriterService.WriteAsync(bundle,
                profile, final, folder.Path, false, CancellationToken.None));
            Assert.False(File.Exists(final));
            return;
        }
        var receipt = await StructuredTargetWriterService.WriteAsync(bundle, profile, final, folder.Path,
            false, CancellationToken.None);
        Assert.Equal(2, receipt.NotCarried.Count);
        Assert.All(receipt.NotCarried, item => Assert.Equal("Original", item.Item));
        Assert.Equal(Hash(final), receipt.Sha256);
        Assert.Equal(P9TargetTestInputs.Image, File.ReadAllBytes(history));
        using var output = File.OpenRead(final);
        var expected = new TargetValidationExpectations(2, 0, (uint)bundle.MotionVideo!.VideoCodec, bundle.Semantics.Timing.CoverTimestampUs)
        {
            UseV2 = true,
            Auxiliaries = bundle.Manifest.Where(row => row.StableIdentity == "synthetic:original:first").Select(row =>
                new TargetAuxiliaryExpectation(2u, (uint)row.ImageContainer, (ulong)row.ByteLength, row.Sha256)).ToArray()
        };
        NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(output, expected, CancellationToken.None), expected);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task GainMapKeepsTransportPriorityOverExtraHistoryWhileStrictStillRejects()
    {
        using var folder = new P9TargetTestInputs.Folder(nameof(GainMapKeepsTransportPriorityOverExtraHistoryWhileStrictStillRejects));
        using var workspace = new MediaWorkspace();
        string source = TestSampleResolver.ResolveSample("vivo.jpg");
        var profile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4);
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace,
            profile.MediaRequirement, PreservationPolicy.BestEffort);
        Assert.NotNull(bundle.Semantics.GainMap);
        bundle = WithDetachedOriginal(WithDetachedOriginal(bundle, folder.Path, "first"), folder.Path, "second");
        string final = Path.Combine(folder.Path, "target.jpg");
        await Assert.ThrowsAsync<NotSupportedException>(() => StructuredTargetWriterService.WriteAsync(bundle,
            profile, final, workspace.RootDirectory, false, CancellationToken.None, preservationPolicy: PreservationPolicy.Strict));
        Assert.False(File.Exists(final));
        var receipt = await StructuredTargetWriterService.WriteAsync(bundle, profile, final, workspace.RootDirectory,
            false, CancellationToken.None);
        Assert.Equal("Original", Assert.Single(receipt.NotCarried).Item);
        using var output = File.OpenRead(final);
        var expected = new TargetValidationExpectations(2, 0, (uint)bundle.MotionVideo!.VideoCodec, bundle.Semantics.Timing.CoverTimestampUs)
        {
            UseV2 = true,
            Auxiliaries = bundle.Manifest.Where(row => row.Role == "GainMap" || row.StableIdentity == "synthetic:original:first")
                .Select(row => new TargetAuxiliaryExpectation(row.Role == "GainMap" ? 1u : 2u,
                    (uint)row.ImageContainer, (ulong)row.ByteLength, row.Sha256)).ToArray()
        };
        NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(output, expected, CancellationToken.None), expected);
    }

    private static NeutralMediaBundle WithDetachedOriginal(NeutralMediaBundle bundle, string directory, string name = "0")
    {
        string path = Path.Combine(directory, "original-" + name + ".jpg");
        File.WriteAllBytes(path, P9TargetTestInputs.Image);
        string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var artifact = new MediaArtifact
        {
            Path = path, Kind = MediaArtifactKind.AuxiliaryItem, ImageContainer = ImageContainer.Jpeg,
            ByteLength = new FileInfo(path).Length, Sha256 = hash, FileIdentity = WindowsFileIdentity.Capture(path)
        };
        var semantic = new NeutralAuxiliarySemantics
        {
            StableIdentity = "synthetic:original:" + name, Semantic = "Original", OwnerIdentity = "primary:0",
            Relationship = "Original", ImageContainer = ImageContainer.Jpeg, Codec = AuxiliaryCodec.Jpeg,
            Representation = NeutralAuxiliaryRepresentation.Detached, Ownership = AuxiliaryOwnership.Primary,
            EvidenceState = NeutralEvidenceState.Verified
        };
        return bundle with
        {
            AuxiliaryMedia = bundle.AuxiliaryMedia.Append(new AuxiliaryMediaDescriptor
            {
                StableIdentity = semantic.StableIdentity, Semantic = semantic.Semantic,
                OwnerIdentity = semantic.OwnerIdentity, Relationship = semantic.Relationship,
                SourceSha256 = hash, SourceLength = artifact.ByteLength, ImageContainer = ImageContainer.Jpeg,
                Representation = AuxiliaryRepresentation.Detached, Ownership = AuxiliaryOwnership.Primary,
                MaterializedArtifact = artifact, Codec = AuxiliaryCodec.Jpeg
            }).ToArray(),
            Manifest = bundle.Manifest.Append(new NeutralArtifactManifest
            {
                Role = "Auxiliary", Path = path, Sha256 = hash, ByteLength = artifact.ByteLength,
                StableIdentity = semantic.StableIdentity, Semantic = semantic.Semantic,
                OwnerIdentity = semantic.OwnerIdentity, Relationship = semantic.Relationship,
                ImageContainer = ImageContainer.Jpeg, AuxiliaryCodec = AuxiliaryCodec.Jpeg,
                SemanticRepresentation = NeutralAuxiliaryRepresentation.Detached, Ownership = AuxiliaryOwnership.Primary
            }).ToArray(),
            Semantics = bundle.Semantics with { AuxiliaryMedia = bundle.Semantics.AuxiliaryMedia.Append(semantic).ToArray() }
        };
    }
}

// ==================== Merged from Media/P9R3XmpMergeTests.cs ====================

public sealed class P9R3XmpMergeTests
{
    private const string Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private const string Container = "http://ns.google.com/photos/1.0/container/";
    private const string Item = "http://ns.google.com/photos/1.0/container/item/";
    private const string Camera = "http://ns.google.com/photos/1.0/camera/";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrimaryOnlyInventoryRetainsEveryOrdinaryByteAndOneDirectory(bool mov)
    {
        const string xml = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><r:RDF xmlns:r=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><r:Description xmlns:c=\"http://ns.google.com/photos/1.0/container/\" xmlns:i=\"http://ns.google.com/photos/1.0/container/item/\" xmlns:q=\"urn:ordinary\" q:Keep=\"A &amp; B\"><q:Unknown>retain exact text</q:Unknown><c:Directory><r:Seq><r:li r:parseType=\"Resource\"><c:Item i:Semantic=\"Primary\" i:Mime=\"image/jpeg\" q:Extra=\"unchanged\"/></r:li></r:Seq></c:Directory></r:Description></r:RDF></x:xmpmeta>";
        byte[] image = P9TargetTestInputs.AddXmp(P9TargetTestInputs.Image, xml);
        var output = await WriteAndCheck(image, nameof(PrimaryOnlyInventoryRetainsEveryOrdinaryByteAndOneDirectory) + mov, mov);
        string actual = SingleXmp(output);
        Assert.Contains("q:Keep=\"A &amp; B\"", actual);
        Assert.Contains("<q:Unknown>retain exact text</q:Unknown>", actual);
        Assert.Contains("q:Extra=\"unchanged\"", actual);
        XDocument tree = XDocument.Parse(actual);
        Assert.Single(tree.Descendants(XName.Get("Directory", Container)));
        Assert.Equal(new[] { "Primary", "MotionPhoto" }, tree.Descendants(XName.Get("Item", Container))
            .Select(n => (string?)n.Attribute(XName.Get("Semantic", Item))).ToArray());
        Assert.Equal("1", SingleCameraAttribute(tree, "MotionPhoto", Camera));
        Assert.Single(tree.Descendants(XName.Get("Description", Rdf)));
    }

    [Fact]
    public async Task SelfClosingRdfExpandsUsingItsActualQualifiedName()
    {
        const string xml = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><different:RDF xmlns:different=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"/></x:xmpmeta>";
        var output = await WriteAndCheck(P9TargetTestInputs.AddXmp(P9TargetTestInputs.Image, xml),
            nameof(SelfClosingRdfExpandsUsingItsActualQualifiedName), false);
        Assert.Single(XDocument.Parse(SingleXmp(output)).Descendants(XName.Get("RDF", Rdf)));
    }

    private static byte[] CreateOrdinaryPacketImage() =>
        P9TargetTestInputs.AddXmp(
            P9TargetTestInputs.Image,
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" dc:format=\"image/jpeg\"/>" +
            "</rdf:RDF></x:xmpmeta>");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactRelease004OriginalInputPublishesUniqueTargetPacket(bool mov)
    {
        using var folder = new TestFixtureWorkspace();
        string input = Path.Combine(folder.RootDirectory, "ordinary-xmp.jpg");
        byte[] image = CreateOrdinaryPacketImage();
        File.WriteAllBytes(input, image);
        var output = await WriteAndCheck(image, nameof(ExactRelease004OriginalInputPublishesUniqueTargetPacket) + mov, mov);
        Assert.Single(XDocument.Parse(SingleXmp(output)).Descendants(XName.Get("Directory", Container)));
        Assert.Equal(image, File.ReadAllBytes(input));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task V1UsesActualEofOffsetAndPreservesOrdinaryInventory(bool mov, bool exactOriginal)
    {
        byte[] image = exactOriginal ? CreateOrdinaryPacketImage() : P9TargetTestInputs.Image;
        var output = await WriteAndCheck(image, nameof(V1UsesActualEofOffsetAndPreservesOrdinaryInventory) + mov + exactOriginal,
            mov, TargetProtocol.GoogleMicroVideoV1);
        XDocument tree = XDocument.Parse(SingleXmp(output));
        Assert.Equal("1", SingleCameraAttribute(tree, "MicroVideo", Camera));
        Assert.Equal("1", SingleCameraAttribute(tree, "MicroVideoVersion", Camera));
        string videoName = mov ? "neutral.mov" : "neutral.mp4";
        Assert.Equal(new FileInfo(Path.Combine(P9TargetTestInputs.Root, videoName)).Length.ToString(),
            SingleCameraAttribute(tree, "MicroVideoOffset", Camera));
        Assert.Empty(tree.Descendants(XName.Get("MotionPhoto", Camera)));
        Assert.DoesNotContain(tree.Descendants(XName.Get("Item", Container)), n =>
            (string?)n.Attribute(XName.Get("Semantic", Item)) == "MotionPhoto");
    }

    [Fact]
    public async Task ExactRelease004OriginalInputPublishesOppoWithExplicitSyntheticOriginalTime()
    {
        using var folder = new TestFixtureWorkspace();
        string input = Path.Combine(folder.RootDirectory, "ordinary-xmp-oppo.jpg");
        byte[] image = CreateOrdinaryPacketImage();
        File.WriteAllBytes(input, image);
        var output = await WriteAndCheck(image, nameof(ExactRelease004OriginalInputPublishesOppoWithExplicitSyntheticOriginalTime),
            false, TargetProtocol.OppoLivePhoto);
        XDocument tree = XDocument.Parse(SingleXmp(output));
        Assert.Single(tree.Descendants(XName.Get("Directory", Container)));
        Assert.Equal("100000", SingleCameraAttribute(tree, "MotionPhotoPrimaryPresentationTimestampUs",
            "http://ns.oplus.com/photos/1.0/camera/"));
        Assert.Equal(image, File.ReadAllBytes(input));
    }

    [Fact]
    public async Task ExtendedOrdinaryPacketRemainsByteExactWithValidatedGuidReference()
    {
        const string extended = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><r:RDF xmlns:r=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><r:Description r:about=\"\" xmlns:q=\"urn:extended:ordinary\" q:Keep=\"all ordinary extended bytes\"/></r:RDF></x:xmpmeta>";
        byte[] extension = Encoding.UTF8.GetBytes(extended);
        string guid = Convert.ToHexString(MD5.HashData(extension));
        string standard = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><r:RDF xmlns:r=\"" + Rdf + "\"><r:Description r:about=\"\" xmlns:n=\"http://ns.adobe.com/xmp/note/\" n:HasExtendedXMP=\"" + guid + "\"/></r:RDF></x:xmpmeta>";
        byte[] image = P9TargetTestInputs.AddXmp(P9TargetTestInputs.Image, standard);
        image = AddExtended(image, extension, guid);
        var output = await WriteAndCheck(image, nameof(ExtendedOrdinaryPacketRemainsByteExactWithValidatedGuidReference), false);
        Assert.Contains(guid, SingleXmp(output));
        Assert.True(output.AsSpan().IndexOf(extension) >= 0);
    }

    [Fact]
    public async Task CrossPacketPropertyShadowCannotPublishOrAlterOrdinaryInput()
    {
        const string extensionXml = "<r:RDF xmlns:r=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><r:Description r:about=\"\" xmlns:q=\"urn:ordinary\" q:Keep=\"second\"/></r:RDF>";
        byte[] extension = Encoding.UTF8.GetBytes(extensionXml);
        string guid = Convert.ToHexString(MD5.HashData(extension));
        string standard = "<r:RDF xmlns:r=\"" + Rdf + "\"><r:Description r:about=\"\" xmlns:q=\"urn:ordinary\" q:Keep=\"first\" xmlns:n=\"http://ns.adobe.com/xmp/note/\" n:HasExtendedXMP=\"" + guid + "\"/></r:RDF>";
        byte[] image = AddExtended(P9TargetTestInputs.AddXmp(P9TargetTestInputs.Image, standard), extension, guid);
        using var folder = new P9TargetTestInputs.Folder(nameof(CrossPacketPropertyShadowCannotPublishOrAlterOrdinaryInput));
        var bundle = P9TargetTestInputs.Bundle(folder.Path, image: image);
        string final = Path.Combine(folder.Path, "target.jpg");
        await Assert.ThrowsAsync<IOException>(() => StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4), final, folder.Path, false, CancellationToken.None));
        Assert.False(File.Exists(final)); Assert.Equal(image, File.ReadAllBytes(bundle.PrimaryImage.Path));
        Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
    }

    private static byte[] AddExtended(byte[] image, byte[] xml, string guid)
    {
        byte[] header = Encoding.ASCII.GetBytes("http://ns.adobe.com/xmp/extension/\0" + guid);
        byte[] payload = new byte[header.Length + 8 + xml.Length];
        header.CopyTo(payload, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(header.Length, 4), (uint)xml.Length);
        xml.CopyTo(payload, header.Length + 8);
        int length = payload.Length + 2;
        return new byte[] { 255, 216, 255, 225, (byte)(length >> 8), (byte)length }
            .Concat(payload).Concat(image.AsSpan(2).ToArray()).ToArray();
    }

    private static string SingleCameraAttribute(XDocument tree, string name, string uri)
    {
        var key = XName.Get(name, uri);
        Assert.Empty(tree.Descendants(key));
        var attribute = Assert.Single(tree.Descendants().Attributes(key));
        Assert.Equal(XName.Get("Description", Rdf), attribute.Parent!.Name);
        Assert.Equal(XName.Get("RDF", Rdf), attribute.Parent.Parent!.Name);
        return attribute.Value;
    }

    private static async Task<byte[]> WriteAndCheck(byte[] image, string name, bool mov,
        TargetProtocol target = TargetProtocol.GoogleMotionPhotoV2)
    {
        using var folder = new P9TargetTestInputs.Folder(name);
        var bundle = P9TargetTestInputs.Bundle(folder.Path, image: image, mov: mov);
        // Explicit test input, not a claim about this real photo's capture history.
        if (target == TargetProtocol.OppoLivePhoto)
            bundle = bundle with { Semantics = bundle.Semantics with
            { Timing = bundle.Semantics.Timing with { PrimaryTimestampUs = 100000 } } };
        string final = Path.Combine(folder.Path, "target.jpg");
        await StructuredTargetWriterService.WriteAsync(bundle,
            OutputProfile.Create(target, mov ? OutputMediaFormat.JpegMov : OutputMediaFormat.JpegMp4),
            final, folder.Path, false, CancellationToken.None);
        byte[] output = File.ReadAllBytes(final);
        using var reader = File.OpenRead(final);
        var expected = new TargetValidationExpectations(target == TargetProtocol.GoogleMicroVideoV1 ? 1u : target == TargetProtocol.OppoLivePhoto ? 3u : 2u, mov ? 1u : 0, 2, 0)
        { UseV2 = target == TargetProtocol.OppoLivePhoto, PrimaryTimestampUs = target == TargetProtocol.OppoLivePhoto ? 100000 : null };
        var observed = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
        NativeTargetValidator.RequirePass(observed, expected);
        Assert.Equal(File.ReadAllBytes(bundle.MotionVideo!.Path), output.AsSpan(checked((int)observed.Observed.VideoOffset)).ToArray());
        byte[] actualPrimary = output.AsSpan(0, checked((int)observed.Observed.PrimaryLength)).ToArray();
        byte[] originalComparable = (byte[])image.Clone(), actualComparable = (byte[])actualPrimary.Clone();
        int? oldMpf = SingletonSizeField(image), newMpf = SingletonSizeField(actualPrimary);
        Assert.Equal(oldMpf.HasValue, newMpf.HasValue);
        if (oldMpf is int oldSize && newMpf is int newSize)
        {
            // The only non-XMP reflow change authorized here is this derived
            // MP Index self-size, independently observed as a one-image index.
            Assert.Equal((uint)actualPrimary.Length, Read32(actualPrimary, newSize));
            originalComparable.AsSpan(oldSize, 4).Clear(); actualComparable.AsSpan(newSize, 4).Clear();
        }
        if (target == TargetProtocol.OppoLivePhoto)
        {
            // Aligned with google_v2_writer.cpp:270-334: OPPO publication intentionally rewrites/adds EXIF APP1
            // to carry the required oplus UserComment marker while keeping all other non-XMP JPEG segments
            // and the complete entropy-coded scan byte-for-byte identical.
            var actualExif = Assert.Single(ExifPackets(actualComparable));
            string actualExifAscii = Encoding.Latin1.GetString(actualComparable, actualExif.Start, actualExif.End - actualExif.Start);
            Assert.Contains("ASCII\0\0\0oplus_10485792", actualExifAscii, StringComparison.Ordinal);
            Assert.Equal(WithoutXmpAndExif(originalComparable), WithoutXmpAndExif(actualComparable));
        }
        else
        {
            Assert.Equal(WithoutXmp(originalComparable), WithoutXmp(actualComparable));
        }
        string? evidence = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R3_OUTPUTS");
        if (!string.IsNullOrWhiteSpace(evidence))
        {
            Directory.CreateDirectory(evidence);
            File.WriteAllBytes(Path.Combine(evidence, name + ".jpg"), output);
        }
        return output;
    }

    // Independent APP1 walk: compare all non-XMP JPEG bytes, including the
    // complete entropy-coded tail. No production parser/writer helper is used.
    private static List<(int Start, int End)> Packets(byte[] bytes)
    {
        Assert.Equal(new byte[] { 255, 216 }, bytes.AsSpan(0, 2).ToArray());
        byte[] signature = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
        var packets = new List<(int, int)>();
        for (int at = 2; at + 4 <= bytes.Length;)
        {
            Assert.Equal(255, bytes[at]);
            int marker = bytes[at + 1];
            if (marker is 0xda or 0xd9) break;
            int length = (bytes[at + 2] << 8) | bytes[at + 3];
            Assert.InRange(length, 2, bytes.Length - at - 2);
            if (marker == 0xe1 && bytes.AsSpan(at + 4, length - 2).StartsWith(signature)) packets.Add((at, at + 2 + length));
            at += length + 2;
        }
        return packets;
    }

    private static string SingleXmp(byte[] bytes)
    {
        var packet = Assert.Single(Packets(bytes));
        const int signatureLength = 29;
        return Encoding.UTF8.GetString(bytes, packet.Start + 4 + signatureLength, packet.End - packet.Start - 4 - signatureLength);
    }

    private static List<(int Start, int End)> ExifPackets(byte[] bytes)
    {
        Assert.Equal(new byte[] { 255, 216 }, bytes.AsSpan(0, 2).ToArray());
        byte[] signature = Encoding.ASCII.GetBytes("Exif\0\0");
        var packets = new List<(int, int)>();
        for (int at = 2; at + 4 <= bytes.Length;)
        {
            Assert.Equal(255, bytes[at]);
            int marker = bytes[at + 1];
            if (marker is 0xda or 0xd9) break;
            int length = (bytes[at + 2] << 8) | bytes[at + 3];
            Assert.InRange(length, 2, bytes.Length - at - 2);
            if (marker == 0xe1 && bytes.AsSpan(at + 4, length - 2).StartsWith(signature)) packets.Add((at, at + 2 + length));
            at += length + 2;
        }
        return packets;
    }

    private static byte[] WithoutXmpAndExif(byte[] bytes)
    {
        using var result = new MemoryStream();
        int at = 0;
        foreach (var packet in Packets(bytes).Concat(ExifPackets(bytes)).OrderBy(p => p.Start))
        {
            result.Write(bytes.AsSpan(at, packet.Start - at));
            at = packet.End;
        }
        result.Write(bytes.AsSpan(at));
        return result.ToArray();
    }

    private static byte[] WithoutXmp(byte[] bytes)
    {
        using var result = new MemoryStream();
        int at = 0;
        foreach (var packet in Packets(bytes))
        {
            result.Write(bytes.AsSpan(at, packet.Start - at));
            at = packet.End;
        }
        result.Write(bytes.AsSpan(at));
        return result.ToArray();
    }

    private static uint Read32(byte[] bytes, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at, 4));

    private static int? SingletonSizeField(byte[] bytes)
    {
        int? result = null;
        for (int at = 2; at + 4 <= bytes.Length;)
        {
            int marker = bytes[at + 1]; if (marker is 0xda or 0xd9) break;
            int length = (bytes[at + 2] << 8) | bytes[at + 3];
            if (marker == 0xe2 && bytes.AsSpan(at + 4, length - 2).StartsWith("MPF\0"u8))
            {
                Assert.Null(result);
                int tiff = at + 8;
                Assert.Equal("MM\0*"u8.ToArray(), bytes.AsSpan(tiff, 4).ToArray());
                int ifd = checked(tiff + (int)Read32(bytes, tiff + 4));
                int count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(ifd, 2));
                int? table = null; uint? images = null;
                for (int i = 0; i < count; i++)
                {
                    int entry = ifd + 2 + 12 * i;
                    ushort tag = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(entry, 2));
                    if (tag == 0xb001) { Assert.Null(images); images = Read32(bytes, entry + 8); }
                    if (tag == 0xb002) { Assert.Null(table); Assert.Equal(16u, Read32(bytes, entry + 4)); table = checked(tiff + (int)Read32(bytes, entry + 8)); }
                }
                Assert.Equal(1u, images);
                int tableOffset = table ?? throw new InvalidDataException("Missing MPEntry table.");
                Assert.Equal(0x00030000u, Read32(bytes, tableOffset));
                Assert.Equal(0u, Read32(bytes, tableOffset + 8));
                Assert.Equal(0u, Read32(bytes, tableOffset + 12));
                result = tableOffset + 4;
            }
            at += length + 2;
        }
        return result;
    }
}
