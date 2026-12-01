namespace LivePhotoBox.Core.Tests
{
    using System.Reflection;
    using System.Runtime.InteropServices;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Services.Protocols;
    using LivePhotoBox.Services;
    using Xunit;

    // ==================== Merged from P9LegacyMutationBoundaryTests.cs ====================

    public sealed class P9LegacyMutationBoundaryTests
    {
        [Theory]
        [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
        [InlineData(4)] [InlineData(5)] [InlineData(6)]
        public unsafe void ProductionRawEntry_RejectsWithoutAuthorityAndDoesNotTouchBuffers(int entry)
        {
            byte[] input = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
                (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0, 0, 0, 0,
                (byte)'i', (byte)'s', (byte)'o', (byte)'2', (byte)'m', (byte)'p', (byte)'4', (byte)'2',
                0, 0, 0, 8, (byte)'m', (byte)'o', (byte)'o', (byte)'v',
                0, 0, 0, 8, (byte)'m', (byte)'d', (byte)'a', (byte)'t'];
            byte[] baseline = input.ToArray();
            byte[] json = "vivo{\"com.android.camera.livephoto\":\"00112233445566778899aabbccdd\"}"u8.ToArray();
            byte[] output = Enumerable.Repeat((byte)0xA7, 512).ToArray();
            byte[] outputBaseline = output.ToArray();
            byte[] userType = "vivoMediaExtInfo\0"u8.ToArray();
            using var context = NativeContext.Create();
            fixed (byte* pIn = input)
            fixed (byte* pJson = json)
            fixed (byte* pOut = output)
            fixed (byte* pUser = userType)
            {
                // The same gate must cover full buffers, undersized buffers and output-size queries.
                foreach (int mode in new[] { 0, 1, 2 })
                {
                    nuint written = 99;
                    byte* destination = mode == 2 ? null : pOut;
                    nuint capacity = mode == 0 ? (nuint)output.Length : 0;
                    NativeResult result = entry switch
                    {
                        0 => NativeMethods.HuaweiPatchHeicFtyp(context.Handle, pIn, (nuint)input.Length),
                        1 => NativeMethods.HuaweiPatchMp4(context.Handle, pIn, (nuint)input.Length),
                        2 => NativeMethods.RewriteVivoImageMetadata(context.Handle, pIn, (nuint)input.Length,
                            pJson, (nuint)json.Length, 1, destination, capacity, out written),
                        3 => NativeMethods.RewriteVivoVideoMetadata(context.Handle, pIn, (nuint)input.Length,
                            pJson, (nuint)json.Length, destination, capacity, out written),
                        4 => StripUuid(context.Handle, pIn, (nuint)input.Length, pUser, destination, capacity, out written),
                        5 => StripTracks(context.Handle, pIn, (nuint)input.Length, null, 0, destination, capacity, out written),
                        _ => StripMdta(context.Handle, pIn, (nuint)input.Length,
                            null, 0, null, 0, null, 0, destination, capacity, out written)
                    };
                    Assert.Equal(NativeResult.AuthorityViolation, result);
                    if (entry >= 2) Assert.Equal((nuint)0, written);
                    Assert.Equal(baseline, input);
                    Assert.Equal(outputBaseline, output);
                    Assert.Contains("AuthorityViolation", context.GetLastError());
                }
                Assert.Equal(NativeResult.InvalidArgument,
                    NativeMethods.HuaweiPatchMp4(0, pIn, (nuint)input.Length));
            }
        }

        [Fact]
        public void ManagedHistoricalEntries_RejectBeforeAnyPathOrPredicateSideEffect()
        {
            using var workspace = new TestFixtureWorkspace();
            string root = workspace.RootDirectory;
            string image = Path.Combine(root, "input.jpg");
            string video = Path.Combine(root, "input.mp4");
            string absent = Path.Combine(root, "never-created.heic");
            byte[] baseline = [0xFF, 0xD8, 0xFF, 0xD9];
            File.WriteAllBytes(image, baseline);
            File.WriteAllBytes(video, baseline);
            // Existing fixed-name legacy temporary objects must remain foreign and untouched.
            foreach (string suffix in new[] { ".lpb_uuid_strip.tmp", ".lpb_track_strip.tmp", ".lpb_mdta_strip.tmp" })
                File.WriteAllBytes(video + suffix, baseline);
            Assert.False(File.Exists(absent));
            string[] before = Directory.GetFileSystemEntries(root).OrderBy(x => x).ToArray();
            byte[] maker = AppleMakerNoteWriter.BuildMakerNote("11111111-2222-3333-4444-555566667777");
            Assert.NotEmpty(maker);

            Reject(AppleMakerNoteWriter.TryInjectIntoJpeg(image, maker, out string? error), error);
            Reject(AppleMakerNoteWriter.TryStripAppleLivePhotoEntries(image, out error), error);
            Reject(AppleMakerNoteWriter.TryWriteContentIdentifier(image, "cid", out error), error);
            Reject(AppleMakerNoteWriter.TryInjectAppleMakerNoteIntoHeic(absent, "cid", out error), error);
            Reject(AppleMakerNoteWriter.TryInjectMakerNoteIntoHeic(absent, maker, out error), error);
            Reject(AppleMakerNoteWriter.TryNormalizeExifItem(absent, out error), error);

            // Deleted historical protocol writers must remain completely absent from LivePhotoBox.Core.dll.
            Assembly coreAssembly = typeof(LivePhotoMergeService).Assembly;
            string[] removedLegacyWriters =
            [
                "AppleLivePhotoMebxWriter",
                "AppleLivePhotoMovBuilderV2",
                "HeifAuxImageWriter",
                "Mp4MdtaKeyStripper",
                "UltraHdrJpegWriter",
                "VivoDualFileMetadataWriter"
            ];
            foreach (string typeName in removedLegacyWriters)
            {
                Assert.Null(coreAssembly.GetType("LivePhotoBox.Services.Protocols." + typeName, throwOnError: false));
                Assert.DoesNotContain(coreAssembly.GetTypes(), t => string.Equals(t.Name, typeName, StringComparison.Ordinal));
            }

            Assert.Equal(before, Directory.GetFileSystemEntries(root).OrderBy(x => x).ToArray());
            foreach (string file in before) Assert.Equal(baseline, File.ReadAllBytes(file));
        }

        [Theory]
        [InlineData("WriteNativeAsync")]
        [InlineData("WriteHuaweiNativeAsync")]
        [InlineData("PatchMp4TooAtom")]
        public void HistoricalRawMerge_EntriesAreAbsentFromProductionMergeService(string methodName)
        {
            const BindingFlags AllStaticAndInstance =
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            Assert.Null(typeof(LivePhotoMergeService).GetMethod(methodName, AllStaticAndInstance));
        }

        [Fact]
        public async Task HistoricalHighLevelMerge_RejectsInvalidMediaWithoutPublishing()
        {
            using var workspace = new TestFixtureWorkspace();
            string root = workspace.RootDirectory;
            string image = Path.Combine(root, "input.jpg"), video = Path.Combine(root, "input.mp4"), target = Path.Combine(root, "target.jpg");
            File.WriteAllBytes(image, [255, 216, 255, 217]); File.WriteAllText(video, "not-a-video");
            byte[] original = [9, 8, 7]; File.WriteAllBytes(target, original);
            var rejection = await Assert.ThrowsAsync<IOException>(() => LivePhotoMergeService.WriteLivePhotoAsync(image, video, target, 2, CancellationToken.None));
            Assert.False(string.IsNullOrWhiteSpace(rejection.Message));
            Assert.Equal(original, File.ReadAllBytes(target));
            Assert.Empty(Directory.GetFiles(root, ".lpb-split-*.tmp"));
        }

        [Fact]
        public void RawHarnessWriterHelpers_AreAbsentFromProductionAssembly()
        {
            var assembly = typeof(AppleMakerNoteWriter).Assembly;
            foreach (string name in new[] { "NativeJpegEditor", "NativeSamsungSef", "NativeMp4MdtaKeyStripper" })
                Assert.Null(assembly.GetType("LivePhotoBox.Interop." + name));
            Assert.DoesNotContain(assembly.GetTypes(), t => t.Name.StartsWith("Legacy", StringComparison.Ordinal)
                && t.Namespace == "LivePhotoBox.Services.Protocols");
        }

        private static void Reject(bool success, string? error)
        {
            Assert.False(success);
            Assert.Contains("AuthorityViolation", error);
        }

        [DllImport(NativeMethods.LibraryName, EntryPoint = "lpb_mp4_strip_uuid_box", CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe NativeResult StripUuid(nint context, byte* input, nuint size,
            byte* userType, byte* output, nuint capacity, out nuint written);
        [DllImport(NativeMethods.LibraryName, EntryPoint = "lpb_mp4_strip_stsd_tracks", CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe NativeResult StripTracks(nint context, byte* input, nuint size,
            nint* keys, nuint keyCount, byte* output, nuint capacity, out nuint written);
        [DllImport(NativeMethods.LibraryName, EntryPoint = "lpb_mp4_strip_mdta_keys", CallingConvention = CallingConvention.Cdecl)]
        private static extern unsafe NativeResult StripMdta(nint context, byte* input, nuint size,
            nint* starts, nuint startsCount, nint* contains, nuint containsCount, nint* values, nuint valuesCount,
            byte* output, nuint capacity, out nuint written);
    }
}

namespace LivePhotoBox.Core.Tests.Media
{
    using System.Buffers.Binary;
    using System.IO;
    using System.Linq;
    using System.Runtime.InteropServices;
    using System.Security.Cryptography;
    using System.Text;
    using System;
    using LivePhotoBox.Core.Tests.Support;
    using LivePhotoBox.Interop;
    using LivePhotoBox.Media.Models;
    using LivePhotoBox.Media.Video;
    using LivePhotoBox.Media.Workspace;
    using LivePhotoBox.Media;
    using LivePhotoBox.Protocols.Cleaning;
    using Xunit;

    // ==================== Merged from Media/P9TargetWriterAbiTests.cs ====================

    public sealed class P9TargetWriterAbiTests
    {
        [Fact]
        public void VersionedWriterLayoutsMatchNativeX64TransportWithoutPlatformHandles()
        {
            Assert.Equal(8, IntPtr.Size);
            Assert.Equal(32, Marshal.SizeOf<LivePhotoBox.Interop.NativeFileIdentity>());
            Assert.Equal(1112, Marshal.SizeOf<NativeTargetWriterArtifactV1>());
            Assert.Equal(24, Marshal.OffsetOf<NativeTargetWriterArtifactV1>(nameof(NativeTargetWriterArtifactV1.ExpectedIdentity)).ToInt32());
            Assert.Equal(56, Marshal.OffsetOf<NativeTargetWriterArtifactV1>(nameof(NativeTargetWriterArtifactV1.Sha256)).ToInt32());
            Assert.Equal(88, Marshal.OffsetOf<NativeTargetWriterArtifactV1>(nameof(NativeTargetWriterArtifactV1.PathUtf8)).ToInt32());
            Assert.Equal(1080, Marshal.SizeOf<NativeTargetWriterRequestV1>());
            Assert.Equal(32, Marshal.OffsetOf<NativeTargetWriterRequestV1>(nameof(NativeTargetWriterRequestV1.Artifacts)).ToInt32());
            Assert.Equal(40, Marshal.OffsetOf<NativeTargetWriterRequestV1>(nameof(NativeTargetWriterRequestV1.CoverTimestampUs)).ToInt32());
            Assert.Equal(56, Marshal.OffsetOf<NativeTargetWriterRequestV1>(nameof(NativeTargetWriterRequestV1.StagingDirectoryUtf8)).ToInt32());
            Assert.Equal(144, Marshal.SizeOf<NativeTargetWriterOutputV1>());
            Assert.Equal(48, Marshal.OffsetOf<NativeTargetWriterOutputV1>(nameof(NativeTargetWriterOutputV1.Identity)).ToInt32());
            Assert.Equal(80, Marshal.OffsetOf<NativeTargetWriterOutputV1>(nameof(NativeTargetWriterOutputV1.Sha256)).ToInt32());
            Assert.Equal(112, Marshal.OffsetOf<NativeTargetWriterOutputV1>(nameof(NativeTargetWriterOutputV1.RequestFingerprint)).ToInt32());
            Assert.Equal(32, Marshal.SizeOf<NativeTargetWriterStatusV1>());
            Assert.Equal(24, Marshal.OffsetOf<NativeTargetWriterStatusV1>(nameof(NativeTargetWriterStatusV1.Generation)).ToInt32());
            Assert.Equal(1272, Marshal.SizeOf<NativeTargetWriterRequestV3>());
            Assert.Equal(1256, Marshal.OffsetOf<NativeTargetWriterRequestV3>(nameof(NativeTargetWriterRequestV3.CompoundPrimaryToken)).ToInt32());
            Assert.Equal(56, Marshal.SizeOf<NativeCompoundPrimaryObservation>());
        }

        [Fact]
        public unsafe void MalformedWriterRequestCannotIssueAuthorityOrProduceOutput()
        {
            using var context = NativeContext.Create(CancellationToken.None);
            using var operation = context.AcquireOperationLease();
            var request = new NativeTargetWriterRequestV1
            {
                StructSize = (uint)sizeof(NativeTargetWriterRequestV1), Version = 1,
                TargetProfile = 2, TargetVersion = 1, MediaFormat = 0, ArtifactCount = 0
            };
            NativeResult result = NativeMethods.TargetWriterPrepare(operation.Handle, &request, out nint plan);
            Assert.NotEqual(NativeResult.Ok, result);
            Assert.Equal(nint.Zero, plan);
        }
    }

    // ==================== Merged from Media/P6NativeObservationBoundaryTests.cs ====================

    /// <summary>Synthetic container/Win32 boundary checks; these are not real-sample preservation evidence.</summary>
    public sealed class P6NativeObservationBoundaryTests
    {
        [Theory]
        [InlineData(0, uint.MaxValue, 0)]
        [InlineData(1, uint.MaxValue, 0)]
        [InlineData(0, 2u, 0)]
        [InlineData(1, 2u, 0)]
        [InlineData(0, 1u, 2)]
        [InlineData(1, 1u, 2)]
        public void P6_IpmaCountBeyondAvailableBytes_FailsClosedAndReleasesFile(
            byte version, uint declaredEntries, byte declaredAssociations)
        {
            using var workspace = new TestFixtureWorkspace();
            string path = workspace.AllocateFilePath("ipma-count-budget", ".heic");
            File.WriteAllBytes(path, BuildHeif(version, declaredEntries, declaredAssociations));
            using var context = NativeContext.Create(default);

            // Direct ABI calls let us verify Unknown rather than just a managed exception.
            // Reopening exclusively on every iteration identifies a leaked handle for this
            // exact fixture without process-wide handle-count noise from parallel tests.
            for (int iteration = 0; iteration < 64; iteration++)
            {
                var orientation = new NativeImageOrientationObservationV1
                {
                    StructSize = (uint)Marshal.SizeOf<NativeImageOrientationObservationV1>(),
                    ApiVersion = 1,
                    Status = NativeImageOrientationStatus.Verified,
                    ClockwiseRotationDegrees = 270,
                    RotationEvidence = NativeImageOrientationEvidence.Verified,
                    ReflectionEvidence = NativeImageOrientationEvidence.Verified
                };
                Assert.Equal(NativeResult.Ok, NativeMethods.ObserveImageOrientationV1(
                    context.Handle, path, (int)ImageContainer.Heic, ref orientation));
                Assert.Equal(NativeImageOrientationStatus.Unknown, orientation.Status);
                Assert.Equal(0, orientation.ClockwiseRotationDegrees);
                Assert.Equal(NativeImageOrientationEvidence.Unknown, orientation.RotationEvidence);
                Assert.Equal(NativeImageOrientationEvidence.Unknown, orientation.ReflectionEvidence);
                Assert.Equal(0u, orientation.Reserved0);

                var preservation = new NativePreservationObservation
                {
                    StructSize = (uint)Marshal.SizeOf<NativePreservationObservation>()
                };
                Assert.Equal(NativeResult.Ok, NativeMethods.lpb_capture_preservation_observation(
                    context.Handle, path, (int)SourceProtocol.Unknown, (int)ImageContainer.Heic, ref preservation));
                const uint iccParseError = 0x00020000u; // LPB_POBS_ICC_PARSE_ERROR
                Assert.NotEqual(0u, preservation.Flags & iccParseError);
                Assert.True(string.IsNullOrEmpty(preservation.IccSha256));

                using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.True(exclusive.Length > 0);
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public void P6_IpmaEntryAtExactByteBudget_RemainsSupported(byte version)
        {
            using var workspace = new TestFixtureWorkspace();
            string path = workspace.AllocateFilePath("ipma-exact-budget", ".heic");
            File.WriteAllBytes(path, BuildHeif(version, 1, 0));
            using var context = NativeContext.Create(default);
            var orientation = new NativeImageOrientationObservationV1
            {
                StructSize = (uint)Marshal.SizeOf<NativeImageOrientationObservationV1>(),
                ApiVersion = 1
            };
            Assert.Equal(NativeResult.Ok, NativeMethods.ObserveImageOrientationV1(
                context.Handle, path, (int)ImageContainer.Heic, ref orientation));
            Assert.Equal(NativeImageOrientationStatus.Verified, orientation.Status);
            Assert.Equal(0, orientation.ClockwiseRotationDegrees);
            Assert.Equal(NativeImageOrientationEvidence.Verified, orientation.RotationEvidence);
            Assert.Equal(NativeImageOrientationEvidence.Verified, orientation.ReflectionEvidence);
        }

        [Theory]
        [InlineData(65536, true)]
        [InlineData(65537, false)]
        public void P6_IpmaCompleteV1Graph_EnforcesObservationItemBudget(int entries, bool withinBudget)
        {
            // Every entry is physically present and has a distinct 32-bit id. The
            // negative case therefore reaches the resource budget, not the byte guard.
            byte[] ipma = new byte[8 + entries * 5];
            ipma[0] = 1;
            BinaryPrimitives.WriteUInt32BigEndian(ipma.AsSpan(4), (uint)entries);
            for (int item = 0; item < entries; item++)
                BinaryPrimitives.WriteUInt32BigEndian(ipma.AsSpan(8 + item * 5), (uint)item);

            using var workspace = new TestFixtureWorkspace();
            string path = workspace.AllocateFilePath("ipma-complete-v1-budget", ".heic");
            File.WriteAllBytes(path, BuildHeifWithIpma(ipma));
            using var context = NativeContext.Create(default);
            var orientation = new NativeImageOrientationObservationV1
            {
                StructSize = (uint)Marshal.SizeOf<NativeImageOrientationObservationV1>(),
                ApiVersion = 1
            };
            Assert.Equal(NativeResult.Ok, NativeMethods.ObserveImageOrientationV1(
                context.Handle, path, (int)ImageContainer.Heic, ref orientation));
            Assert.Equal(withinBudget ? NativeImageOrientationStatus.Verified : NativeImageOrientationStatus.Unknown,
                orientation.Status);
            Assert.Equal(withinBudget ? NativeImageOrientationEvidence.Verified : NativeImageOrientationEvidence.Unknown,
                orientation.RotationEvidence);
            Assert.Equal(withinBudget ? NativeImageOrientationEvidence.Verified : NativeImageOrientationEvidence.Unknown,
                orientation.ReflectionEvidence);

            var preservation = new NativePreservationObservation
            {
                StructSize = (uint)Marshal.SizeOf<NativePreservationObservation>()
            };
            Assert.Equal(NativeResult.Ok, NativeMethods.lpb_capture_preservation_observation(
                context.Handle, path, (int)SourceProtocol.Unknown, (int)ImageContainer.Heic, ref preservation));
            Assert.Equal(withinBudget ? 0u : 0x00020000u, preservation.Flags & 0x00020000u);
            using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Equal(8 + entries * 5, ipma.Length);
        }

        private static byte[] BuildHeif(byte version, uint entries, byte associations)
        {
            byte[] entry = version == 0 ? [0, 1, associations] : [0, 0, 0, 1, associations];
            byte[] ipma = new byte[8 + entry.Length];
            ipma[0] = version;
            BinaryPrimitives.WriteUInt32BigEndian(ipma.AsSpan(4), entries);
            entry.CopyTo(ipma, 8); // Deliberately no bytes for the declared associations.
            return BuildHeifWithIpma(ipma);
        }

        private static byte[] BuildHeifWithIpma(byte[] ipma)
        {
            byte[] ipco = Box("ipco", Box("irot", [3]));
            byte[] iprp = Box("iprp", Join(ipco, Box("ipma", ipma)));
            byte[] pitm = Box("pitm", [0, 0, 0, 0, 0, 1]);
            return Join(Box("ftyp", [.. Encoding.ASCII.GetBytes("mif1"), 0, 0, 0, 0]),
                Box("meta", Join([0, 0, 0, 0], pitm, iprp)));
        }

        private static byte[] Box(string type, byte[] body)
        {
            byte[] result = new byte[8 + body.Length];
            BinaryPrimitives.WriteUInt32BigEndian(result, (uint)result.Length);
            Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
            body.CopyTo(result, 8);
            return result;
        }

        private static byte[] Join(params byte[][] arrays) => arrays.SelectMany(bytes => bytes).ToArray();
    }

    // ==================== Merged from Media/P6FinalObservationIdentityTests.cs ====================

    public sealed class P6FinalObservationIdentityTests
    {
        [Theory]
        [InlineData("video-write")]
        [InlineData("video-delete")]
        [InlineData("image-write")]
        [InlineData("gainmap-write")]
        [InlineData("namespace-rename")]
        [Trait("Category", "RealSamples")]
        public async Task P6_FinalObservations_RetainReadLeasesAcrossNativeProbe(string attack)
        {
            using var workspace = new MediaWorkspace();
            var cleaner = new CapturingCleaner();
            var probe = new AttackingProbe(cleaner, workspace, attack);
            var bundle = await new NeutralMediaService(cleaner: cleaner, videoConverter: probe)
                .CreateNeutralBundleAsync(TestSampleResolver.ResolveSample("vivo.jpg"), null, workspace);

            Assert.True(probe.AttackAttempted);
            Assert.True(probe.AttackBlocked);
            Assert.NotNull(bundle.MotionVideo);
            var actual = await new VideoConverter().ProbeAsync(bundle.MotionVideo.Path);
            Assert.Equal(actual.Container, bundle.MotionVideo.VideoContainer);
            Assert.Equal(actual.RotationDegrees, bundle.Semantics.Orientation.MotionVideo!.ClockwiseRotationDegrees);
            foreach (var row in bundle.Manifest.Where(r => r.Role is "PrimaryImage" or "MotionVideo"))
                Assert.Equal(row.Sha256, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(row.Path))), ignoreCase: true);
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task P6_FinalObservations_RejectPreexistingWriterAndReleaseAcquiredLeases()
        {
            using var workspace = new MediaWorkspace();
            var cleaner = new CapturingCleaner(keepWriter: true);
            try
            {
                await Assert.ThrowsAsync<IOException>(() => new NeutralMediaService(cleaner: cleaner)
                    .CreateNeutralBundleAsync(TestSampleResolver.ResolveSample("vivo.jpg"), null, workspace));
                Assert.NotNull(cleaner.Result);
            }
            finally { cleaner.Writer?.Dispose(); }
            // Partial lease acquisition must unwind before the caller cleans up.
            using var exclusive = File.Open(cleaner.Result!.CleanedImage!.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }

        [Fact]
        [Trait("Category", "RealSamples")]
        public async Task P6_FinalObservations_RejectByteIdenticalReplacementObjectBeforeObservation()
        {
            using var fixture = new TestFixtureWorkspace();
            using var workspace = new MediaWorkspace();
            var cleaner = new ReplacingCleaner(fixture);
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => new NeutralMediaService(cleaner: cleaner)
                    .CreateNeutralBundleAsync(TestSampleResolver.ResolveSample("红米老款-GV1.JPG"), null, workspace));
                Assert.True(cleaner.Replaced);
            }
            finally { cleaner.Restore(); }
        }

        private sealed class CapturingCleaner(bool keepWriter = false) : ISourceProtocolCleaner
        {
            internal ProtocolCleanResult? Result { get; private set; }
            internal FileStream? Writer { get; private set; }
            public async Task<ProtocolCleanResult> CleanAsync(ProtocolCleanRequest request, IMediaWorkspace workspace,
                CancellationToken cancellationToken = default)
            {
                Result = await new SourceProtocolCleaner().CleanAsync(request, workspace, cancellationToken);
                if (keepWriter)
                    Writer = File.Open(Result.CleanedVideo!.Path, FileMode.Open, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete);
                return Result;
            }
        }

        private sealed class AttackingProbe(CapturingCleaner cleaner, IMediaWorkspace workspace, string attack) : IVideoConverter
        {
            internal bool AttackAttempted { get; private set; }
            internal bool AttackBlocked { get; private set; }
            private readonly VideoConverter _inner = new();
            public Task<VideoConversionResult> ConvertAsync(VideoConversionRequest request, CancellationToken cancellationToken = default) =>
                _inner.ConvertAsync(request, cancellationToken);
            public async Task<VideoFacts> ProbeAsync(string path, CancellationToken cancellationToken = default)
            {
                AttackAttempted = true;
                try
                {
                    switch (attack)
                    {
                        case "video-write": using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } break;
                        case "video-delete": File.Delete(path); break;
                        case "image-write": using (File.Open(cleaner.Result!.CleanedImage!.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } break;
                        case "gainmap-write": using (File.Open(cleaner.Result!.CleanedGainMap!.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { } break;
                        case "namespace-rename": Directory.Move(workspace.RootDirectory, workspace.RootDirectory + "-foreign"); break;
                        default: throw new ArgumentOutOfRangeException(nameof(attack));
                    }
                }
                catch (IOException) { AttackBlocked = true; }
                return await _inner.ProbeAsync(path, cancellationToken);
            }
        }

        private sealed class ReplacingCleaner(IMediaWorkspace fixture) : ISourceProtocolCleaner
        {
            private string? _path, _original, _foreign;
            internal bool Replaced { get; private set; }
            public async Task<ProtocolCleanResult> CleanAsync(ProtocolCleanRequest request, IMediaWorkspace workspace,
                CancellationToken cancellationToken = default)
            {
                var result = await new SourceProtocolCleaner().CleanAsync(request, workspace, cancellationToken);
                _path = result.CleanedImage!.Path;
                _original = fixture.AllocateFilePath("producer-original", ".jpg");
                _foreign = fixture.AllocateFilePath("foreign-replacement", ".jpg");
                File.Copy(_path, _foreign);
                File.Move(_path, _original);
                File.Move(_foreign, _path);
                Replaced = true;
                return result;
            }
            internal void Restore()
            {
                if (!Replaced) return;
                File.Move(_path!, _foreign!);
                File.Move(_original!, _path!);
            }
        }
    }

    // ==================== Merged from Media/P9R8RemuxProofAbiTests.cs ====================

    public sealed class P9R8RemuxProofAbiTests
    {
        [Fact]
        public void AdditiveProofLayoutKeepsOldMetadataLayoutUnchanged()
        {
            Assert.Equal(96,Marshal.SizeOf<NativeVideoPreservationResultV1>());
            Assert.Equal(192,Marshal.SizeOf<NativeVideoPreservationResultV2>());
            Assert.Equal(16,(int)Marshal.OffsetOf<NativeVideoPreservationResultV2>(nameof(NativeVideoPreservationResultV2.Metadata)));
            Assert.Equal(112,(int)Marshal.OffsetOf<NativeVideoPreservationResultV2>(nameof(NativeVideoPreservationResultV2.SourceLength)));
            Assert.Equal(128,(int)Marshal.OffsetOf<NativeVideoPreservationResultV2>(nameof(NativeVideoPreservationResultV2.SourceFileSha256)));
        }

        [Theory]
        [InlineData(0U,0U)]
        [InlineData(1U,0U)]
        [InlineData(3U,0U)]
        [InlineData(2U,1U)]
        public void BadVersionOrReservedRequestFailsWithoutOutputOrSuccessProof(uint version,uint reserved)
        {
            using var folder=new P9TargetTestInputs.Folder(nameof(BadVersionOrReservedRequestFailsWithoutOutputOrSuccessProof)+version+reserved);
            using var context=NativeContext.Create();
            var request=new NativeVideoPreservationRequestV1{StructSize=16,ApiVersion=1,Policy=0,Reserved=reserved};
            var diagnostics=new NativeVideoBackendDiagnostics{StructSize=208};
            var proof=new NativeVideoPreservationResultV2{StructSize=192,ApiVersion=version,ProofKind=1,ProofFlags=1};
            var result=NativeMethods.TranscodeVideoV4(context.Handle,"missing-source.mov",Path.Combine(folder.Path,"no.mp4"),1,1,23,
                in request,ref diagnostics,ref proof);
            Assert.NotEqual(NativeResult.Ok,result);
            Assert.Equal(0U,proof.ProofKind);Assert.Equal(0U,proof.ProofFlags);Assert.Equal(0U,proof.Metadata.Status);
            Assert.Empty(Directory.GetFiles(folder.Path));
        }
    }
}
