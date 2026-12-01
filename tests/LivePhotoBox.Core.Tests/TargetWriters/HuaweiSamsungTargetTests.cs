namespace LivePhotoBox.Core.Tests.Media
{
    using System.Buffers.Binary;
    using System.Security.Cryptography;
    using System.Text.Json;
    using System.Text;
    using LivePhotoBox.Core.Tests.Support;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Media.Inspection;
    using LivePhotoBox.Media.Models;
    using LivePhotoBox.Media.Workspace;
    using LivePhotoBox.Media;
    using LivePhotoBox.Protocols.Cleaning;
    using LivePhotoBox.Services;
    using Xunit;

    // ==================== Merged from Media/P9R4StructuredHuaweiTests.cs ====================

    public sealed class P9R4StructuredHuaweiTests
    {
        [Theory]
        [Trait("Category", "RealSamples")]
        [InlineData("华为-Mate80.jpg", false, false, false)]
        [InlineData("华为Mate80.heic", true, false, false)]
        [InlineData("华为Mate80.heic", true, false, true)]
        [InlineData("荣耀.jpg", false, true, false)]
        [InlineData("红米老款-GV1.JPG", false, false, false)]
        public async Task CachedOriginalUsesActualNeutralAndExplicitHuaweiHonorTarget(string filename, bool heic, bool honor, bool explicitHevc)
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, filename);
            Assert.True(File.Exists(source), "Required RealSample is missing: " + source);
            string before = Hash(source);
            var original = RealSampleCorpusManifest.GetRequiredSample(filename);
            Assert.Equal(original.ByteSize, new FileInfo(source).Length);
            Assert.Equal(original.Sha256.ToUpperInvariant(), before);
            string root = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R4_OUTPUTS")
                ?? Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r4-outputs", Guid.NewGuid().ToString("N"));
            string evidence = Path.Combine(root, "real-" + filename.Replace('.', '_') + (explicitHevc ? "-explicit-hevc" : ""));
            Directory.CreateDirectory(evidence);
            using var workspace = new MediaWorkspace();
            NeutralMediaBundle? bundle = null;
            try
            {
                var profile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto,
                    explicitHevc ? OutputMediaFormat.HeicMp4Hevc : heic ? OutputMediaFormat.HeicMp4 : OutputMediaFormat.JpegMp4);
                bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null,
                    workspace, profile.MediaRequirement, PreservationPolicy.BestEffort);
                Assert.True(bundle.Semantics.Timing.CoverTimestampUs.HasValue);
                if (explicitHevc) Assert.Equal(VideoCodec.Hevc, bundle.MotionVideo!.VideoCodec);
                if (bundle.PrimaryImage.CompoundPrimary is { } compound)
                {
                    await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(bundle.PrimaryImage.Path));
                    Assert.Equal(SourceProtocol.NonLive, compound.Inspect(bundle.PrimaryImage.Path, CancellationToken.None).Facts.Protocol);
                }
                else Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path)).Protocol);
                string final = Path.Combine(evidence, heic ? "target.heic" : "target.jpg");
                File.Copy(bundle.PrimaryImage.Path, Path.Combine(evidence, heic ? "neutral.heic" : "neutral.jpg"), true);
                File.Copy(bundle.MotionVideo!.Path, Path.Combine(evidence, "neutral.mp4"), true);
                File.WriteAllText(Path.Combine(evidence, "neutral.json"), JsonSerializer.Serialize(new
                    { bundle.Manifest, bundle.Semantics, bundle.AuxiliaryMedia, bundle.PreservationCarriers, bundle.PreparationExecution },
                    new JsonSerializerOptions { WriteIndented = true }));
                await StructuredTargetWriterService.WriteAsync(bundle, profile, final, workspace.RootDirectory,
                    true, CancellationToken.None, honor ? HuaweiTargetVariant.HonorV2 : HuaweiTargetVariant.HuaweiV6);
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(evidence, "failure.json"), JsonSerializer.Serialize(new
                    { error = ex.ToString(), manifest = bundle?.Manifest, semantics = bundle?.Semantics },
                    new JsonSerializerOptions { WriteIndented = true }));
                throw;
            }
            finally { Assert.Equal(before, Hash(source)); }
        }

        private static string Hash(string path)
        { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }

        [Theory]
        [InlineData("valid")] [InlineData("duplicate-live")] [InlineData("missing-live")]
        [InlineData("duplicate-keys")] [InlineData("wrong-type")] [InlineData("locale")] [InlineData("overflow")]
        public async Task TwoMetadataOwnersAndMixedSideMdatsCleanByActualAuthority(string mode)
        {
            string? configuredInputs = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R4_INPUTS");
            string inputs = !string.IsNullOrWhiteSpace(configuredInputs) && Directory.Exists(configuredInputs)
                ? configuredInputs
                : EnsureSyntheticR4MdtaInputs();
            string source = Path.Combine(inputs, "mdta-" + mode + ".jpg");
            Assert.True(File.Exists(source), "Required independently constructed input is missing: " + source);
            string before = Hash(source);
            using var workspace = new MediaWorkspace();
            var profile = OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4);
            if (mode != "valid")
            {
                await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectWithPlanAsync(source));
                Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
            }
            else
            {
                var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace,
                    profile.MediaRequirement, PreservationPolicy.Strict);
                Assert.Equal(100000, bundle.Semantics.Timing.CoverTimestampUs);
                byte[] video = File.ReadAllBytes(bundle.MotionVideo!.Path);
                Assert.Contains("R4-ordinary-direct-stco-co64", Encoding.ASCII.GetString(video));
                Assert.Contains("R4-ordinary-nested-co64-stco", Encoding.ASCII.GetString(video));
                Assert.Contains("R4-ordinary-trailing", Encoding.ASCII.GetString(video));
                Assert.DoesNotContain("com.openharmony.covertime", Encoding.ASCII.GetString(video));
                string evidence = Path.Combine(Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R4_OUTPUTS")
                    ?? Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r4-outputs", Guid.NewGuid().ToString("N")), "mixed-side-mdats");
                Directory.CreateDirectory(evidence);
                File.Copy(bundle.MotionVideo.Path, Path.Combine(evidence, "cleaned.mp4"));
                await StructuredTargetWriterService.WriteAsync(bundle, profile, Path.Combine(evidence, "target.jpg"),
                    workspace.RootDirectory, false, CancellationToken.None);
            }
            Assert.Equal(before, Hash(source));
        }

        [Theory]
        [InlineData(false)] [InlineData(true)]
        public async Task SourceLiveMarkerAllowsAbsentLegacyFrameButRejectsMalformedOwnedFrame(bool malformed)
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(SourceLiveMarkerAllowsAbsentLegacyFrameButRejectsMalformedOwnedFrame) + malformed);
            byte[] movie = File.ReadAllBytes(Path.Combine(P9TargetTestInputs.Root, "neutral-audio.mp4"));
            byte[] footer = Enumerable.Repeat((byte)' ', 60).ToArray();
            Encoding.ASCII.GetBytes("700:1300").CopyTo(footer, 20);
            Encoding.ASCII.GetBytes("LIVE_" + (movie.Length + 20)).CopyTo(footer, 40);
            if (malformed) Encoding.ASCII.GetBytes("v6_fNaN").CopyTo(footer, 0);
            string path = Path.Combine(folder.Path, "source.jpg");
            File.WriteAllBytes(path, [.. P9TargetTestInputs.Image, .. movie, .. footer]);
            if (malformed) await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(path));
            else
            {
                var facts = await new SourceInspector().InspectAsync(path);
                Assert.Equal(SourceProtocol.HuaweiMovingPhoto, facts.Protocol);
                Assert.Equal(-1, facts.Timing.CoverTimestampUs);
                Assert.Equal(movie.Length, facts.MotionVideo!.ByteLength);
            }
        }

        [Theory]
        [Trait("Category", "RealSamples")]
        [InlineData("copy")] [InlineData("replace")] [InlineData("changed")] [InlineData("released")] [InlineData("cancelled")]
        public async Task CompoundLineageRejectsForeignChangedReleasedOrCancelledObjects(string mode)
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, "荣耀.jpg");
            Assert.True(File.Exists(source)); string original = Hash(source);
            using var foreign = new P9TargetTestInputs.Folder(nameof(CompoundLineageRejectsForeignChangedReleasedOrCancelledObjects) + mode);
            using var workspace = new MediaWorkspace();
            var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace);
            var proof = Assert.IsType<NativeCompoundPrimary>(bundle.PrimaryImage.CompoundPrimary);
            Assert.Equal(SourceProtocol.NonLive, proof.Inspect(bundle.PrimaryImage.Path, CancellationToken.None).Facts.Protocol);
            string path = bundle.PrimaryImage.Path;
            string saved = Path.Combine(foreign.Path, "original.jpg");
            if (mode == "copy") { path = Path.Combine(foreign.Path, "foreign.jpg"); File.Copy(bundle.PrimaryImage.Path, path); }
            if (mode == "replace")
            {
                File.Move(path, saved); File.Copy(saved, path);
            }
            if (mode == "changed")
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                stream.Position = stream.Length - 1; int value = stream.ReadByte(); stream.Position--;
                stream.WriteByte((byte)(value ^ 1)); stream.Flush(true);
            }
            if (mode == "released")
            { proof.Dispose(); Assert.Throws<ObjectDisposedException>(() => proof.Inspect(path, CancellationToken.None)); }
            else if (mode == "cancelled")
            { using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); Assert.ThrowsAny<OperationCanceledException>(() => proof.Inspect(path, cancelled.Token)); }
            else
            {
                try { Assert.Throws<IOException>(() => proof.Inspect(path, CancellationToken.None)); }
                finally
                {
                    // The replacement belongs to this test; restore the exact registered
                    // object so normal workspace cleanup can retain its identity gate.
                    if (mode == "replace") { File.Delete(path); File.Move(saved, path); }
                }
            }
            Assert.Equal(original, Hash(source));
        }

        [Theory]
        [InlineData("share-lock")] [InlineData("stale-hash")] [InlineData("cancelled")]
        public async Task HuaweiFailureCannotPublishOrChangePreparedInputs(string mode)
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(HuaweiFailureCannotPublishOrChangePreparedInputs) + mode);
            var bundle = P9TargetTestInputs.Bundle(folder.Path, 100000, audio: true);
            if (mode == "stale-hash") File.AppendAllText(bundle.PrimaryImage.Path, "changed");
            byte[] before = File.ReadAllBytes(bundle.PrimaryImage.Path);
            string final = Path.Combine(folder.Path, "target.jpg");
            using var cancelled = new CancellationTokenSource(); if (mode == "cancelled") cancelled.Cancel();
            using var locked = mode == "share-lock" ? new FileStream(bundle.PrimaryImage.Path, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            Task Write() => StructuredTargetWriterService.WriteAsync(bundle,
                OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4),
                final, folder.Path, false, cancelled.Token);
            if (mode == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(Write);
            else await Assert.ThrowsAsync<IOException>(Write);
            locked?.Dispose();
            Assert.False(File.Exists(final)); Assert.Equal(before, File.ReadAllBytes(bundle.PrimaryImage.Path));
            Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task NativeCompoundRevocationBlocksAlreadyStagedReadAndGainMap()
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, "荣耀.jpg");
            Assert.True(File.Exists(source)); string before = Hash(source);
            using var workspace = new MediaWorkspace();
            var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace);
            CheckRevokedNativeConsumers(bundle, workspace.RootDirectory);
            Assert.Equal(before, Hash(source));
        }

        private static unsafe void CheckRevokedNativeConsumers(NeutralMediaBundle bundle, string stage)
        {
            static void Text(string value, byte* output, int size)
            { var bytes = Encoding.UTF8.GetBytes(value); Assert.True(bytes.Length < size); new Span<byte>(output, size).Clear(); bytes.CopyTo(new Span<byte>(output, size)); }
            static NativeTargetWriterArtifactV1 Artifact(MediaArtifact artifact, uint role)
            {
                var identity = artifact.FileIdentity!;
                var result = new NativeTargetWriterArtifactV1 { StructSize = (uint)sizeof(NativeTargetWriterArtifactV1), Version = 1,
                    Role = role, Container = role == 0 ? (uint)artifact.ImageContainer : (uint)artifact.VideoContainer,
                    VideoCodec = role == 0 ? 0 : (uint)artifact.VideoCodec,
                    ExpectedIdentity = new NativeFileIdentity { VolumeSerial = identity.VolumeSerialNumber,
                        FileIndex = identity.FileIndex, FileSize = (ulong)artifact.ByteLength, LinkCount = identity.LinkCount } };
                Convert.FromHexString(artifact.Sha256!).CopyTo(new Span<byte>(result.Sha256, 32)); Text(artifact.Path, result.PathUtf8, 1024); return result;
            }
            using var context = NativeContext.Create(CancellationToken.None); using var operation = context.AcquireOperationLease();
            var proof = Assert.IsType<NativeCompoundPrimary>(bundle.PrimaryImage.CompoundPrimary);
            ulong token = unchecked((ulong)proof.DangerousGetHandle());
            NativeTargetWriterArtifactV1* artifacts = stackalloc NativeTargetWriterArtifactV1[2];
            artifacts[0] = Artifact(bundle.PrimaryImage, 0); artifacts[1] = Artifact(bundle.MotionVideo!, 1);
            var row = Assert.Single(bundle.Manifest.Where(r => r.Role == "GainMap"));
            var auxiliary = new NativeTargetAuxiliaryV2 { StructSize = (uint)sizeof(NativeTargetAuxiliaryV2), Version = 2,
                Representation = 1, EmbeddedOffset = (ulong)row.OwnerByteOffset!.Value, ByteLength = (ulong)row.ByteLength };
            Text(row.StableIdentity, auxiliary.StableIdentity, 128); Text(row.OwnerIdentity, auxiliary.OwnerIdentity, 128);
            Text(row.Semantic, auxiliary.Semantic, 32); Text(row.Relationship, auxiliary.Relationship, 96);
            Convert.FromHexString(row.Sha256).CopyTo(new Span<byte>(auxiliary.Sha256, 32));
            var request = new NativeTargetWriterRequestV3 { StructSize = (uint)sizeof(NativeTargetWriterRequestV3), Version = 3,
                CompoundPrimaryToken = token, Base = new NativeTargetWriterRequestV2 { StructSize = (uint)sizeof(NativeTargetWriterRequestV2), Version = 2,
                    AuxiliaryCount = 1, Auxiliaries = (nint)(&auxiliary), Base = new NativeTargetWriterRequestV1 {
                        StructSize = (uint)sizeof(NativeTargetWriterRequestV1), Version = 1, TargetProfile = 6, TargetVersion = 2,
                        ArtifactCount = 2, Artifacts = (nint)artifacts, CoverTimestampPresent = 1,
                        CoverTimestampUs = bundle.Semantics.Timing.CoverTimestampUs!.Value } } };
            Text(stage, request.Base.Base.StagingDirectoryUtf8, 1024); Text("primary:0", request.Base.PrimaryIdentity, 128);
            Assert.Equal(NativeResult.Ok, NativeMethods.TargetWriterPrepareV3(operation.Handle, &request, out nint plan));
            try
            {
                Assert.Equal(NativeResult.Ok, NativeMethods.TargetWriterStage(operation.Handle, plan));
                Assert.Equal(NativeResult.PlanReplayed, NativeMethods.TargetWriterStage(operation.Handle, plan));
                var output = new NativeTargetWriterOutputV1 { StructSize = (uint)sizeof(NativeTargetWriterOutputV1), Version = 1 };
                var status = new NativeTargetWriterStatusV1 { StructSize = (uint)sizeof(NativeTargetWriterStatusV1), Version = 1 };
                Assert.Equal(NativeResult.Ok, NativeMethods.TargetWriterGetOutputs(operation.Handle, plan, &output, 1, out uint required, ref status));
                Assert.Equal(1u, required);
                Assert.Equal(NativeResult.Ok, NativeMethods.CompoundRelease(token));
                byte value = 0;
                Assert.Equal(NativeResult.AuthorityViolation, NativeMethods.TargetWriterReadStage(operation.Handle, plan, output.StageId, 0, &value, 1, out uint read));
                Assert.Equal(0u, read);
                var metadata = new NativeGainMapMetadataV1 { StructSize = (uint)sizeof(NativeGainMapMetadataV1), ApiVersion = 1 };
                Assert.Equal(NativeResult.AuthorityViolation, NativeMethods.CompoundGainMap(operation.Handle, token, bundle.PrimaryImage.Path, null, ref metadata));
            }
            finally { Assert.Equal(NativeResult.Ok, NativeMethods.TargetWriterRelease(operation.Handle, plan)); }
        }

        [Theory]
        [InlineData(0L, false, false)] [InlineData(100000L, true, false)] [InlineData(599999L, false, false)]
        [InlineData(100000L, true, true)]
        public async Task JpegAudioMoviePublishesOnlyAfterFreshHuaweiRules(long cover, bool ordinaryXmp, bool honor)
        {
            string name = nameof(JpegAudioMoviePublishesOnlyAfterFreshHuaweiRules) + cover + ordinaryXmp + honor;
            using var folder = new P9TargetTestInputs.Folder(name);
            const string ordinary = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:t=\"urn:r4:ordinary\" t:Keep=\"preserve\"/></rdf:RDF></x:xmpmeta>";
            var bundle = P9TargetTestInputs.Bundle(folder.Path, cover,
                ordinaryXmp ? P9TargetTestInputs.AddXmp(P9TargetTestInputs.Image, ordinary) : null, audio: true);
            string final = Path.Combine(folder.Path, "target.jpg");
            var receipt = await StructuredTargetWriterService.WriteAsync(bundle,
                OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4),
                final, folder.Path, false, CancellationToken.None, honor ? HuaweiTargetVariant.HonorV2 : HuaweiTargetVariant.HuaweiV6);
            using var stream = File.OpenRead(final);
            var expected = new TargetValidationExpectations(6, 0, 2, cover) { UseV2 = true, TargetVersion = honor ? 2u : 1u };
            var report = NativeTargetValidator.Observe(stream, expected, CancellationToken.None);
            NativeTargetValidator.RequirePass(report, expected);
            Assert.Equal(1u, report.Observed.StructuralStatus); Assert.Equal(1u, report.Observed.GenericMediaStatus);
            Assert.Equal(0u, report.Observed.PreservationStatus); Assert.Equal(0u, report.Observed.DeviceStatus);
            byte[] bytes = File.ReadAllBytes(final), primary = File.ReadAllBytes(bundle.PrimaryImage.Path);
            Assert.Equal(primary, bytes.AsSpan(0, primary.Length).ToArray());
            Assert.Equal((ulong)primary.Length, report.Observed.VideoOffset);
            Assert.Equal((ulong)bytes.Length, report.Observed.VideoOffset + report.Observed.VideoLength + 60);
            Assert.StartsWith(honor ? "v2_f" : "v6_f", Encoding.ASCII.GetString(bytes.AsSpan(bytes.Length - 60, 20)));
            Assert.Equal(report.Observed.VideoLength + 20,
                ulong.Parse(Encoding.ASCII.GetString(bytes.AsSpan(bytes.Length - 15, 15)).Trim()));
            Assert.Equal(bundle.MotionVideo!.Sha256,
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(bundle.MotionVideo.Path))));
            Assert.Equal(receipt.Sha256, Convert.ToHexString(SHA256.HashData(bytes)));
            string evidence = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R4_OUTPUTS")
                ?? Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r4-outputs", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(evidence);
            File.Copy(final, Path.Combine(evidence, name + ".jpg"), true);
            File.Copy(bundle.PrimaryImage.Path, Path.Combine(evidence, name + ".primary.jpg"), true);
            File.Copy(bundle.MotionVideo.Path, Path.Combine(evidence, name + ".input.mp4"), true);
        }

        [Fact]
        public async Task UnknownCoverCannotInventZeroOrPublish()
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(UnknownCoverCannotInventZeroOrPublish));
            var bundle = P9TargetTestInputs.Bundle(folder.Path, null, audio: true);
            string final = Path.Combine(folder.Path, "target.jpg");
            await Assert.ThrowsAsync<NotSupportedException>(() => StructuredTargetWriterService.WriteAsync(bundle,
                OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4),
                final, folder.Path, false, CancellationToken.None));
            Assert.False(File.Exists(final)); Assert.Equal(2, Directory.GetFiles(folder.Path).Length);
        }

        [Fact]
        public async Task HuaweiSilentVideoCanPublishWithoutInventingAudioOrModifyingInputs()
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(HuaweiSilentVideoCanPublishWithoutInventingAudioOrModifyingInputs));
            var bundle = P9TargetTestInputs.Bundle(folder.Path, 0, audio: false);
            string final = Path.Combine(folder.Path, "target.jpg");
            var receipt = await StructuredTargetWriterService.WriteAsync(bundle,
                OutputProfile.Create(TargetProtocol.HuaweiMovingPhoto, OutputMediaFormat.JpegMp4),
                final, folder.Path, false, CancellationToken.None);
            Assert.True(File.Exists(final)); Assert.Equal(3, Directory.GetFiles(folder.Path).Length);
            Assert.Equal(receipt.Sha256, Hash(final));
            using var reader = File.OpenRead(final);
            var expected = new TargetValidationExpectations(6, 0, (uint)VideoCodec.H264, 0) { UseV2 = true, TargetVersion = (uint)HuaweiTargetVariant.HuaweiV6 };
            var report = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
            NativeTargetValidator.RequirePass(report, expected);
            var inspected = await NativeMediaService.InspectMediaAsync(final);
            Assert.NotNull(inspected.MotionVideo);
            Assert.False(inspected.MotionVideo.HasAudio);
            Assert.Equal(bundle.PrimaryImage.Sha256, Hash(bundle.PrimaryImage.Path));
            Assert.Equal(bundle.MotionVideo!.Sha256, Hash(bundle.MotionVideo.Path));
        }

        private static readonly Lazy<string> s_syntheticR4MdtaRoot = new(MaterializeSyntheticR4MdtaInputs, LazyThreadSafetyMode.ExecutionAndPublication);

        private static string EnsureSyntheticR4MdtaInputs() => s_syntheticR4MdtaRoot.Value;

        private static string MaterializeSyntheticR4MdtaInputs()
        {
            string root = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "synthetic-p9-inputs", "r4-mdta-v2");
            Directory.CreateDirectory(root);
            byte[] image;
            using (var img = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 128, 96))
            {
                var exif = new ImageMagick.ExifProfile();
                exif.SetValue(ImageMagick.ExifTag.Orientation, (ushort)1);
                exif.SetValue(ImageMagick.ExifTag.DateTimeOriginal, "2026:01:01 00:00:00");
                img.SetProfile(exif);
                img.Orientation = ImageMagick.OrientationType.TopLeft;
                img.Format = ImageMagick.MagickFormat.Jpeg;
                image = img.ToByteArray();
            }
            byte[] baseMovie = File.ReadAllBytes(Path.Combine(P9TargetTestInputs.Root, "neutral-audio.mp4"));
            foreach (string mode in new[] { "valid", "duplicate-live", "missing-live", "duplicate-keys", "wrong-type", "locale", "overflow" })
            {
                byte[] mp4 = BuildMixedSideMdatHuaweiMp4(baseMovie, mode);
                byte[] footer = Enumerable.Repeat((byte)' ', 60).ToArray();
                Encoding.ASCII.GetBytes("700:1300").CopyTo(footer, 20);
                Encoding.ASCII.GetBytes("LIVE_" + (mp4.Length + 20)).CopyTo(footer, 40);
                byte[] combined = [.. image, .. mp4, .. footer];
                string path = Path.Combine(root, "mdta-" + mode + ".jpg");
                if (!File.Exists(path) || new FileInfo(path).Length != combined.Length)
                {
                    string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(tmp, combined);
                    File.Move(tmp, path, overwrite: true);
                }
            }
            return root;
        }

        private sealed record MdtaEntry(string Key, string Value, uint DataType, uint Locale, bool IncludeValue);

        private static byte[] BuildMixedSideMdatHuaweiMp4(byte[] sourceMp4, string mode)
        {
            var topBoxes = ParseBoxes(sourceMp4, 0, sourceMp4.Length);
            var ftyp = topBoxes.Single(b => b.Type == "ftyp");
            var moov = topBoxes.Single(b => b.Type == "moov");
            var moovChildren = ParseBoxes(sourceMp4, moov.BodyStart, moov.End);
            var mvhd = moovChildren.Single(b => b.Type == "mvhd");
            var traks = moovChildren.Where(b => b.Type == "trak").ToArray();
            if (traks.Length != 2) throw new InvalidDataException("Expected 2 tracks in neutral-audio.mp4.");

            var track0Chunks = ExtractTrackChunks(sourceMp4, traks[0]);
            var track1Chunks = ExtractTrackChunks(sourceMp4, traks[1]);

            using var mdat1Stream = new MemoryStream();
            var track0RelOffsets = new long[track0Chunks.Length];
            for (int i = 0; i < track0Chunks.Length; i++)
            {
                track0RelOffsets[i] = mdat1Stream.Position;
                mdat1Stream.Write(sourceMp4, checked((int)track0Chunks[i].Offset), track0Chunks[i].Length);
            }
            byte[] mdat1Body = mdat1Stream.ToArray();

            using var mdat2Stream = new MemoryStream();
            var track1RelOffsets = new long[track1Chunks.Length];
            for (int i = 0; i < track1Chunks.Length; i++)
            {
                track1RelOffsets[i] = mdat2Stream.Position;
                mdat2Stream.Write(sourceMp4, checked((int)track1Chunks[i].Offset), track1Chunks[i].Length);
            }
            byte[] mdat2Body = mdat2Stream.ToArray();

            var directEntries = new List<MdtaEntry>
            {
                new("com.example.direct", "R4-ordinary-direct-stco-co64", 1, 0, true),
                mode switch
                {
                    "missing-live" => new("com.openharmony.covertime", "100", 1, 0, false),
                    "wrong-type" => new("com.openharmony.covertime", "100", 21, 0, true),
                    "locale" => new("com.openharmony.covertime", "100", 1, 1, true),
                    "overflow" => new("com.openharmony.covertime", "99999999999999999", 1, 0, true),
                    _ => new("com.openharmony.covertime", "100", 1, 0, true)
                }
            };
            if (mode == "duplicate-keys")
                directEntries.Add(new("com.example.direct", "dup", 1, 0, true));

            var nestedEntries = new List<MdtaEntry>
            {
                new("com.example.nested", "R4-ordinary-nested-co64-stco", 1, 0, true)
            };
            if (mode == "duplicate-live")
                nestedEntries.Add(new("com.openharmony.covertime", "100", 1, 0, true));

            byte[] directMeta = BuildMdtaMetaBox(directEntries);
            byte[] nestedUdta = WrapBox("udta", BuildMdtaMetaBox(nestedEntries));

            // First pass: measure final moov size with track0 using stco and track1 widened to co64.
            byte[] dummyTrak0 = RewriteTrackChunkTable(sourceMp4, traks[0], useCo64: false, new ulong[track0Chunks.Length]);
            byte[] dummyTrak1 = RewriteTrackChunkTable(sourceMp4, traks[1], useCo64: true, new ulong[track1Chunks.Length]);
            byte[] ftypBytes = sourceMp4[ftyp.Start..ftyp.End];
            byte[] mvhdBytes = sourceMp4[mvhd.Start..mvhd.End];
            byte[] mdat1Box = WrapBox("mdat", mdat1Body);
            int moovSize = 8 + mvhdBytes.Length + dummyTrak0.Length + dummyTrak1.Length + directMeta.Length + nestedUdta.Length;

            ulong mdat1DataStart = checked((ulong)(ftypBytes.Length + 8));
            ulong mdat2DataStart = checked((ulong)(ftypBytes.Length + mdat1Box.Length + moovSize + 8));

            var track0AbsOffsets = track0RelOffsets.Select(rel => mdat1DataStart + checked((ulong)rel)).ToArray();
            var track1AbsOffsets = track1RelOffsets.Select(rel => mdat2DataStart + checked((ulong)rel)).ToArray();
            byte[] finalTrak0 = RewriteTrackChunkTable(sourceMp4, traks[0], useCo64: false, track0AbsOffsets);
            byte[] finalTrak1 = RewriteTrackChunkTable(sourceMp4, traks[1], useCo64: true, track1AbsOffsets);

            byte[] moovBody = [.. mvhdBytes, .. finalTrak0, .. finalTrak1, .. directMeta, .. nestedUdta];
            byte[] moovBox = WrapBox("moov", moovBody);
            if (moovBox.Length != moovSize) throw new InvalidOperationException("Unexpected moov size delta.");
            byte[] mdat2Box = WrapBox("mdat", mdat2Body);

            byte[] trailingUuidPayload = [0x91, 0x72, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x01,
                .. Encoding.ASCII.GetBytes("R4-ordinary-trailing")];
            byte[] trailingUuidBox = WrapBox("uuid", trailingUuidPayload);

            return [.. ftypBytes, .. mdat1Box, .. moovBox, .. mdat2Box, .. trailingUuidBox];
        }

        private readonly record struct Mp4Box(int Start, int BodyStart, int End, string Type);

        private static List<Mp4Box> ParseBoxes(byte[] data, int start, int end)
        {
            var result = new List<Mp4Box>();
            int pos = start;
            while (pos + 8 <= end)
            {
                uint size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
                if (size < 8 || pos + size > end) throw new InvalidDataException("Invalid MP4 box.");
                string type = Encoding.ASCII.GetString(data, pos + 4, 4);
                result.Add(new Mp4Box(pos, pos + 8, pos + (int)size, type));
                pos += (int)size;
            }
            return result;
        }

        private static (long Offset, int Length)[] ExtractTrackChunks(byte[] data, Mp4Box trak)
        {
            var mdia = ParseBoxes(data, trak.BodyStart, trak.End).Single(b => b.Type == "mdia");
            var minf = ParseBoxes(data, mdia.BodyStart, mdia.End).Single(b => b.Type == "minf");
            var stbl = ParseBoxes(data, minf.BodyStart, minf.End).Single(b => b.Type == "stbl");
            var stblChildren = ParseBoxes(data, stbl.BodyStart, stbl.End);
            var stsc = stblChildren.Single(b => b.Type == "stsc");
            var stsz = stblChildren.Single(b => b.Type == "stsz");
            var stco = stblChildren.Single(b => b.Type == "stco");

            uint stscCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stsc.BodyStart + 4, 4));
            var stscEntries = new (uint FirstChunk, uint SamplesPerChunk)[stscCount];
            for (int i = 0; i < stscCount; i++)
            {
                int p = stsc.BodyStart + 8 + i * 12;
                stscEntries[i] = (
                    BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4)),
                    BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + 4, 4)));
            }

            uint uniformSampleSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stsz.BodyStart + 4, 4));
            uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stsz.BodyStart + 8, 4));
            var sampleSizes = new int[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                sampleSizes[i] = uniformSampleSize != 0
                    ? checked((int)uniformSampleSize)
                    : checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stsz.BodyStart + 12 + i * 4, 4)));
            }

            uint chunkCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stco.BodyStart + 4, 4));
            var chunks = new (long Offset, int Length)[chunkCount];
            int sampleIndex = 0;
            for (uint c = 1; c <= chunkCount; c++)
            {
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(stco.BodyStart + 8 + (int)(c - 1) * 4, 4));
                uint samplesInChunk = stscEntries[0].SamplesPerChunk;
                for (int e = 0; e < stscEntries.Length; e++)
                {
                    if (stscEntries[e].FirstChunk <= c) samplesInChunk = stscEntries[e].SamplesPerChunk;
                    else break;
                }
                int chunkBytes = 0;
                for (uint s = 0; s < samplesInChunk; s++) chunkBytes += sampleSizes[sampleIndex++];
                chunks[c - 1] = (offset, chunkBytes);
            }
            return chunks;
        }

        private static byte[] RewriteTrackChunkTable(byte[] data, Mp4Box box, bool useCo64, ulong[] offsets)
        {
            if (box.Type is "trak" or "mdia" or "minf" or "stbl")
            {
                using var body = new MemoryStream();
                foreach (var child in ParseBoxes(data, box.BodyStart, box.End))
                {
                    byte[] rewritten = RewriteTrackChunkTable(data, child, useCo64, offsets);
                    body.Write(rewritten, 0, rewritten.Length);
                }
                return WrapBox(box.Type, body.ToArray());
            }
            if (box.Type == "stco")
            {
                int entrySize = useCo64 ? 8 : 4;
                byte[] body = new byte[8 + offsets.Length * entrySize];
                BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4, 4), (uint)offsets.Length);
                for (int i = 0; i < offsets.Length; i++)
                {
                    if (useCo64) BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(8 + i * 8, 8), offsets[i]);
                    else BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(8 + i * 4, 4), checked((uint)offsets[i]));
                }
                return WrapBox(useCo64 ? "co64" : "stco", body);
            }
            return data[box.Start..box.End];
        }

        private static byte[] BuildMdtaMetaBox(IReadOnlyList<MdtaEntry> entries)
        {
            byte[] hdlrBody = new byte[25];
            "mdta"u8.CopyTo(hdlrBody.AsSpan(8, 4));
            byte[] hdlr = WrapBox("hdlr", hdlrBody);

            using var keysStream = new MemoryStream();
            byte[] keysHeader = new byte[8];
            BinaryPrimitives.WriteUInt32BigEndian(keysHeader.AsSpan(4, 4), (uint)entries.Count);
            keysStream.Write(keysHeader, 0, keysHeader.Length);
            foreach (var entry in entries)
            {
                byte[] keyBox = WrapBox("mdta", Encoding.UTF8.GetBytes(entry.Key));
                keysStream.Write(keyBox, 0, keyBox.Length);
            }
            byte[] keys = WrapBox("keys", keysStream.ToArray());

            using var ilstStream = new MemoryStream();
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!entry.IncludeValue) continue;
                byte[] valBytes = Encoding.UTF8.GetBytes(entry.Value);
                byte[] dataBody = new byte[8 + valBytes.Length];
                BinaryPrimitives.WriteUInt32BigEndian(dataBody.AsSpan(0, 4), entry.DataType);
                BinaryPrimitives.WriteUInt32BigEndian(dataBody.AsSpan(4, 4), entry.Locale);
                valBytes.CopyTo(dataBody.AsSpan(8));
                byte[] dataBox = WrapBox("data", dataBody);
                byte[] itemBox = new byte[8 + dataBox.Length];
                BinaryPrimitives.WriteUInt32BigEndian(itemBox.AsSpan(0, 4), (uint)itemBox.Length);
                BinaryPrimitives.WriteUInt32BigEndian(itemBox.AsSpan(4, 4), (uint)(i + 1));
                dataBox.CopyTo(itemBox.AsSpan(8));
                ilstStream.Write(itemBox, 0, itemBox.Length);
            }
            byte[] ilst = WrapBox("ilst", ilstStream.ToArray());

            byte[] metaBody = [0, 0, 0, 0, .. hdlr, .. keys, .. ilst];
            return WrapBox("meta", metaBody);
        }

        private static byte[] WrapBox(string type, byte[] body)
        {
            byte[] box = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), checked((uint)box.Length));
            Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
            body.CopyTo(box, 8);
            return box;
        }
    }

    // ==================== Merged from Media/P9R5StructuredSamsungTests.cs ====================

    public sealed class P9R5StructuredSamsungTests
    {
        [Theory]
        [Trait("Category", "RealSamples")]
        [InlineData("三星.jpg", false, false)] [InlineData("三星.jpg", false, true)]
        [InlineData("三星.heic", true, false)] [InlineData("三星.heic", true, true)]
        [InlineData("红米老款-GV1.JPG", false, true)] [InlineData("小米.jpg", false, true)]
        public async Task CachedOriginalThroughActualNeutralSamsungLifecycle(string filename, bool heic, bool mpv3)
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, filename);
            Assert.True(File.Exists(source), "Required real source missing: " + source);
            string hash = Hash(source);
            string root = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R5_OUTPUTS")
                ?? Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r5-outputs", Guid.NewGuid().ToString("N"));
            string evidence = Path.Combine(root, "real-" + filename.Replace('.', '_') + (mpv3 ? "-mpv3" : "-mpv2"));
            Directory.CreateDirectory(evidence);
            var sourceFacts = await new SourceInspector().InspectAsync(source);
            File.WriteAllText(Path.Combine(evidence, "source-facts.json"), JsonSerializer.Serialize(sourceFacts, new JsonSerializerOptions { WriteIndented = true }));
            using var workspace = new MediaWorkspace();
            var profile = OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, heic ? OutputMediaFormat.HeicMp4 : OutputMediaFormat.JpegMp4);
            try
            {
                var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace, profile.MediaRequirement, PreservationPolicy.Strict);
                File.Copy(bundle.PrimaryImage.Path, Path.Combine(evidence, heic ? "neutral.heic" : "neutral.jpg"), true);
                File.Copy(bundle.MotionVideo!.Path, Path.Combine(evidence, "neutral.mp4"), true);
                File.WriteAllText(Path.Combine(evidence, "neutral.json"), JsonSerializer.Serialize(new { bundle.Manifest, bundle.Semantics, bundle.AuxiliaryMedia, bundle.PreservationCarriers }, new JsonSerializerOptions { WriteIndented = true }));
                Assert.Equal(SourceProtocol.NonLive, (await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path)).Protocol);
                string final = Path.Combine(evidence, heic ? "target.heic" : "target.jpg");
                await StructuredTargetWriterService.WriteAsync(bundle, profile, final, workspace.RootDirectory, true, CancellationToken.None,
                    samsungVariant: mpv3 ? SamsungTargetVariant.Mpv3 : SamsungTargetVariant.Mpv2);
                var expected = new TargetValidationExpectations(5, (uint)profile.Format, (uint)bundle.MotionVideo.VideoCodec, bundle.Semantics.Timing.CoverTimestampUs)
                {
                    UseV2 = true, TargetVersion = mpv3 ? 3u : 2u,
                    Auxiliaries = bundle.Manifest.Where(row => row.Role is not ("PrimaryImage" or "MotionVideo"))
                        .Select(row => new TargetAuxiliaryExpectation(row.Semantic == "GainMap" ? 1u : row.Semantic == "Original" ? 2u : row.Semantic == "MiCameraSubimage" ? 3u : 4u,
                            (uint)row.ImageContainer, (ulong)row.ByteLength, row.Sha256)).ToArray()
                };
                using (var reader = File.OpenRead(final)) NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader, expected, CancellationToken.None), expected);
                // Samsung-compatible EOF locators do not grant strict Google V2 conformance.
                using (var reader = File.OpenRead(final)) Assert.False(NativeTargetValidator.Observe(reader,
                    expected with { TargetProfile = 2, TargetVersion = 1, MediaFormat = heic ? 3u : 0u }, CancellationToken.None).CanPublish);
                if (filename.StartsWith("三星", StringComparison.Ordinal)) Mutations(final, expected, evidence, heic);
            }
            catch (Exception ex) { File.WriteAllText(Path.Combine(evidence, "failure.txt"), ex.ToString()); throw; }
            finally { Assert.Equal(hash, Hash(source)); }
        }
        private static string Hash(string path) { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }

        private static void Mutations(string final, TargetValidationExpectations expected, string evidence, bool heic)
        {
            byte[] original = File.ReadAllBytes(final);
            int table = original.Length - 8 - checked((int)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(original.Length - 8)));
            int count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(table + 8)));
            int motionIndex = Enumerable.Range(0, count).Select(i => table + 12 + i * 12)
                .Single(i => BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(i + 2)) == 0xa30);
            int versionIndex = Enumerable.Range(0, count).Select(i => table + 12 + i * 12)
                .Single(i => BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(i + 2)) == 0xa31);
            int motion = table - checked((int)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(motionIndex + 4)));
            int version = table - checked((int)BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(versionIndex + 4)));
            var cases = new List<(string Name, Action<byte[]> Change, uint Rule)>
            {
                ("footer-magic", b => b[^1] ^= 1, 151),
                ("footer-wrong-size", b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(b.Length - 8), (uint)(12 + count * 12 + 8)), 151),
                ("sef-version", b => b[table + 4] = 106, 151),
                ("count-width", b => b[table + 8]++, 151),
                ("entry-wrong-base", b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(motionIndex + 4), uint.MaxValue), 151),
                ("entry-size", b => b[motionIndex + 8]++, 151),
                ("motion-name", b => b[motion + 8] ^= 1, 151),
                ("motion-prefix", b => b[motion] = 1, 151),
                ("duplicate-marker", b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(versionIndex + 2), 0xa30), 151),
                ("overlap", b => original.AsSpan(motionIndex + 4, 8).CopyTo(b.AsSpan(versionIndex + 4)), 151),
                ("mpv4-version", b => b[version + 30] = (byte)'4', 152)
            };
            if (heic)
            {
                cases.Add(("pointer-relative-base", b => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(motion + 28), 8), 153));
                cases.Add(("pointer-size", b => b[motion + 35] ^= 1, 153));
                cases.Add(("pointer-signature", b => b[motion + 27] = (byte)'3', 153));
                int free = -1, sefd = -1;
                for (int at = 0; at < original.Length;)
                {
                    uint small = BinaryPrimitives.ReadUInt32BigEndian(original.AsSpan(at));
                    int length = small == 1 ? checked((int)BinaryPrimitives.ReadUInt64BigEndian(original.AsSpan(at + 8))) : checked((int)small);
                    Assert.True(length >= 8 && length <= original.Length - at);
                    string type = Encoding.ASCII.GetString(original, at + 4, 4);
                    if (type == "free") free = at; if (type == "sefd") sefd = at;
                    at += length;
                }
                Assert.True(free >= 0 && sefd >= 0);
                int shadow = free, sefdHeader = sefd;
                cases.Add(("shadow-sefd", b => "sefd"u8.CopyTo(b.AsSpan(shadow + 4)), 150));
                cases.Add(("shadow-mpvd", b => "mpvd"u8.CopyTo(b.AsSpan(shadow + 4)), 150));
                cases.Add(("implicit-sefd-size", b => b.AsSpan(sefdHeader, 4).Clear(), 150));
            }
            var rows = new List<object>();
            string negatives = Path.Combine(evidence, "mutations"); Directory.CreateDirectory(negatives);
            foreach (var item in cases)
            {
                byte[] changed = original.ToArray(); item.Change(changed);
                string path = Path.Combine(negatives, item.Name + (heic ? ".heic" : ".jpg")); File.WriteAllBytes(path, changed);
                using var reader = File.OpenRead(path);
                var result = NativeTargetValidator.Observe(reader, expected, CancellationToken.None);
                rows.Add(new { item.Name, byteMutated = true, result.InvocationResult, result.Observed.StructuralStatus, result.Observed.RuleId, expectedRule = item.Rule });
                File.WriteAllText(Path.Combine(negatives, "results.json"), JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
                Assert.Equal(NativeResult.Ok, result.InvocationResult); Assert.False(result.CanPublish); Assert.Equal(item.Rule, result.Observed.RuleId);
            }
            using (var reader = File.OpenRead(final))
            {
                var result = NativeTargetValidator.Observe(reader, expected with { TargetVersion = expected.TargetVersion == 2 ? 3u : 2u }, CancellationToken.None);
                Assert.Equal(NativeResult.Ok, result.InvocationResult); Assert.Equal(152u, result.Observed.RuleId); Assert.False(result.CanPublish);
                rows.Add(new { Name = "wrong-variant-expectation", byteMutated = false, result.InvocationResult, result.Observed.StructuralStatus, result.Observed.RuleId, expectedRule = 152u });
                File.WriteAllText(Path.Combine(negatives, "results.json"), JsonSerializer.Serialize(rows, new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        [Theory]
        [InlineData(false, false)] [InlineData(false, true)] [InlineData(true, false)] [InlineData(true, true)]
        public async Task SyntheticVersionsAndUnknownCoverRemainExplicit(bool unknownCover, bool mpv3)
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(SyntheticVersionsAndUnknownCoverRemainExplicit) + unknownCover + mpv3);
            var bundle = P9TargetTestInputs.Bundle(folder.Path, unknownCover ? null : 0);
            var profile = OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4);
            string final = Path.Combine(folder.Path, "target.jpg");
            await StructuredTargetWriterService.WriteAsync(bundle, profile, final, folder.Path, false, CancellationToken.None,
                samsungVariant: mpv3 ? SamsungTargetVariant.Mpv3 : SamsungTargetVariant.Mpv2);
            var expected = new TargetValidationExpectations(5, 0, 2, unknownCover ? null : 0) { UseV2 = true, TargetVersion = mpv3 ? 3u : 2u };
            using var reader = File.OpenRead(final); NativeTargetValidator.RequirePass(NativeTargetValidator.Observe(reader, expected, CancellationToken.None), expected);
        }

        [Theory]
        [InlineData("share-lock")] [InlineData("stale-hash")] [InlineData("cancelled")] [InlineData("conflict")]
        public async Task SamsungFailureCannotPublishOrChangePreparedInputs(string mode)
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(SamsungFailureCannotPublishOrChangePreparedInputs) + mode);
            var bundle = P9TargetTestInputs.Bundle(folder.Path);
            string final = Path.Combine(folder.Path, "target.jpg");
            if (mode == "stale-hash") File.AppendAllText(bundle.PrimaryImage.Path, "changed");
            if (mode == "conflict") File.WriteAllBytes(final, [1, 3, 7]);
            byte[] before = File.ReadAllBytes(bundle.PrimaryImage.Path);
            using var cancelled = new CancellationTokenSource(); if (mode == "cancelled") cancelled.Cancel();
            using var locked = mode == "share-lock" ? new FileStream(bundle.PrimaryImage.Path, FileMode.Open, FileAccess.Read, FileShare.None) : null;
            Task Write() => StructuredTargetWriterService.WriteAsync(bundle, OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4),
                final, folder.Path, false, cancelled.Token);
            if (mode == "cancelled") await Assert.ThrowsAnyAsync<OperationCanceledException>(Write);
            else await Assert.ThrowsAsync<IOException>(Write);
            locked?.Dispose();
            Assert.Equal(before, File.ReadAllBytes(bundle.PrimaryImage.Path)); Assert.Equal(bundle.MotionVideo!.Sha256, Hash(bundle.MotionVideo.Path));
            if (mode == "conflict") Assert.Equal(new byte[] { 1, 3, 7 }, File.ReadAllBytes(final)); else Assert.False(File.Exists(final));
            Assert.Equal(mode == "conflict" ? 3 : 2, Directory.GetFiles(folder.Path).Length);
        }

        [Fact]
        public async Task OrdinarySefWithoutAuxiliaryRemainsBoundAndPreserved()
        {
            using var folder = new P9TargetTestInputs.Folder(nameof(OrdinarySefWithoutAuxiliaryRemainsBoundAndPreserved));
            byte[] name = Encoding.ASCII.GetBytes("Color_Display_P3");
            byte[] tag = [0, 0, 0xc1, 0x0c, 16, 0, 0, 0, .. name, 1, 2, 3];
            byte[] index = new byte[32]; Encoding.ASCII.GetBytes("SEFH").CopyTo(index, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(4), 107); BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(8), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(index.AsSpan(14), 0xcc1);
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(16), (uint)tag.Length); BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(20), (uint)tag.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(24), 24); Encoding.ASCII.GetBytes("SEFT").CopyTo(index, 28);
            var bundle = P9TargetTestInputs.Bundle(folder.Path, image: [.. P9TargetTestInputs.Image, .. tag, .. index]);
            var facts = await new SourceInspector().InspectAsync(bundle.PrimaryImage.Path);
            Assert.Equal(SourceProtocol.NonLive, facts.Protocol); Assert.Empty(facts.AuxiliaryItems);
            Assert.Equal(2, facts.PreservationCarriers.Count);
            bundle = bundle with { PreservationCarriers = facts.PreservationCarriers };
            string final = Path.Combine(folder.Path, "target.jpg");
            await StructuredTargetWriterService.WriteAsync(bundle, OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4), final, folder.Path, false, CancellationToken.None);
            byte[] output = File.ReadAllBytes(final);
            int table = output.Length - 8 - (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(output.Length - 8));
            int entry = Enumerable.Range(0, (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(table + 8))).Select(i => table + 12 + i * 12)
                .Single(i => BinaryPrimitives.ReadUInt16LittleEndian(output.AsSpan(i + 2)) == 0xcc1);
            int at = table - (int)BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(entry + 4));
            Assert.Equal(tag, output.AsSpan(at, tag.Length).ToArray());
        }

        [Theory]
        [Trait("Category", "DerivedRealSample")]
        [InlineData(5, true)] [InlineData(6, true)] [InlineData(1, false)] [InlineData(9, false)]
        public async Task EquivalentMatrixCodesPreserveBytesButDifferentColorRejects(int matrix, bool accepted)
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, "三星.jpg"); Assert.True(File.Exists(source)); string before = Hash(source);
            var facts = await new SourceInspector().InspectAsync(source);
            byte[] raw = File.ReadAllBytes(source); byte[] video = raw.AsSpan((int)facts.MotionVideo!.ByteOffset, (int)facts.MotionVideo.ByteLength).ToArray();
            int colr = video.AsSpan().IndexOf("colr"u8); Assert.True(colr > 0); Assert.Equal(colr, video.AsSpan().LastIndexOf("colr"u8));
            Assert.Equal("nclx", Encoding.ASCII.GetString(video, colr + 4, 4));
            BinaryPrimitives.WriteUInt16BigEndian(video.AsSpan(colr + 12), (ushort)matrix);
            using var folder = new P9TargetTestInputs.Folder(nameof(EquivalentMatrixCodesPreserveBytesButDifferentColorRejects) + matrix);
            var bundle = P9TargetTestInputs.Bundle(folder.Path); File.WriteAllBytes(bundle.MotionVideo!.Path, video);
            var artifact = bundle.MotionVideo with { VideoCodec = VideoCodec.Hevc, ByteLength = video.Length, Sha256 = Hash(bundle.MotionVideo.Path), FileIdentity = WindowsFileIdentity.Capture(bundle.MotionVideo.Path) };
            bundle = bundle with { MotionVideo = artifact, Manifest = bundle.Manifest.Select(row => row.Role == "MotionVideo" ? row with { ByteLength = artifact.ByteLength, Sha256 = artifact.Sha256! } : row).ToArray() };
            string final = Path.Combine(folder.Path, "target.jpg");
            Task Write() => StructuredTargetWriterService.WriteAsync(bundle, OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.JpegMp4), final, folder.Path, false, CancellationToken.None);
            if (accepted) await Write();
            else { await Assert.ThrowsAsync<IOException>(Write); Assert.False(File.Exists(final)); Assert.Equal(2, Directory.GetFiles(folder.Path).Length); }
            Assert.Equal(video, File.ReadAllBytes(artifact.Path)); Assert.Equal(before, Hash(source));
        }

        [Theory]
        [Trait("Category", "DerivedRealSample")]
        [InlineData(false)] [InlineData(true)]
        public async Task RealHeicPrimaryWithPreparedH264VideoUsesSameSamsungLifecycle(bool mpv3)
        {
            string source = Path.Combine(W2EvidencePaths.CacheRoot, "三星.heic"); Assert.True(File.Exists(source)); string before = Hash(source);
            using var folder = new P9TargetTestInputs.Folder(nameof(RealHeicPrimaryWithPreparedH264VideoUsesSameSamsungLifecycle) + mpv3);
            using var workspace = new MediaWorkspace();
            var profile = OutputProfile.Create(TargetProtocol.SamsungMotionPhoto, OutputMediaFormat.HeicMp4);
            var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace, profile.MediaRequirement, PreservationPolicy.Strict);
            string videoPath = Path.Combine(folder.Path, "prepared-h264.mp4"); File.Copy(Path.Combine(P9TargetTestInputs.Root, "neutral-audio.mp4"), videoPath);
            var video = bundle.MotionVideo! with { Path = videoPath, ByteLength = new FileInfo(videoPath).Length,
                Sha256 = Hash(videoPath), VideoCodec = VideoCodec.H264, FileIdentity = WindowsFileIdentity.Capture(videoPath) };
            bundle = bundle with
            {
                MotionVideo = video,
                Manifest = bundle.Manifest.Select(row => row.Role == "MotionVideo" ? row with
                    { Path = video.Path, ByteLength = video.ByteLength, Sha256 = video.Sha256!, VideoCodec = VideoCodec.H264,
                        StableIdentity = "sha256:" + video.Sha256!.ToLowerInvariant(), SourceOffset = 0,
                        SourceLength = video.ByteLength, SourceSha256 = video.Sha256! } : row).ToArray(),
                Semantics = bundle.Semantics with
                {
                    MotionVideo = new NeutralArtifactSemantics { Role = NeutralArtifactRole.MotionVideo, ContentIdentity = "sha256:" + video.Sha256!.ToLowerInvariant(),
                        Semantic = "MotionVideo", VideoContainer = VideoContainer.Mp4, VideoCodec = VideoCodec.H264, EvidenceState = NeutralEvidenceState.Verified },
                    Timing = new NeutralTimingSemantics { EvidenceState = NeutralEvidenceState.Unknown },
                    Orientation = bundle.Semantics.Orientation with { MotionVideo = new NeutralOrientationTransform
                        { ClockwiseRotationDegrees = 0, Reflection = NeutralReflection.None, RotationEvidence = NeutralEvidenceState.Verified, ReflectionEvidence = NeutralEvidenceState.Verified } }
                }
            };
            string root = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_R5_OUTPUTS")
                ?? Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-workspaces", "p9-r5-outputs", Guid.NewGuid().ToString("N"));
            string evidence = Path.Combine(root, "derived-heic-h264-" + (mpv3 ? "mpv3" : "mpv2")); Directory.CreateDirectory(evidence);
            File.Copy(bundle.PrimaryImage.Path, Path.Combine(evidence, "neutral.heic"), true); File.Copy(videoPath, Path.Combine(evidence, "neutral.mp4"), true);
            File.WriteAllText(Path.Combine(evidence, "classification.json"), JsonSerializer.Serialize(new
                { classification = "Derived: real Samsung HEIC primary after actual Neutral; independent qualified H264/AAC prepared video; not original camera pairing", source, originalSourceSha256 = before,
                    preparedVideoSha256 = video.Sha256, unknownCoverExplicit = true }));
            var receipt = await StructuredTargetWriterService.WriteAsync(bundle, profile, Path.Combine(evidence, "target.heic"), workspace.RootDirectory, true, CancellationToken.None,
                samsungVariant: mpv3 ? SamsungTargetVariant.Mpv3 : SamsungTargetVariant.Mpv2);
            Assert.True(File.Exists(receipt.FinalPath)); Assert.Equal(before, Hash(source)); Assert.Equal(video.Sha256, Hash(videoPath));
        }
    }
}

namespace LivePhotoBox.Core.Tests
{
    using LivePhotoBox.Interop;
    using LivePhotoBox.Services.Protocols;
    using Xunit;

    // ==================== Merged from HuaweiMovingPhotoDifferentialTests.cs ====================

    [Trait("Category", "NativeDifferential")]
    public sealed class HuaweiMovingPhotoDifferentialTests
    {
        [Fact]
        public void BuildTail_IsByteIdenticalToManagedFallback()
        {
            const int coverFrame = 12;
            const int totalFrames = 87;
            const long mp4Size = 12_345_678;

            byte[] expected = HuaweiMovingPhotoProtocol.BuildTail(
                coverFrame, totalFrames, mp4Size, tailPrefix: "v6_f");

            Assert.True(NativeHuaweiMovingPhoto.TryBuildTail(
                coverFrame, totalFrames, mp4Size, 0, 0, "v6_f", out byte[] actual, out string? error), error);

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void BuildTail_WithPreservedHistory_IsByteIdenticalToManagedFallback()
        {
            const int coverFrame = 3;
            const int totalFrames = 45;
            const long mp4Size = 987_654;
            const int originalCoverMs = 1_234;
            const int originalDurationMs = 3_456;

            byte[] expected = HuaweiMovingPhotoProtocol.BuildTail(
                coverFrame, totalFrames, mp4Size, originalCoverMs, originalDurationMs,
                tailPrefix: "v6_f");

            Assert.True(NativeHuaweiMovingPhoto.TryBuildTail(
                coverFrame, totalFrames, mp4Size, originalCoverMs, originalDurationMs,
                "v6_f", out byte[] actual, out string? error), error);

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void BuildTail_RejectsLengthThatCannotFitFixedLiveField()
        {
            Assert.False(NativeHuaweiMovingPhoto.TryBuildTail(
                coverFrame: 0,
                totalFrames: 1,
                mp4Size: long.MaxValue,
                originalCoverMs: 0,
                originalDurationMs: 0,
                prefix: "v6_f",
                out _,
                out string? error));
            Assert.Contains("fixed trailer field", error, StringComparison.OrdinalIgnoreCase);
        }
    }
}
