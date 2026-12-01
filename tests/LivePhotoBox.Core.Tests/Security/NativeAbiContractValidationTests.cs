using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/NativeMediaServiceIoContractTests.cs ====================

public sealed class NativeMediaServiceIoContractTests
{
    [Fact]
    public async Task Inspect_MissingPrimaryPath_MapsToTypedIoFailure()
    {
        using var workspace = new MediaWorkspace();
        string missingPath = workspace.AllocateFilePath("missing-primary", ".jpg");

        SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(
            () => NativeMediaService.InspectMediaAsync(missingPath));

        AssertIoFailure(error, "Primary");
        Assert.IsType<FileNotFoundException>(error.InnerException);
    }

    [Fact]
    public async Task Inspect_MissingCompanionPath_MapsToTypedIoFailure()
    {
        using var workspace = new MediaWorkspace();
        // This fixture is caller-owned, not an output published by the workspace.
        string primaryPath = Path.Combine(Path.GetTempPath(), $"lpb-io-primary-{Guid.NewGuid():N}.jpg");
        string missingCompanionPath = workspace.AllocateFilePath("missing-companion", ".mov");
        File.WriteAllBytes(primaryPath, [0xFF, 0xD8, 0xFF, 0xD9]);

        try
        {
            SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(
                () => NativeMediaService.InspectMediaAsync(primaryPath, missingCompanionPath));

            AssertIoFailure(error, "Secondary");
            Assert.IsType<FileNotFoundException>(error.InnerException);
        }
        finally { File.Delete(primaryPath); }
    }

    [Fact]
    public async Task Inspect_DirectoryPath_MapsToTypedIoFailure()
    {
        using var workspace = new MediaWorkspace();

        SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(
            () => NativeMediaService.InspectMediaAsync(workspace.RootDirectory));

        AssertIoFailure(error, "Primary");
        Assert.NotNull(error.InnerException);
        Assert.True(
            error.InnerException is UnauthorizedAccessException or IOException,
            $"Unexpected preflight exception: {error.InnerException.GetType().FullName}");
    }

    [Fact]
    public async Task Inspect_InvalidPath_MapsToTypedIoFailure()
    {
        SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(
            () => NativeMediaService.InspectMediaAsync("invalid\0path.jpg"));

        AssertIoFailure(error, "Primary");
        Assert.IsType<ArgumentException>(error.InnerException);
    }

    [Fact]
    public async Task Inspect_NullPrimary_RemainsProgrammerError()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => NativeMediaService.InspectMediaAsync(null!));
    }

    [Fact]
    public async Task Inspect_Cancellation_RemainsOperationCanceled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => NativeMediaService.InspectMediaAsync("missing.jpg", cancellationToken: cancellation.Token));
    }

    private static void AssertIoFailure(SourceInspectionException error, string role)
    {
        Assert.Equal(SourceInspectionFailureCategory.Io, error.Category);
        Assert.Equal(SourceInspectionStage.Read, error.Stage);
        Assert.Equal(NativeRuntime.FoundationCapability, error.Capability);
        Assert.Equal(error.Message, error.Reason);
        Assert.Contains(role, error.Reason, StringComparison.Ordinal);
    }
}

// ==================== Merged from Media/NativeStrictMediaValidationTests.cs ====================

[Trait("Category", "NativeDifferential")]
public sealed class NativeStrictMediaValidationTests
{
    [Fact]
    public async Task VivoX300_CorruptedPrimaryWithValidTail_FailsClosed()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("vivo-corrupt-primary", ".jpg");
        SyntheticProtocolFixtures.CreateVivoX300CorruptedPrimaryJpeg(path);

        SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(
            () => new SourceInspector().InspectAsync(path));
        Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
        Assert.Contains("Primary", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("stts")]
    [InlineData("stsz")]
    [InlineData("stsc")]
    [InlineData("stco")]
    public async Task AppleMov_CrossTableMismatch_FailsClosed(string table)
    {
        using var workspace = new TestFixtureWorkspace();
        string imagePath = workspace.AllocateFilePath("apple-strict", ".jpg");
        string videoPath = workspace.AllocateFilePath("apple-strict", ".mov");
        SyntheticProtocolFixtures.CreateAppleJpeg(imagePath);
        SyntheticProtocolFixtures.CreateAppleMov(videoPath);

        byte[] bytes = await File.ReadAllBytesAsync(videoPath);
        int type = bytes.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(table));
        Assert.True(type >= 4, $"Synthetic MOV did not contain {table}.");
        int box = type - 4;
        switch (table)
        {
            case "stts":
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(box + 16, 4), 2);
                break;
            case "stsz":
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(box + 16, 4), 2);
                break;
            case "stsc":
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(box + 20, 4), 2);
                break;
            case "stco":
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(box + 16, 4), 0);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(table));
        }
        await File.WriteAllBytesAsync(videoPath, bytes);

        SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(
            () => new SourceInspector().InspectAsync(imagePath, videoPath));
        Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
    }
}

// ==================== Merged from Media/NativeEdgeValidationTests.cs ====================

public sealed class NativeEdgeValidationTests
{
    private const string LibraryName = "LivePhotoBox.Native";

    [DllImport(LibraryName, EntryPoint = "lpb_transcode_video_v4", CallingConvention = CallingConvention.Cdecl)]
    private static extern NativeResult TranscodeVideoV4Raw(
        nint context,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? inputVideoPath,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? outputVideoPath,
        int targetContainer,
        int targetCodec,
        int crf,
        nint requestPtr,
        ref NativeVideoBackendDiagnostics outDiagnostics,
        ref NativeVideoPreservationResultV2 outPreservation);

    [Fact]
    public void N1_NullRequestPointer_SafelyReturnsInvalidArgumentWithoutAccessViolation()
    {
        using var context = NativeContext.Create(default);
        var diag = new NativeVideoBackendDiagnostics { StructSize = (uint)Marshal.SizeOf<NativeVideoBackendDiagnostics>() };
        var pres = new NativeVideoPreservationResultV2 { StructSize = (uint)Marshal.SizeOf<NativeVideoPreservationResultV2>() };

        // N1 fix verification: must return InvalidArgument (1) rather than crashing with AV reading 0x0000000000000004
        NativeResult result = TranscodeVideoV4Raw(
            context.Handle,
            "dummy_input.mp4",
            "dummy_output.mp4",
            (int)VideoContainer.Mp4,
            (int)VideoCodec.H264,
            23,
            nint.Zero,
            ref diag,
            ref pres);

        Assert.Equal(NativeResult.InvalidArgument, result);
    }

    [Theory]
    [InlineData(12u, 3u, 0u, 0u, false)] // StructSize != 16
    [InlineData(20u, 3u, 0u, 0u, false)] // StructSize != 16
    [InlineData(16u, 0u, 0u, 0u, false)] // ApiVersion == 0
    [InlineData(16u, 4u, 0u, 0u, false)] // ApiVersion == 4
    [InlineData(16u, 1u, 0u, 1u, false)] // ApiVersion == 1, reserved != 0
    [InlineData(16u, 2u, 0u, 1u, false)] // ApiVersion == 2, reserved != 0
    [InlineData(16u, 3u, 0u, 4u, false)] // ApiVersion == 3, reserved bit 2 (unrecognized) set
    [InlineData(16u, 3u, 3u, 0u, false)] // Policy > 2
    public void R2_TranscodeVideoV4_RejectsInvalidRequestParameters(
        uint structSize, uint apiVersion, uint policy, uint reserved, bool shouldPass)
    {
        using var context = NativeContext.Create(default);
        var diag = new NativeVideoBackendDiagnostics { StructSize = (uint)Marshal.SizeOf<NativeVideoBackendDiagnostics>() };
        var pres = new NativeVideoPreservationResultV2 { StructSize = (uint)Marshal.SizeOf<NativeVideoPreservationResultV2>() };

        var req = new NativeVideoPreservationRequestV1
        {
            StructSize = structSize,
            ApiVersion = apiVersion,
            Policy = policy,
            Reserved = reserved
        };

        nint ptr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeVideoPreservationRequestV1>());
        try
        {
            Marshal.StructureToPtr(req, ptr, false);
            NativeResult result = TranscodeVideoV4Raw(
                context.Handle,
                "dummy_input.mp4",
                "dummy_output.mp4",
                (int)VideoContainer.Mp4,
                (int)VideoCodec.H264,
                23,
                ptr,
                ref diag,
                ref pres);

            if (!shouldPass)
            {
                Assert.Equal(NativeResult.InvalidArgument, result);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [Theory]
    [InlineData(true, 3, 1u, 6u, 6)]      // Big-endian, type 3 (SHORT), count 1, value 6 -> Rotate270Cw
    [InlineData(false, 3, 1u, 3u, 3)]     // Little-endian, type 3 (SHORT), count 1, value 3 -> Rotate180
    [InlineData(true, 4, 1u, 8u, 8)]      // Big-endian, type 4 (LONG), count 1, value 8 -> Rotate90Cw
    [InlineData(false, 4, 1u, 6u, 6)]     // Little-endian, type 4 (LONG), count 1, value 6 -> Rotate270Cw
    [InlineData(false, 4, 1u, 65537u, 0)] // Little-endian, type 4, value 65537 (0x10001, would truncate to 1) -> fails closed
    [InlineData(true, 4, 1u, 65537u, 0)]  // Big-endian, type 4, value 65537 -> fails closed
    [InlineData(false, 4, 1u, 9u, 0)]     // Little-endian, type 4, value 9 (out of range 1..8) -> fails closed
    [InlineData(true, 4, 1u, 100u, 0)]    // Big-endian, type 4, value 100 -> fails closed
    [InlineData(true, 4, 1u, 0u, 0)]      // Big-endian, type 4, value 0 (unspecified) -> fails closed
    [InlineData(false, 3, 1u, 0u, 0)]     // Little-endian, type 3, value 0 (unspecified) -> fails closed
    [InlineData(false, 3, 2u, 1u, 0)]     // Count != 1 -> fails closed
    [InlineData(false, 2, 1u, 1u, 0)]     // Type != 3 or 4 -> fails closed
    public void R3_ExifOrientation_RespectsEndiannessAndRejectsIllegalValues(
        bool bigEndian, ushort type, uint count, uint rawValue, int expectedOrientation)
    {
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("exif-orientation", ".jpg");

        byte[] jpeg = BuildSyntheticJpegWithOrientation(bigEndian, type, count, rawValue);
        File.WriteAllBytes(path, jpeg);

        using var context = NativeContext.Create(default);
        var obs = new NativeImageOrientationObservationV1
        {
            StructSize = (uint)Marshal.SizeOf<NativeImageOrientationObservationV1>(),
            ApiVersion = 1
        };

        NativeResult res = NativeMethods.ObserveImageOrientationV1(context.Handle, path, (int)ImageContainer.Jpeg, ref obs);
        Assert.Equal(NativeResult.Ok, res);

        if (expectedOrientation > 0)
        {
            Assert.Equal(NativeImageOrientationStatus.Verified, obs.Status);
            int expectedDegrees = expectedOrientation switch
            {
                3 => 180,
                6 => 90,
                8 => 270,
                _ => 0
            };
            Assert.Equal(expectedDegrees, obs.ClockwiseRotationDegrees);
        }
        else
        {
            // Fails closed to Unknown
            Assert.Equal(NativeImageOrientationStatus.Unknown, obs.Status);
            Assert.Equal(0, obs.ClockwiseRotationDegrees);
        }
    }

    [Fact]
    public async Task R1_ContentValidationFailure_SafelyIsolatesCandidateToQuarantineWithWarning()
    {
        using var workspace = new TestFixtureWorkspace();
        string normalTarget = workspace.AllocateFilePath("test-output", ".jpg");
        string isolationDir = Path.Combine(workspace.RootDirectory, "Quarantined");
        Directory.CreateDirectory(isolationDir);

        // Staged image has orientation 1
        byte[] validJpeg = BuildSyntheticJpegWithOrientation(false, 3, 1, 1);

        // Expectation demands orientation 8 (which contradicts the actual sealed candidate bytes)
        var expectations = new TargetValidationExpectations(1, 1, 1, null)
        {
            ImageOrientation = 8
        };

        var attempt = await WindowsSplitOutputPublisher.TryPublishTargetAsync(
            normalTarget,
            overwriteExisting: false,
            writeStageAsync: async (stream, ct) =>
            {
                await stream.WriteAsync(validJpeg, ct);
                return null;
            },
            expectations: expectations,
            token: CancellationToken.None,
            isolationDirectory: isolationDir);

        // Content validation must NOT publish to normal destination
        Assert.False(File.Exists(normalTarget), "Normal target destination must not exist after validation failure.");

        // Attempt must report isolated candidate
        Assert.True(attempt.IsIsolatedCandidate, "Attempt must indicate candidate was safely isolated.");
        Assert.NotNull(attempt.Failure);
        Assert.IsType<TargetValidationException>(attempt.Failure);

        // Receipt must point to the candidate within isolationDir
        Assert.NotNull(attempt.Receipt);
        Assert.StartsWith(isolationDir, attempt.Receipt.FinalPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(attempt.Receipt.FinalPath), "Candidate file must exist in isolation directory.");
        Assert.Equal(validJpeg.Length, new FileInfo(attempt.Receipt.FinalPath).Length);
    }

    [Fact]
    public async Task T1_PairIsolationRollback_WhenSecondFileFails_CleansUpFirstFile()
    {
        using var workspace = new TestFixtureWorkspace();
        string normalImage = workspace.AllocateFilePath("pair-target", ".jpg");
        string normalVideo = Path.ChangeExtension(normalImage, ".mov");
        string isolationDir = Path.Combine(workspace.RootDirectory, "Quarantine");
        Directory.CreateDirectory(isolationDir);

        byte[] imgBytes = [1, 2, 3, 4, 5];
        byte[] vidBytes = [6, 7, 8, 9, 10];
        string imgHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(imgBytes));
        string vidHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(vidBytes));

        // Create proof with semantic failure to trigger isolation path
        var proof = CreateCandidateProof(
            (ulong)imgBytes.Length, imgHash,
            (ulong)vidBytes.Length, vidHash,
            "Semantic content doubt on dual-file pair");

        // Occupy the destination of the companion video in isolation directory with a directory
        // This causes the rename of slot 1 (video) to fail, testing rollback of slot 0 (image)
        string blockedVideoCandidate = Path.Combine(isolationDir, Path.GetFileName(normalVideo));
        Directory.CreateDirectory(blockedVideoCandidate);

        var attempt = await WindowsSplitOutputPublisher.TryPublishPairCandidateAsync(
            normalImage,
            normalVideo,
            writeImage: async (stream, ct) => { await stream.WriteAsync(imgBytes, ct); return null; },
            writeVideo: async (stream, ct) => { await stream.WriteAsync(vidBytes, ct); return null; },
            candidate: proof,
            completeTransport: () => null,
            token: CancellationToken.None,
            isolationDirectory: isolationDir);

        // Publication must report failure
        Assert.NotNull(attempt.Failure);

        // Neither normal targets nor isolated image candidate should exist
        Assert.False(File.Exists(normalImage), "Normal image must not exist.");
        Assert.False(File.Exists(normalVideo), "Normal video must not exist.");

        // The image candidate file in isolation directory must have been rolled back cleanly
        string isolatedImageCandidate = Path.Combine(isolationDir, Path.GetFileName(normalImage));
        Assert.False(File.Exists(isolatedImageCandidate), "Isolated image candidate must be rolled back and deleted when video move fails.");

        // Isolation directory must contain only our pre-created blocking directory and no orphan files
        string[] orphanFiles = Directory.GetFiles(isolationDir);
        Assert.Empty(orphanFiles);
    }

    [Fact]
    public async Task T2_TransportMismatch_FailsClosed_ZeroOutputInTargetOrQuarantine()
    {
        using var workspace = new TestFixtureWorkspace();
        string normalTarget = workspace.AllocateFilePath("transport-test", ".jpg");
        string isolationDir = Path.Combine(workspace.RootDirectory, "Quarantine");
        Directory.CreateDirectory(isolationDir);

        byte[] stagedJpeg = BuildSyntheticJpegWithOrientation(false, 3, 1, 1);
        byte[] corruptProofBytes = [99, 99, 99];
        string corruptHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(corruptProofBytes));

        // Mismatched hash triggers TargetTransportMismatchException
        var proof = CreateCandidateProof(
            (ulong)stagedJpeg.Length, corruptHash,
            10, corruptHash, "Content rejected");

        string normalVideo = Path.ChangeExtension(normalTarget, ".mov");
        byte[] vidBytes = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

        var attempt = await WindowsSplitOutputPublisher.TryPublishPairCandidateAsync(
            normalTarget,
            normalVideo,
            writeImage: async (stream, ct) => { await stream.WriteAsync(stagedJpeg, ct); return null; },
            writeVideo: async (stream, ct) => { await stream.WriteAsync(vidBytes, ct); return null; },
            candidate: proof,
            completeTransport: () => null,
            token: CancellationToken.None,
            isolationDirectory: isolationDir);

        // Must fail closed (Red)
        Assert.NotNull(attempt.Failure);
        Assert.False(attempt.IsIsolatedCandidate, "Transport mismatch must fail closed and NOT isolate candidate.");
        Assert.False(File.Exists(normalTarget), "Normal image must not exist.");
        Assert.False(File.Exists(normalVideo), "Normal video must not exist.");

        // Quarantine must have ZERO files
        if (Directory.Exists(isolationDir))
        {
            Assert.Empty(Directory.GetFiles(isolationDir));
        }
    }

    [Theory]
    [InlineData(0)] // Complete pair isolated byte for byte, existing normal files preserved.
    [InlineData(1)] // Native stage retirement fails before any isolated publication.
    [InlineData(2)] // Cancel between the two no-replace renames.
    [InlineData(3)] // IO failure between the two no-replace renames.
    public async Task CandidatePair_UsesTransactionalPublicationAndPreservesExistingTargets(int fault)
    {
        using var workspace = new TestFixtureWorkspace();
        string image = workspace.AllocateFilePath("normal", ".jpg");
        string video = Path.ChangeExtension(image, ".mp4");
        byte[] existing = [44, 55];
        File.WriteAllBytes(image, existing); File.WriteAllBytes(video, existing);
        byte[] img = [1, 2, 3], vid = [4, 5, 6, 7];
        var proof = CreateCandidateProof((ulong)img.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(img)),
            (ulong)vid.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(vid)), "Content doubtful");
        string isolation = Path.Combine(workspace.RootDirectory, "isolated");
        using var cancellation = new CancellationTokenSource();
        int releaseCalls = 0;
        WindowsSplitOutputPublisher.TestHook.Value = (trace, _) =>
        {
            if (trace.Boundary == SplitPublicationBoundary.BeforeMissingTargetPublication &&
                trace.FinalPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                Assert.True(File.Exists(Path.Combine(isolation, Path.GetFileName(image))));
                if (fault == 2) cancellation.Cancel();
                if (fault == 3) throw new IOException("Injected second isolated rename failure.");
            }
            return Task.CompletedTask;
        };
        WindowsSplitOutputPublisher.PublicationAttempt attempt;
        try
        {
            attempt = await WindowsSplitOutputPublisher.TryPublishPairCandidateAsync(image, video,
                async (stream, ct) => { await stream.WriteAsync(img, ct); return null; },
                async (stream, ct) => { await stream.WriteAsync(vid, ct); return null; }, proof,
                () => { releaseCalls++; return fault == 1 ? new IOException("Injected Native retirement failure.") : null; },
                cancellation.Token, isolation);
        }
        finally { WindowsSplitOutputPublisher.TestHook.Value = null; }
        Assert.Equal(1, releaseCalls);
        Assert.Equal(existing, File.ReadAllBytes(image)); Assert.Equal(existing, File.ReadAllBytes(video));
        if (fault == 0)
        {
            Assert.True(attempt.IsIsolatedCandidate);
            Assert.IsType<TargetValidationException>(attempt.Failure);
            Assert.Equal(img, File.ReadAllBytes(attempt.Receipt!.FinalPath));
            Assert.Equal(vid, File.ReadAllBytes(attempt.CompanionIsolatedPath!));
            Assert.Equal(2, Directory.GetFiles(isolation, "*", SearchOption.AllDirectories).Length);
        }
        else
        {
            Assert.False(attempt.IsIsolatedCandidate); Assert.NotNull(attempt.Failure);
            if (Directory.Exists(isolation)) Assert.Empty(Directory.GetFiles(isolation, "*", SearchOption.AllDirectories));
        }
        Assert.Equal(2, Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories).Length - (fault == 0 ? 2 : 0));
    }

    [Fact]
    public unsafe void Abi20CandidateEntrypointsRejectUnissuedPlan()
    {
        using var context = NativeContext.Create(default);
        var status = new NativeTargetWriterStatusV1
            { StructSize = (uint)sizeof(NativeTargetWriterStatusV1), Version = 1 };
        Assert.Equal(NativeResult.AuthorityViolation,
            NativeMethods.TargetWriterGetCandidates(context.Handle, 0, null, 0, out uint count, ref status));
        Assert.Equal(0u, count);
        Assert.Equal(NativeResult.AuthorityViolation,
            NativeMethods.TargetWriterReadCandidate(context.Handle, 0, 1, 0, null, 0, out count));
        Assert.Equal(0u, count);
    }

    private static unsafe NativeTargetCandidateProof CreateCandidateProof(ulong imageLength, string imageHash,
        ulong videoLength, string videoHash, string reason)
    {
        var image = new NativeTargetWriterOutputV1 { ByteLength = imageLength };
        var video = new NativeTargetWriterOutputV1 { ByteLength = videoLength };
        Convert.FromHexString(imageHash).CopyTo(new Span<byte>(image.Sha256, 32));
        Convert.FromHexString(videoHash).CopyTo(new Span<byte>(video.Sha256, 32));
        // Synthetic publisher fault injection stays in the test assembly. Production can
        // acquire this failure-only capability only from the Native candidate query.
        return (NativeTargetCandidateProof)Activator.CreateInstance(typeof(NativeTargetCandidateProof),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            null, [image, video, reason], null)!;
    }

    private static byte[] BuildSyntheticJpegWithOrientation(bool bigEndian, ushort type, uint count, uint rawValue)
    {
        // SOI (2 bytes) + APP1 marker (2 bytes) + length (2 bytes) + "Exif\0\0" (6 bytes) + TIFF header (8 bytes) + IFD0
        // IFD0: entry_count (2 bytes) + 1 entry (12 bytes) + next_ifd (4 bytes) = 18 bytes
        // Total TIFF: 8 + 18 = 26 bytes
        byte[] tiff = new byte[26];
        if (bigEndian)
        {
            tiff[0] = (byte)'M';
            tiff[1] = (byte)'M';
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(2, 2), 42);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(4, 4), 8); // IFD0 offset
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(8, 2), 1); // 1 entry
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(10, 2), 0x0112); // Tag 0x0112
            BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(12, 2), type);
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(14, 4), count);
            if (type == 3)
            {
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(18, 2), checked((ushort)rawValue));
                BinaryPrimitives.WriteUInt16BigEndian(tiff.AsSpan(20, 2), 0);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(18, 4), rawValue);
            }
            BinaryPrimitives.WriteUInt32BigEndian(tiff.AsSpan(22, 4), 0); // Next IFD
        }
        else
        {
            tiff[0] = (byte)'I';
            tiff[1] = (byte)'I';
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2, 2), 42);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4, 4), 8);
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10, 2), 0x0112);
            BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(12, 2), type);
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(14, 4), count);
            if (type == 3)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(18, 2), checked((ushort)rawValue));
                BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(20, 2), 0);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(18, 4), rawValue);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(22, 4), 0);
        }

        var jpeg = new System.Collections.Generic.List<byte> { 0xFF, 0xD8, 0xFF, 0xE1 };
        int app1Len = 2 + 6 + tiff.Length;
        jpeg.Add((byte)(app1Len >> 8));
        jpeg.Add((byte)app1Len);
        jpeg.AddRange(Encoding.ASCII.GetBytes("Exif\0\0"));
        jpeg.AddRange(tiff);

        // Minimal SOF0 + SOS to form valid JPEG structure
        jpeg.AddRange([
            0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x10, 0x00, 0x10, 0x01, 0x01, 0x11, 0x00,
            0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0x7F,
            0xFF, 0xD9
        ]);
        return jpeg.ToArray();
    }
}

// ==================== Merged from Media/NativeFailureDiagnosticTests.cs ====================

public sealed class NativeFailureDiagnosticTests
{
    [Fact]
    public void AdditiveDiagnosticHasVersionedBoundedLayoutAndRejectsUnknownVersion()
    {
        Assert.Equal(24, Marshal.SizeOf<NativeFailureDiagnosticV1>());
        using var context = NativeContext.Create();
        var diagnostic = new NativeFailureDiagnosticV1 { StructSize = 24, Version = 1 };
        Assert.Equal(NativeResult.Ok, NativeMethods.GetFailureDiagnosticV1(context.Handle, ref diagnostic));
        Assert.Equal(24U, diagnostic.StructSize);
        Assert.Equal(1U, diagnostic.Version);
        Assert.Equal(0U, diagnostic.Reason);
        diagnostic.Version = 2;
        Assert.Equal(NativeResult.InvalidArgument, NativeMethods.GetFailureDiagnosticV1(context.Handle, ref diagnostic));
        diagnostic.Version = 1; diagnostic.StructSize = 20;
        Assert.Equal(NativeResult.InvalidArgument, NativeMethods.GetFailureDiagnosticV1(context.Handle, ref diagnostic));
    }

    [Theory]
    [InlineData(9)]
    [InlineData(3)]
    [InlineData(8)]
    public void ProductFailureClassificationDoesNotNeedDiagnosticWords(int code)
    {
        var result = (NativeResult)code;
        using var context = NativeContext.Create();
        var events = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        AppDomain.CurrentDomain.FirstChanceException += observer;
        Exception failure;
        try { failure = context.CreateFailure(result); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.True(result switch {
            NativeResult.Unsupported => failure is NotSupportedException,
            NativeResult.Cancelled => failure is OperationCanceledException,
            _ => failure is LivePhotoBox.Media.Extraction.ExtractionException
                { Category: LivePhotoBox.Media.Extraction.ExtractionFailureCategory.SourceChanged }
        });
    }
}
