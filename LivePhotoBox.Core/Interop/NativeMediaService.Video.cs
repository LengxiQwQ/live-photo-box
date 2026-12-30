using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using LivePhotoBox.Media.Workspace;
namespace LivePhotoBox.Interop;

public static partial class NativeMediaService
{
    private static unsafe bool ConfigureVideoEncoderAdapters(NativeContext context, bool preferHardware)
    {
        if (!preferHardware)
            return false;

        string? preference = HardwareService.GetVideoHardwarePreference();
        if (preference == HardwareService.CpuVideoHardware)
            return false;

        var devices = HardwareService.GetVideoEncoderAdapters(preference);
        int count = Math.Min(devices.Length, 32);
        NativeVideoEncoderAdapter* adapters = stackalloc NativeVideoEncoderAdapter[count];
        for (int i = 0; i < count; i++)
        {
            adapters[i] = new NativeVideoEncoderAdapter { Luid = devices[i].AdapterLuid, VendorId = devices[i].VendorId };
        }
        return NativeMethods.SetVideoEncoderAdapters(context.Handle, adapters, (uint)count) == NativeResult.Ok;
    }

    internal static async Task<(VideoFacts Facts, uint Reflection)> ProbeVideoRepairAsync(string path, CancellationToken token)
    {
        var attempt = await TryProbeVideoRepairAsync(path, token).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return (attempt.Facts!, attempt.Reflection);
    }

    internal sealed record RepairVideoProbeAttempt(VideoFacts? Facts, uint Reflection, Exception? Failure);

    internal static Task<RepairVideoProbeAttempt> TryProbeVideoRepairAsync(string path, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromResult(new RepairVideoProbeAttempt(null, 0, new OperationCanceledException(token)));
        return Task.Run(() =>
        {
            using var context = NativeContext.Create(token);
            var native = new NativeVideoItemFacts { StructSize = (uint)Marshal.SizeOf<NativeVideoItemFacts>() };
            var result = NativeMethods.ProbeVideoRepair(context.Handle, path, ref native, out uint reflection);
            if (result != NativeResult.Ok) return new RepairVideoProbeAttempt(null, 0, context.CreateFailure(result));
            return new RepairVideoProbeAttempt(MapFromNativeVideoFacts(native), reflection, null);
        }, CancellationToken.None);
    }

    internal sealed record VideoProbeAttempt(NativeResult Result, VideoFacts? Facts, string? Diagnostic)
    {
        internal bool Succeeded => Result == NativeResult.Ok && Facts is not null;
    }

    internal static Task<VideoProbeAttempt> TryProbeVideoAsync(string videoPath, CancellationToken token = default)
    {
        // Expected Native refusals are data. The strict public wrapper below
        // remains available for compatibility callers.
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return new VideoProbeAttempt(NativeResult.Cancelled, null, "Video probe cancelled.");
            using var context = NativeContext.Create(token);
            var native = new NativeVideoItemFacts { StructSize = (uint)Marshal.SizeOf<NativeVideoItemFacts>() };
            NativeResult result = NativeMethods.ProbeVideoRepair(context.Handle, videoPath, ref native, out uint reflection);
            return result == NativeResult.Ok
                ? ProbeDisplayGeometry(context, videoPath, native, reflection)
                : new VideoProbeAttempt(result, null, context.GetLastError());
        }, CancellationToken.None);
    }

    private static unsafe VideoProbeAttempt ProbeDisplayGeometry(NativeContext context, string path,
        NativeVideoItemFacts native, uint reflection)
    {
        uint* edges = stackalloc uint[5];
        NativeResult result = NativeMethods.ProbeVideoDisplayGeometry(context.Handle, path, edges, 5);
        if (result != NativeResult.Ok) return new(result, null, context.GetLastError());
        return new(result, MapFromNativeVideoFacts(native) with
        {
            Reflection = reflection, HasDisplayAperture = edges[0] != 0,
            CropTop = edges[1], CropBottom = edges[2], CropLeft = edges[3], CropRight = edges[4]
        }, null);
    }

    internal static Task<(bool Succeeded, bool NeedsNormalization, string? Diagnostic)> TryCheckVideoNeedsTargetNormalizationAsync(
        string videoPath, bool requireMp4Ftyp, CancellationToken token)
    {
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return (false, false, "Video target compatibility check cancelled.");
            using var context = NativeContext.Create(token);
            NativeResult result = NativeMethods.ProbeVideoTargetNormalization(
                context.Handle, videoPath, requireMp4Ftyp ? 1 : 0, out int needs);
            return result == NativeResult.Ok
                ? (true, needs != 0, (string?)null)
                : (false, false, context.GetLastError());
        }, CancellationToken.None);
    }

    public static Task<VideoFacts> ProbeVideoAsync(
        string videoPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(videoPath))
            throw new FileNotFoundException("Video file not found for probe.", videoPath);

        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            unsafe
            {
                var nativeFacts = new NativeVideoItemFacts
                {
                    StructSize = checked((uint)sizeof(NativeVideoItemFacts))
                };

                NativeResult res = NativeMethods.ProbeVideoRepair(ctx.Handle, videoPath, ref nativeFacts, out uint reflection);
                ctx.ThrowIfFailed(res);

                var geometry = ProbeDisplayGeometry(ctx, videoPath, nativeFacts, reflection);
                ctx.ThrowIfFailed(geometry.Result);
                return geometry.Facts!;
            }
        }, cancellationToken);
    }

    public static Task RemuxVideoAsync(
        string inputVideoPath,
        string outputVideoPath,
        VideoContainer targetContainer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult res = NativeMethods.RemuxVideo(
                ctx.Handle,
                inputVideoPath,
                outputVideoPath,
                (int)targetContainer);

            ctx.ThrowIfFailed(res);
        }, cancellationToken);
    }

    public static async Task<string> TranscodeVideoAsync(
        string inputVideoPath,
        string outputVideoPath,
        VideoContainer targetContainer,
        VideoCodec targetCodec,
        int crf,
        CancellationToken cancellationToken = default)
    {
        NativeVideoTranscodeAttempt attempt = await TranscodeVideoAttemptAsync(
            inputVideoPath, outputVideoPath, targetContainer, targetCodec, crf, cancellationToken).ConfigureAwait(false);
        ThrowIfVideoTranscodeFailed(attempt);
        return attempt.Diagnostics.SelectedEncoder;
    }

    internal static async Task<NativeVideoTranscodeResult> TranscodeVideoWithDiagnosticsAsync(
        string inputVideoPath,
        string outputVideoPath,
        VideoContainer targetContainer,
        VideoCodec targetCodec,
        int crf,
        CancellationToken cancellationToken = default)
    {
        NativeVideoTranscodeAttempt attempt = await TranscodeVideoAttemptAsync(
            inputVideoPath, outputVideoPath, targetContainer, targetCodec, crf, cancellationToken).ConfigureAwait(false);
        ThrowIfVideoTranscodeFailed(attempt);
        return attempt.Diagnostics;
    }

    internal static Task<NativeVideoTranscodeAttempt> TranscodeVideoAttemptAsync(
        string inputVideoPath,
        string outputVideoPath,
        VideoContainer targetContainer,
        VideoCodec targetCodec,
        int crf,
        CancellationToken cancellationToken = default,
        PreservationPolicy preservationPolicy = PreservationPolicy.Strict, bool repairOrientation = false,
        bool keepVideoStabilizationEdges = false, bool requireAllIntra = false, bool preferHardware = false)
    {


        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            bool attemptHardware = ConfigureVideoEncoderAdapters(ctx, preferHardware);
            unsafe
            {
                var native = new NativeVideoBackendDiagnosticsV2
                {
                    Base = new NativeVideoBackendDiagnostics { StructSize = (uint)sizeof(NativeVideoBackendDiagnosticsV2) }
                };
                bool useDisplayAreaPolicy = !repairOrientation && preservationPolicy != PreservationPolicy.Strict &&
                    (targetCodec != VideoCodec.Copy || keepVideoStabilizationEdges);
                uint apiVersion = repairOrientation ? 2u : (requireAllIntra || useDisplayAreaPolicy || attemptHardware) ? 3u : 1u;
                uint reserved = apiVersion == 3u
                    ? ((useDisplayAreaPolicy && keepVideoStabilizationEdges ? 1u : 0u) | (requireAllIntra ? 2u : 0u) | (attemptHardware ? 4u : 0u))
                    : apiVersion == 2u
                        ? (attemptHardware ? 4u : 0u)
                        : 0u;
                var preservationRequest = new NativeVideoPreservationRequestV1
                {
                    StructSize = 16,
                    ApiVersion = apiVersion,
                    Policy = (uint)preservationPolicy,
                    Reserved = reserved
                };
                if (sizeof(NativeVideoPreservationResultV2) != 192)
                    throw new InvalidDataException("Complete video proof ABI layout mismatch.");
                var complete = new NativeVideoPreservationResultV2 { StructSize = 192, ApiVersion = 2 };
                NativeResult res = NativeMethods.TranscodeVideoV4WithAdapter(
                    ctx.Handle,
                    inputVideoPath,
                    outputVideoPath,
                    (int)targetContainer,
                    (int)targetCodec,
                    crf,
                    in preservationRequest, ref native, ref complete);
                var preservation = complete.Metadata;
                var diagnostics = ProjectVideoDiagnostics(
                    (VideoBackend)native.Base.Backend,
                    (VideoHardwareMode)native.Base.HardwareMode,
                    native.Base.HardwareFallbackOccurred != 0,
                    ReadFixedUtf8(native.Base.SelectedEncoder, 64),
                    ReadFixedUtf8(native.Base.FallbackReason, 128));
                ulong selectedAdapter = native.SelectedAdapterLuid;
                if (selectedAdapter != 0 && diagnostics.HardwareMode == VideoHardwareMode.HardwareAccelerated)
                {
                    string adapterName = HardwareService.GetAvailableHardware()
                        .FirstOrDefault(h => h.AdapterLuid == selectedAdapter)?.Name
                        ?? $"GPU {selectedAdapter:X16}";
                    diagnostics = diagnostics with { SelectedEncoder = $"{diagnostics.SelectedEncoder} ({adapterName})" };
                }
                string? lastError = res == NativeResult.Ok ? null : ctx.GetLastError();
                Exception? failureException = null;
                if (res != NativeResult.Ok)
                {
                    // Compatibility wrappers may throw this object later;
                    // the attempt API itself returns the refusal as data.
                    failureException = ctx.CreateFailure(res);
                }

                NativeRegisteredOutputEvidence? outputEvidence = null;
                Exception? outputEvidenceFailure = null;
                if (res == NativeResult.Ok)
                {
                    var evidenceAttempt = TryCaptureRegisteredOutputEvidence(ctx, outputVideoPath, MediaArtifactKind.MotionVideo);
                    outputEvidence = evidenceAttempt.Evidence;
                    outputEvidenceFailure = evidenceAttempt.Failure;
                }

                VideoMetadataPreservationEvidence? metadata = null;
                if (res == NativeResult.Ok &&
                    preservation.StructSize == 96 && preservation.ApiVersion == 1 &&
                    preservation.Policy == (uint)preservationPolicy && preservation.Status == 1 &&
                    preservation.SourceBoxCount > 0 &&
                    preservation.SourceBoxCount == preservation.VerifiedBoxCount &&
                    new ReadOnlySpan<byte>(preservation.SourceSha256, 32).SequenceEqual(
                        new ReadOnlySpan<byte>(preservation.OutputSha256, 32)))
                {
                    metadata = new VideoMetadataPreservationEvidence
                    {
                        Policy = preservationPolicy, SourceBoxCount = preservation.SourceBoxCount,
                        VerifiedBoxCount = preservation.VerifiedBoxCount, OpaqueBoxCount = preservation.OpaqueBoxCount,
                        AudioBoxCount = preservation.AudioBoxCount,
                        SourceSha256 = Convert.ToHexString(new ReadOnlySpan<byte>(preservation.SourceSha256, 32)),
                        OutputSha256 = Convert.ToHexString(new ReadOnlySpan<byte>(preservation.OutputSha256, 32))
                    };
                }
                VideoCompleteRemuxEvidence? proof = null;
                if (res == NativeResult.Ok && complete.StructSize == 192 && complete.ApiVersion == 2 &&
                    complete.ProofKind == 1 && complete.ProofFlags == 1 && targetCodec == VideoCodec.Copy &&
                    metadata is not null && outputEvidence is not null && complete.SourceLength > 0 &&
                    complete.OutputLength == (ulong)outputEvidence.ByteLength &&
                    string.Equals(Convert.ToHexString(new ReadOnlySpan<byte>(complete.OutputFileSha256,32)),
                        outputEvidence.Sha256,StringComparison.OrdinalIgnoreCase))
                    proof = new(complete.SourceLength,complete.OutputLength,
                        Convert.ToHexString(new ReadOnlySpan<byte>(complete.SourceFileSha256,32)),outputEvidence.Sha256);
                return new NativeVideoTranscodeAttempt(
                    res, diagnostics, lastError, failureException, outputEvidence, outputEvidenceFailure, metadata)
                    { CompleteRemuxProof = proof };
            }
        }, CancellationToken.None);
    }

    internal static bool TryDeleteRegisteredOutput(
        string outputPath,
        NativeRegisteredOutputEvidence? expected)
    {
        if (!File.Exists(outputPath)) return true;
        if (expected is null) return false;

        try
        {
            using var handle = WindowsOwnedFilePublisher.OpenOwnedStagedFile(
                outputPath, expected.FileIdentity);
            PublishedOwnedFile current = WindowsOwnedFilePublisher.CaptureOwnedHandleEvidence(
                handle, outputPath, expected.FileIdentity, CancellationToken.None);
            if (!expected.FileIdentity.Matches(current.FileIdentity) ||
                expected.ByteLength != current.ByteLength ||
                !string.Equals(expected.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                handle, expected.FileIdentity, outputPath, out _);
            return proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeStagedOutputFileIdentity
    {
        public uint VolumeSerial;
        public ulong FileIndex;
        public ulong FileSize;
        public uint LinkCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NativeStagedOutputRecord
    {
        public uint StructSize;
        public int ArtifactRole;
        public uint AuxiliaryIndex;
        public NativeStagedOutputFileIdentity Identity;
        public fixed byte FinalPath[1024];
    }

    private readonly record struct StagedOutputReceipt(
        MediaArtifactKind ArtifactRole,
        uint AuxiliaryIndex,
        uint VolumeSerial,
        ulong FileIndex,
        ulong FileSize,
        uint LinkCount,
        string FinalPath);

    private static IReadOnlyList<StagedOutputReceipt> QueryContextStagedOutputs(nint contextHandle)
    {
        var result = new List<StagedOutputReceipt>();
        if (contextHandle == nint.Zero)
        {
            return result;
        }

        unsafe
        {
            nuint count = NativeMethods.CleanGetStagedOutputs(contextHandle, nint.Zero, 0);
            if (count == 0)
            {
                return result;
            }

            var buf = new NativeStagedOutputRecord[count];
            fixed (NativeStagedOutputRecord* p = buf)
            {
                nuint written = NativeMethods.CleanGetStagedOutputs(contextHandle, (nint)p, count);
                for (nuint i = 0; i < written && i < count; i++)
                {
                    NativeStagedOutputRecord* pRec = &p[i];
                    string path = ReadFixedUtf8String(pRec->FinalPath, 1024);
                    result.Add(new StagedOutputReceipt(
                        (MediaArtifactKind)pRec->ArtifactRole,
                        pRec->AuxiliaryIndex,
                        pRec->Identity.VolumeSerial,
                        pRec->Identity.FileIndex,
                        pRec->Identity.FileSize,
                        pRec->Identity.LinkCount,
                        path));
                }
            }
        }

        return result;
    }

    // The editor writes directly through Native. Hand its creating-handle receipts to
    // the workspace, including completed frames from a subsequently cancelled batch.
    private static void RegisterEditorOutputs(NativeContext context)
    {
        foreach (var record in QueryContextStagedOutputs(context.Handle))
        {
            var identity = new WindowsFileIdentity
            {
                VolumeSerialNumber = record.VolumeSerial, FileIndex = record.FileIndex,
                LinkCount = record.LinkCount, FileAttributes = 0
            };
            WorkspaceOwnershipRegistry.RegisterCreatedFile(
                record.FinalPath, identity, checked((long)record.FileSize), null, "Native editor output");
        }
    }

    internal static IReadOnlyDictionary<string, NativeRegisteredOutputEvidence> CaptureSamsungRepairOutputs(
        NativeContext context,string workspace,string? finalPath)
    {
        var allowed=new Dictionary<string,MediaArtifactKind>(StringComparer.OrdinalIgnoreCase);
        foreach(string stem in new[]{"main","autoplay"})
            foreach(string suffix in new[]{"source","video","encoded","verified"})
                allowed.Add(Path.GetFullPath(Path.Combine(workspace,$"{stem}-{suffix}.mp4")),MediaArtifactKind.MotionVideo);
        if(finalPath!=null)allowed.Add(Path.GetFullPath(finalPath),MediaArtifactKind.PrimaryImage);
        var outputs=new Dictionary<string,NativeRegisteredOutputEvidence>(StringComparer.OrdinalIgnoreCase);
        foreach(var record in QueryContextStagedOutputs(context.Handle))
        {
            string path=Path.GetFullPath(record.FinalPath);
            if(!allowed.TryGetValue(path,out var role)||role!=record.ArtifactRole||record.LinkCount!=1||record.FileSize==0||outputs.ContainsKey(path))
                throw new InvalidDataException("Samsung repair returned an unbound or duplicate output receipt.");
            var expected=new WindowsFileIdentity {VolumeSerialNumber=record.VolumeSerial,FileIndex=record.FileIndex,LinkCount=record.LinkCount,FileAttributes=0};
            using var handle=WindowsOwnedFilePublisher.OpenOwnedStagedFile(path,expected);
            var evidence=WindowsOwnedFilePublisher.CaptureOwnedHandleEvidence(handle,path,expected,CancellationToken.None);
            if((ulong)evidence.ByteLength!=record.FileSize)throw new InvalidDataException("Samsung repair staging size changed.");
            var result=new NativeRegisteredOutputEvidence(evidence.FileIdentity,evidence.ByteLength,evidence.Sha256);
            WorkspaceOwnershipRegistry.RegisterCreatedFile(path,result.FileIdentity,result.ByteLength,result.Sha256,role.ToString());
            outputs.Add(path,result);
        }
        return outputs;
    }

    internal static IReadOnlyDictionary<string, NativeRegisteredOutputEvidence> CaptureHuaweiRepairOutputs(
        NativeContext context,string workspace,string? finalPath)
    {
        var allowed=new Dictionary<string,MediaArtifactKind>(StringComparer.OrdinalIgnoreCase);
        foreach(string stem in new[]{"huawei"})
            foreach(string suffix in new[]{"source","video","encoded","verified"})
                allowed.Add(Path.GetFullPath(Path.Combine(workspace,$"{stem}-{suffix}.mp4")),MediaArtifactKind.MotionVideo);
        if(finalPath!=null)allowed.Add(Path.GetFullPath(finalPath),MediaArtifactKind.PrimaryImage);
        var outputs=new Dictionary<string,NativeRegisteredOutputEvidence>(StringComparer.OrdinalIgnoreCase);
        foreach(var record in QueryContextStagedOutputs(context.Handle))
        {
            string path=Path.GetFullPath(record.FinalPath);
            if(!allowed.TryGetValue(path,out var role)||role!=record.ArtifactRole||record.LinkCount!=1||record.FileSize==0||outputs.ContainsKey(path))
                throw new InvalidDataException("Huawei repair returned an unbound or duplicate output receipt.");
            var expected=new WindowsFileIdentity {VolumeSerialNumber=record.VolumeSerial,FileIndex=record.FileIndex,LinkCount=record.LinkCount,FileAttributes=0};
            using var handle=WindowsOwnedFilePublisher.OpenOwnedStagedFile(path,expected);
            var evidence=WindowsOwnedFilePublisher.CaptureOwnedHandleEvidence(handle,path,expected,CancellationToken.None);
            if((ulong)evidence.ByteLength!=record.FileSize)throw new InvalidDataException("Huawei repair staging size changed.");
            var result=new NativeRegisteredOutputEvidence(evidence.FileIdentity,evidence.ByteLength,evidence.Sha256);
            WorkspaceOwnershipRegistry.RegisterCreatedFile(path,result.FileIdentity,result.ByteLength,result.Sha256,role.ToString());
            outputs.Add(path,result);
        }
        return outputs;
    }

    internal sealed record RegisteredOutputAttempt(NativeRegisteredOutputEvidence? Evidence, Exception? Failure);

    internal static NativeRegisteredOutputEvidence CaptureRegisteredOutputEvidence(
        NativeContext context, string outputPath, MediaArtifactKind expectedRole)
    {
        var attempt = TryCaptureRegisteredOutputEvidence(context, outputPath, expectedRole);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Evidence!;
    }

    internal static RegisteredOutputAttempt TryCaptureRegisteredOutputEvidence(
        NativeContext context,
        string outputPath,
        MediaArtifactKind expectedRole)
    {
        string fullOutputPath = Path.GetFullPath(outputPath);
        IReadOnlyList<StagedOutputReceipt> records = QueryContextStagedOutputs(context.Handle);
        if (records.Count != 1)
        {
            return new(null, new InvalidDataException(
                $"Native conversion registered {records.Count} staged outputs; expected exactly one output for {expectedRole}."));
        }

        StagedOutputReceipt record = records[0];
        if (record.ArtifactRole != expectedRole || record.LinkCount != 1 || record.FileSize == 0 ||
            string.IsNullOrWhiteSpace(record.FinalPath) ||
            !string.Equals(Path.GetFullPath(record.FinalPath), fullOutputPath, StringComparison.OrdinalIgnoreCase))
        {
            return new(null, new InvalidDataException(
                "Native conversion staged-output role, path, or creating-handle identity did not match the requested output."));
        }

        var expectedIdentity = new WindowsFileIdentity
        {
            VolumeSerialNumber = record.VolumeSerial,
            FileIndex = record.FileIndex,
            LinkCount = record.LinkCount,
            FileAttributes = 0
        };
        // Match the exact commit access/share contract without exception-based IO.
        using var owned = SourceReadAttempt.Open(record.FinalPath, 5, 0x80010080);
        if (!owned.Succeeded) return new(null, new IOException($"Cannot retain Native staged output (system error {owned.Error})."));
        if (!WindowsFileIdentity.TryCapture(owned.Handle, out var actual, out int error) ||
            actual!.IsReparsePoint || (actual.FileAttributes & 16) != 0 ||
            expectedIdentity.VolumeSerialNumber != actual.VolumeSerialNumber ||
            expectedIdentity.FileIndex != actual.FileIndex || actual.LinkCount != 1)
            return new(null, new InvalidDataException($"Native staged output no longer identifies its creating object (system error {error})."));
        if (!owned.TryGetLength(out long length, out error) || length <= 0 || (ulong)length != record.FileSize)
            return new(null, new InvalidDataException($"Native registered output length differs from its receipt (system error {error})."));
        var hash = MediaFileHashAttempt.ComputeHeld(owned.Handle, length, CancellationToken.None);
        if (hash.Failure is { } hashFailure) return new(null, hashFailure);
        if (!owned.TryGetLength(out long finalLength, out error) || finalLength != length ||
            !WindowsFileIdentity.TryCapture(owned.Handle, out var finalIdentity, out error) || !actual.Matches(finalIdentity!))
            return new(null, new InvalidDataException("Native registered output changed while collecting evidence."));
        var outputEvidence = new NativeRegisteredOutputEvidence(
            actual, length, hash.Sha256!);
        _ = WorkspaceOwnershipRegistry.RegisterCreatedFile(
            record.FinalPath,
            outputEvidence.FileIdentity,
            outputEvidence.ByteLength,
            outputEvidence.Sha256,
            expectedRole.ToString());
        return new(outputEvidence, null);
    }

    private static void ThrowIfVideoTranscodeFailed(NativeVideoTranscodeAttempt attempt)
    {
        if (attempt.ResultCode == NativeResult.Ok) return;
        if (attempt.FailureException is { } exception)
        {
            ExceptionDispatchInfo.Capture(exception).Throw();
        }
        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(attempt.LastError)
                ? $"Native media operation failed with result: {attempt.ResultCode}"
                : $"Native media operation failed ({attempt.ResultCode}): {attempt.LastError}");
    }

    private static unsafe string ReadFixedUtf8(byte* bytes, int capacity)
    {
        int length = 0;
        while (length < capacity && bytes[length] != 0) length++;
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(bytes, length);
    }

    internal static NativeVideoTranscodeResult ProjectVideoDiagnostics(
        VideoBackend backend,
        VideoHardwareMode hardwareMode,
        bool fallbackOccurred,
        string identity,
        string fallbackReason)
    {
        string backendVersion = string.Empty;
        string inputProfile = "Unknown";
        string outputProfile = "Unknown";
        string selectedEncoder = identity;
        bool minimalLibavSelected = false;
        bool outputCandidateObserved = false;
        bool identityValid = false;
        bool inputRequiresHighPrecision = false;

        string[] fields = identity.Split('|');
        if (fields.Length == 3 && fields[0] == "p1")
        {
            identityValid = TryReadProfile(fields[1], 'i', out inputProfile, out inputRequiresHighPrecision) &
                TryReadProfile(fields[2], 'o', out outputProfile);
            selectedEncoder = string.Empty;
        }
        else if (fields.Length == 3 && fields[0] == "r1")
        {
            identityValid = TryReadProfile(fields[1], 'i', out inputProfile, out inputRequiresHighPrecision) &
                TryReadProfile(fields[2], 'o', out outputProfile);
            selectedEncoder = "ProjectIsoBmffStreamRemux";
        }
        else if (fields.Length == 4 && fields[0] == "m1")
        {
            identityValid = TryReadProfile(fields[1], 'i', out inputProfile, out inputRequiresHighPrecision) &
                TryReadProfile(fields[2], 'o', out outputProfile);
            selectedEncoder = fields[3] switch
            {
                "h264" => "WindowsMediaFoundationSoftwareH264",
                "hevc" => "WindowsMediaFoundationSoftwareHEVC",
                _ => identity
            };
            identityValid &= selectedEncoder != identity;
        }
        else if (fields.Length == 5 &&
            (fields[0] == "s1s" || fields[0] == "s1c" || fields[0] == "s1v"))
        {
            minimalLibavSelected = true;
            outputCandidateObserved = fields[0] is "s1c" or "s1v";
            identityValid = TryReadProfile(fields[3], 'i', out inputProfile, out inputRequiresHighPrecision) &
                TryReadProfile(fields[4], 'o', out outputProfile);
            backendVersion = fields[1] switch
            {
                "np" => "not-packaged",
                "?" => "Unknown",
                var version => version
            };
            selectedEncoder = fallbackOccurred
                ? fields[2] is "na" or "?"
                    ? "minimal-libav/selected-encoder-unknown"
                    : $"minimal-libav/{fields[2]}"
                : fields[2] is "na" or "?"
                ? "minimal-libav/P7-R4-HEVC-v2"
                : $"minimal-libav/P7-R4-HEVC-v2/{fields[2]}";
        }

        uint droppedAuxVideo = 0;
        uint droppedMebx = 0;
        uint droppedOther = 0;
        bool audioTranscodedToAac = false;
        bool streamCopied = false;
        int compatIdx = fallbackReason.IndexOf("compat:", StringComparison.OrdinalIgnoreCase);
        if (compatIdx >= 0)
        {
            string body = fallbackReason[(compatIdx + 7)..];
            var pairs = body.Split(';');
            foreach (var pair in pairs)
            {
                var kv = pair.Split('=');
                if (kv.Length == 2)
                {
                    switch (kv[0])
                    {
                        case "aux_vid": uint.TryParse(kv[1], out droppedAuxVideo); break;
                        case "mebx": uint.TryParse(kv[1], out droppedMebx); break;
                        case "other": uint.TryParse(kv[1], out droppedOther); break;
                        case "pcm_aac": audioTranscodedToAac = kv[1] == "1"; break;
                        case "copied": streamCopied = kv[1] == "1"; break;
                    }
                }
            }
        }

        return new NativeVideoTranscodeResult(
            backend,
            hardwareMode,
            fallbackOccurred,
            selectedEncoder,
            fallbackReason,
            backendVersion,
            inputProfile,
            outputProfile,
            minimalLibavSelected,
            outputCandidateObserved,
            identityValid,
            inputRequiresHighPrecision,
            droppedAuxVideo,
            droppedMebx,
            droppedOther,
            audioTranscodedToAac,
            streamCopied,
            identityValid && minimalLibavSelected && fields[0] == "s1v" &&
                fields[3] is "iH10.10.9.18.9.L" or "iH10.10.9.18.9.F" or "iA10.10.9.18.9.L" or "iA10.10.9.18.9.F"
                    or "iH10.10.9.16.9.L" or "iH10.10.9.16.9.F" or "iA10.10.9.16.9.L" or "iA10.10.9.16.9.F" &&
                fields[4] == "oA8.8.1.1.1.L");
    }

    private static bool TryReadProfile(string field, char prefix, out string profile)
        => TryReadProfile(field, prefix, out profile, out _);

    private static bool TryReadProfile(string field, char prefix, out string profile, out bool requiresHighPrecision)
    {
        requiresHighPrecision = false;
        profile = "Unknown";
        if (field.Length < 2 || field[0] != prefix) return false;
        string token = field[1..];
        if (token == "?") return true;

        char codec = token[0];
        string[] values = token[1..].Split('.');
        if (values.Length != 6 || codec is not 'A' and not 'H' ||
            !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out int lumaDepth) ||
            !int.TryParse(values[1], NumberStyles.None, CultureInfo.InvariantCulture, out int chromaDepth) ||
            !int.TryParse(values[2], NumberStyles.None, CultureInfo.InvariantCulture, out int primaries) ||
            !int.TryParse(values[3], NumberStyles.None, CultureInfo.InvariantCulture, out int transfer) ||
            !int.TryParse(values[4], NumberStyles.None, CultureInfo.InvariantCulture, out int matrix) ||
            values[5] is not "F" and not "L" and not "?")
        {
            return false;
        }

        string codecName = codec == 'H' ? "HEVC" : "H.264";
        requiresHighPrecision = lumaDepth > 8 || chromaDepth > 8 || transfer is >= 14 and <= 18;
        string range = values[5] switch { "F" => "full", "L" => "limited", _ => "unknown" };
        profile = $"{codecName};lumaDepth={lumaDepth};chromaDepth={chromaDepth};CICP={primaries}/{transfer}/{matrix};range={range}";
        return true;
    }

    internal sealed record NativeVideoTranscodeResult(
        VideoBackend Backend,
        VideoHardwareMode HardwareMode,
        bool HardwareFallbackOccurred,
        string SelectedEncoder,
        string HardwareFallbackReason,
        string BackendVersion,
        string InputProfile,
        string OutputProfile,
        bool MinimalLibavSelected,
        bool OutputCandidateObserved,
        bool IdentityValid,
        bool InputRequiresHighPrecision = false,
        uint DroppedAuxVideo = 0,
        uint DroppedMebx = 0,
        uint DroppedOther = 0,
        bool AudioTranscodedToAac = false,
        bool StreamCopied = false,
        bool HdrDegradedToSdr = false);

    internal sealed record NativeRegisteredOutputEvidence(
        WindowsFileIdentity FileIdentity,
        long ByteLength,
        string Sha256);

    internal sealed record NativeExtractionOutputBinding(
        MediaArtifactKind ArtifactRole,
        uint AuxiliaryIndex,
        string Path);

    internal sealed record NativeExtractionOutputEvidence(
        MediaArtifactKind ArtifactRole,
        uint AuxiliaryIndex,
        string FinalPath,
        WindowsFileIdentity FileIdentity,
        long ByteLength,
        string Sha256);

    internal sealed record NativeImageConversionAttempt(
        bool Reencoded,
        NativeRegisteredOutputEvidence? OutputEvidence,
        Exception? OutputEvidenceFailure)
    {
        internal NativeResult ResultCode { get; init; } = NativeResult.Ok;
        internal string? Diagnostic { get; init; }
    }

    internal sealed record NativeVideoTranscodeAttempt(
        NativeResult ResultCode,
        NativeVideoTranscodeResult Diagnostics,
        string? LastError,
        Exception? FailureException,
        NativeRegisteredOutputEvidence? OutputEvidence,
        Exception? OutputEvidenceFailure,
        VideoMetadataPreservationEvidence? MetadataPreservation)
    {
        public VideoCompleteRemuxEvidence? CompleteRemuxProof { get; init; }
        public bool Succeeded => ResultCode == NativeResult.Ok;
    }

    public sealed record ExtractedVideoFrameInfo(
        uint Width,
        uint Height,
        long SelectedPtsUs,
        int SelectedFrameIndex,
        uint TotalFrames,
        ulong DurationUs,
        bool MetadataCopied);

    internal sealed record ExtractVideoFrameAttempt(
        NativeResult Result,
        ExtractedVideoFrameInfo? Info,
        string? Diagnostic,
        Exception? Failure)
    {
        internal bool Succeeded => Result == NativeResult.Ok && Info is not null;
    }

    public sealed record TimelineFrameMetadata(int FrameIndex, long PtsUs, string FilePath);

    internal sealed record ExtractTimelineFramesAttempt(
        NativeResult Result,
        IReadOnlyList<TimelineFrameMetadata> Frames,
        string? Diagnostic,
        Exception? Failure)
    {
        internal bool Succeeded => Result == NativeResult.Ok;
    }

    internal static Task<ExtractVideoFrameAttempt> TryExtractVideoFrameAsync(
        string inputVideoPath,
        string outputImagePath,
        ImageContainer targetContainer,
        long targetPtsUs,
        int targetFrameIndex = -1,
        string? metadataSourceImagePath = null,
        uint maxDimension = 0,
        int quality = 95,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(inputVideoPath))
            throw new ArgumentException("Input video path is required.", nameof(inputVideoPath));
        if (string.IsNullOrWhiteSpace(outputImagePath))
            throw new ArgumentException("Output image path is required.", nameof(outputImagePath));
        if (token.IsCancellationRequested)
            return Task.FromResult(new ExtractVideoFrameAttempt(
                NativeResult.Cancelled, null, "Video frame extraction cancelled.", new OperationCanceledException(token)));

        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return new ExtractVideoFrameAttempt(
                    NativeResult.Cancelled, null, "Video frame extraction cancelled.", new OperationCanceledException(token));

            using var context = NativeContext.Create(token);
            unsafe
            {
                if (sizeof(NativeExtractVideoFrameRequestV1) != 40 || sizeof(NativeExtractedFrameInfoV1) != 48)
                    throw new InvalidDataException("ExtractVideoFrame ABI layout mismatch.");

                var request = new NativeExtractVideoFrameRequestV1
                {
                    StructSize = 40,
                    ApiVersion = 1,
                    TargetContainer = (int)targetContainer,
                    Quality = quality,
                    TargetPtsUs = targetPtsUs,
                    TargetFrameIndex = targetFrameIndex,
                    MaxDimension = maxDimension,
                    Reserved = 0,
                    Reserved2 = 0
                };
                var info = new NativeExtractedFrameInfoV1
                {
                    StructSize = 48,
                    ApiVersion = 1
                };
                NativeResult res = NativeMethods.ExtractVideoFrameV1(
                    context.Handle,
                    inputVideoPath,
                    outputImagePath,
                    metadataSourceImagePath,
                    in request,
                    ref info);
                RegisterEditorOutputs(context);
                if (res != NativeResult.Ok)
                    return new ExtractVideoFrameAttempt(res, null, context.GetLastError(), context.CreateFailure(res));

                return new ExtractVideoFrameAttempt(
                    res,
                    new ExtractedVideoFrameInfo(
                        info.Width,
                        info.Height,
                        info.SelectedPtsUs,
                        info.SelectedFrameIndex,
                        info.TotalFrames,
                        info.DurationUs,
                        info.MetadataCopied != 0),
                    null,
                    null);
            }
        }, CancellationToken.None);
    }

    internal static Task<ExtractTimelineFramesAttempt> TryExtractVideoTimelineFramesAsync(
        string inputVideoPath,
        string outputDirectory,
        uint maxDimension = 1280,
        uint maxFrames = 300,
        int quality = 85,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(inputVideoPath))
            throw new ArgumentException("Input video path is required.", nameof(inputVideoPath));
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        if (token.IsCancellationRequested)
            return Task.FromResult(new ExtractTimelineFramesAttempt(
                NativeResult.Cancelled, Array.Empty<TimelineFrameMetadata>(), "Timeline extraction cancelled.", new OperationCanceledException(token)));

        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return new ExtractTimelineFramesAttempt(
                    NativeResult.Cancelled, Array.Empty<TimelineFrameMetadata>(), "Timeline extraction cancelled.", new OperationCanceledException(token));

            using var context = NativeContext.Create(token);
            unsafe
            {
                if (sizeof(NativeTimelineFrameEntryV1) != 16)
                    throw new InvalidDataException("TimelineFrameEntry ABI layout mismatch.");

                uint capacity = Math.Max(1u, maxFrames);
                var buffer = new NativeTimelineFrameEntryV1[capacity];
                NativeResult res;
                uint count = 0;
                fixed (NativeTimelineFrameEntryV1* ptr = buffer)
                {
                    res = NativeMethods.ExtractVideoTimelineFramesV1(
                        context.Handle,
                        inputVideoPath,
                        outputDirectory,
                        maxDimension,
                        capacity,
                        quality,
                        ptr,
                        capacity,
                        out count);
                }

                RegisterEditorOutputs(context);
                if (res != NativeResult.Ok)
                    return new ExtractTimelineFramesAttempt(
                        res, Array.Empty<TimelineFrameMetadata>(), context.GetLastError(), context.CreateFailure(res));

                int actualCount = checked((int)Math.Min(count, capacity));
                var frames = new List<TimelineFrameMetadata>(actualCount);
                for (int i = 0; i < actualCount; i++)
                {
                    var entry = buffer[i];
                    string framePath = Path.Combine(outputDirectory, $"frame_{i + 1:D6}.jpg");
                    frames.Add(new TimelineFrameMetadata(checked((int)entry.FrameIndex), entry.PtsUs, framePath));
                }

                return new ExtractTimelineFramesAttempt(res, frames, null, null);
            }
        }, CancellationToken.None);
    }

    public static Task<float[]> TryExtractAudioWaveformAsync(
        string videoPath,
        int bucketCount = 72,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath) || token.IsCancellationRequested)
            return Task.FromResult(Array.Empty<float>());

        uint safeBuckets = (uint)Math.Clamp(bucketCount, 1, 512);
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return Array.Empty<float>();

            try
            {
                using var context = NativeContext.Create(token);
                var peaks = new float[safeBuckets];
                uint outCount = 0;
                NativeResult res;
                unsafe
                {
                    fixed (float* ptr = peaks)
                    {
                        res = NativeMethods.ExtractAudioWaveformV1(
                            context.Handle,
                            videoPath,
                            safeBuckets,
                            ptr,
                            safeBuckets,
                            out outCount);
                    }
                }

                if (res != NativeResult.Ok || outCount == 0)
                    return Array.Empty<float>();

                int actualCount = checked((int)Math.Min(outCount, safeBuckets));
                if (actualCount == peaks.Length)
                    return peaks;

                var trimmed = new float[actualCount];
                Array.Copy(peaks, trimmed, actualCount);
                return trimmed;
            }
            catch
            {
                return Array.Empty<float>();
            }
        }, CancellationToken.None);
    }

    internal sealed record EditVideoOptions
    {
        public VideoContainer TargetContainer { get; init; } = VideoContainer.Mp4;
        public VideoCodec TargetCodec { get; init; } = VideoCodec.Unknown;
        public int Crf { get; init; } = 18;
        public int RotationDegrees { get; init; }
        public bool FlipHorizontal { get; init; }
        public bool RemoveAudio { get; init; }
        public int VolumePercent { get; init; } = 100;
        public bool PreferHardware { get; init; } = true;
        public long TrimStartUs { get; init; }
        public long TrimEndUs { get; init; }
        /// <summary>0 = ContainLetterbox (default, uses V1 56B ABI), 1 = CoverCrop (marshals V2 64B ABI).</summary>
        public uint FitMode { get; init; }
    }

    internal sealed record EditVideoResult(
        uint Width,
        uint Height,
        bool HasAudio,
        bool UsedHardware,
        ulong VideoFrames,
        ulong DurationUs,
        string EncoderName);

    internal sealed record EditVideoAttempt(
        NativeResult Result,
        EditVideoResult? Output,
        string? Diagnostic,
        Exception? Failure)
    {
        public bool Succeeded => Result == NativeResult.Ok && Output is not null;
    }

    internal static Task<EditVideoAttempt> TryEditVideoAsync(
        string inputVideoPath,
        string outputVideoPath,
        EditVideoOptions options,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(inputVideoPath))
            throw new ArgumentException("Input video path cannot be empty.", nameof(inputVideoPath));
        if (string.IsNullOrWhiteSpace(outputVideoPath))
            throw new ArgumentException("Output video path cannot be empty.", nameof(outputVideoPath));
        ArgumentNullException.ThrowIfNull(options);

        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return new EditVideoAttempt(
                    NativeResult.Cancelled, null, "Video edit cancelled.", new OperationCanceledException(token));

            using var context = NativeContext.Create(token);
            unsafe
            {
                if (sizeof(NativeEditVideoRequestV1) != 56 ||
                    sizeof(NativeEditVideoRequestV2) != 64 ||
                    sizeof(NativeEditVideoResultV1) != 104)
                    throw new InvalidDataException("EditVideo ABI struct layout mismatch.");

                int normalizedRotation = ((options.RotationDegrees % 360) + 360) % 360;
                var req = new NativeEditVideoRequestV1
                {
                    StructSize = (uint)sizeof(NativeEditVideoRequestV1),
                    ApiVersion = 1,
                    TargetContainer = (int)options.TargetContainer,
                    TargetCodec = (int)(options.TargetCodec == VideoCodec.Copy ? VideoCodec.Unknown : options.TargetCodec),
                    Crf = options.Crf,
                    RotationDegrees = normalizedRotation,
                    FlipHorizontal = options.FlipHorizontal ? 1u : 0u,
                    RemoveAudio = options.RemoveAudio ? 1u : 0u,
                    VolumePercent = (uint)Math.Clamp(options.VolumePercent, 0, 200),
                    PreferHardware = ConfigureVideoEncoderAdapters(context, options.PreferHardware) ? 1u : 0u,
                    TrimStartUs = Math.Max(0L, options.TrimStartUs),
                    TrimEndUs = Math.Max(0L, options.TrimEndUs)
                };
                var nativeResult = new NativeEditVideoResultV1
                {
                    StructSize = (uint)sizeof(NativeEditVideoResultV1),
                    ApiVersion = 1
                };

                NativeResult res;
                if (options.FitMode != 0u)
                {
                    var reqV2 = new NativeEditVideoRequestV2
                    {
                        Base = req,
                        FitMode = options.FitMode,
                        Reserved = 0u
                    };
                    reqV2.Base.StructSize = (uint)sizeof(NativeEditVideoRequestV2);
                    res = NativeMethods.EditVideoV2(
                        context.Handle,
                        inputVideoPath,
                        outputVideoPath,
                        ref reqV2,
                        ref nativeResult);
                }
                else
                {
                    res = NativeMethods.EditVideoV1(
                        context.Handle,
                        inputVideoPath,
                        outputVideoPath,
                        ref req,
                        ref nativeResult);
                }

                RegisterEditorOutputs(context);
                if (res != NativeResult.Ok)
                    return new EditVideoAttempt(
                        res, null, context.GetLastError(), context.CreateFailure(res));

                var output = new EditVideoResult(
                    nativeResult.Width,
                    nativeResult.Height,
                    nativeResult.HasAudio != 0,
                    nativeResult.UsedHardware != 0,
                    nativeResult.VideoFrames,
                    nativeResult.DurationUs,
                    nativeResult.GetEncoderName());
                return new EditVideoAttempt(res, output, null, null);
            }
        }, CancellationToken.None);
    }

    internal sealed record EditImageOptions
    {
        public int RotationDegrees { get; init; }
        public bool FlipHorizontal { get; init; }
        public bool StripGps { get; init; }
        public bool StripCameraModel { get; init; }
        public int Quality { get; init; } = 95;
        public string? CaptureDateTimeExif { get; init; }
    }

    internal sealed record EditImageAttempt(
        NativeResult Result,
        string? Diagnostic,
        Exception? Failure)
    {
        public bool Succeeded => Result == NativeResult.Ok;
    }

    internal static Task<EditImageAttempt> TryEditImageAsync(
        string inputImagePath,
        string outputImagePath,
        EditImageOptions options,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(inputImagePath))
            throw new ArgumentException("Input image path cannot be empty.", nameof(inputImagePath));
        if (string.IsNullOrWhiteSpace(outputImagePath))
            throw new ArgumentException("Output image path cannot be empty.", nameof(outputImagePath));
        ArgumentNullException.ThrowIfNull(options);

        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return new EditImageAttempt(
                    NativeResult.Cancelled, "Image edit cancelled.", new OperationCanceledException(token));

            using var context = NativeContext.Create(token);
            unsafe
            {
                if (sizeof(NativeEditImageRequestV1) != 56)
                    throw new InvalidDataException("EditImage ABI struct layout mismatch.");

                int normalizedRotation = ((options.RotationDegrees % 360) + 360) % 360;
                var req = new NativeEditImageRequestV1
                {
                    StructSize = (uint)sizeof(NativeEditImageRequestV1),
                    ApiVersion = 1,
                    RotationDegrees = normalizedRotation,
                    FlipHorizontal = options.FlipHorizontal ? 1u : 0u,
                    StripGps = options.StripGps ? 1u : 0u,
                    StripCameraModel = options.StripCameraModel ? 1u : 0u,
                    Quality = Math.Clamp(options.Quality, 1, 100),
                    Reserved = 0
                };

                if (!string.IsNullOrWhiteSpace(options.CaptureDateTimeExif))
                {
                    byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(options.CaptureDateTimeExif.Trim());
                    int copyLen = Math.Min(utf8.Length, 23);
                    for (int i = 0; i < copyLen; i++)
                        req.CaptureDateTimeExif[i] = utf8[i];
                    req.CaptureDateTimeExif[copyLen] = 0;
                }

                NativeResult res = NativeMethods.EditImageV1(
                    context.Handle,
                    inputImagePath,
                    outputImagePath,
                    ref req);

                RegisterEditorOutputs(context);
                if (res != NativeResult.Ok)
                    return new EditImageAttempt(res, context.GetLastError(), context.CreateFailure(res));

                return new EditImageAttempt(res, null, null);
            }
        }, CancellationToken.None);
    }

    internal enum EditVideoFrameOpKind : uint
    {
        Delete = 1,
        ReplaceImage = 2,
        InsertImage = 3,
        FreezeCopy = 4,
        MuteAudioRange = 5,
        TimelineVideoSegment = 6,
        TimelineFreezeClip = 7,
        TimelineImageClip = 8,
        TimelineAudioSegment = 9,
        TimelineExternalVideoClip = 10
    }

    internal sealed record EditVideoFrameOp(
        EditVideoFrameOpKind Kind,
        int FrameIndex,
        long DurationUs = 0,
        string? ImagePath = null,
        long StartUs = 0,
        int VolumePercent = 100,
        bool IsSilenceOrMuted = false);

    internal static Task<EditVideoAttempt> TryEditVideoFramesAsync(
        string inputVideoPath,
        string outputVideoPath,
        EditVideoOptions options,
        IReadOnlyList<EditVideoFrameOp> frameOps,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(inputVideoPath))
            throw new ArgumentException("Input video path cannot be empty.", nameof(inputVideoPath));
        if (string.IsNullOrWhiteSpace(outputVideoPath))
            throw new ArgumentException("Output video path cannot be empty.", nameof(outputVideoPath));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(frameOps);

        if (frameOps.Count == 0)
            return TryEditVideoAsync(inputVideoPath, outputVideoPath, options, token);

        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return new EditVideoAttempt(
                    NativeResult.Cancelled, null, "Frame-level video edit cancelled.", new OperationCanceledException(token));

            using var context = NativeContext.Create(token);
            var allocatedStrings = new List<nint>(frameOps.Count);
            try
            {
                unsafe
                {
                    if (sizeof(NativeEditVideoRequestV1) != 56 ||
                        sizeof(NativeEditVideoRequestV2) != 64 ||
                        sizeof(NativeEditVideoResultV1) != 104 ||
                        sizeof(NativeEditVideoFrameOpV1) != 32)
                    {
                        throw new InvalidDataException("EditVideoFrames ABI struct layout mismatch.");
                    }

                    var nativeOps = new NativeEditVideoFrameOpV1[frameOps.Count];
                    for (int i = 0; i < frameOps.Count; i++)
                    {
                        EditVideoFrameOp op = frameOps[i];
                        nint pathPtr = nint.Zero;
                        if (!string.IsNullOrWhiteSpace(op.ImagePath))
                        {
                            pathPtr = Marshal.StringToCoTaskMemUTF8(op.ImagePath);
                            allocatedStrings.Add(pathPtr);
                        }

                        int rawFrameIdx = op.FrameIndex;
                        uint rawReserved = 0u;
                        if (op.Kind is EditVideoFrameOpKind.MuteAudioRange or EditVideoFrameOpKind.TimelineVideoSegment or EditVideoFrameOpKind.TimelineExternalVideoClip)
                        {
                            ulong packedStart = (ulong)Math.Max(0L, op.StartUs);
                            rawFrameIdx = unchecked((int)(uint)(packedStart & 0xFFFF_FFFFUL));
                            rawReserved = (uint)(packedStart >> 32);
                        }
                        else if (op.Kind == EditVideoFrameOpKind.TimelineAudioSegment)
                        {
                            ulong packedStart = (ulong)Math.Max(0L, op.StartUs);
                            rawFrameIdx = unchecked((int)(uint)(packedStart & 0xFFFF_FFFFUL));
                            uint startHi16 = (uint)((packedStart >> 32) & 0xFFFFUL);
                            uint vol8 = (uint)Math.Clamp(op.VolumePercent, 0, 200);
                            uint flags8 = op.IsSilenceOrMuted ? 1u : 0u;
                            rawReserved = startHi16 | (vol8 << 16) | (flags8 << 24);
                        }

                        nativeOps[i] = new NativeEditVideoFrameOpV1
                        {
                            StructSize = (uint)sizeof(NativeEditVideoFrameOpV1),
                            Kind = (uint)op.Kind,
                            FrameIndex = rawFrameIdx,
                            Reserved = rawReserved,
                            DurationUs = op.DurationUs,
                            ImagePathUtf8 = pathPtr
                        };
                    }

                    int normalizedRotation = ((options.RotationDegrees % 360) + 360) % 360;
                    var req = new NativeEditVideoRequestV1
                    {
                        StructSize = (uint)sizeof(NativeEditVideoRequestV1),
                        ApiVersion = 1,
                        TargetContainer = (int)options.TargetContainer,
                        TargetCodec = (int)(options.TargetCodec == VideoCodec.Copy ? VideoCodec.Unknown : options.TargetCodec),
                        Crf = options.Crf,
                        RotationDegrees = normalizedRotation,
                        FlipHorizontal = options.FlipHorizontal ? 1u : 0u,
                        RemoveAudio = options.RemoveAudio ? 1u : 0u,
                        VolumePercent = (uint)Math.Clamp(options.VolumePercent, 0, 200),
                        PreferHardware = ConfigureVideoEncoderAdapters(context, options.PreferHardware) ? 1u : 0u,
                        TrimStartUs = Math.Max(0L, options.TrimStartUs),
                        TrimEndUs = Math.Max(0L, options.TrimEndUs)
                    };
                    var nativeResult = new NativeEditVideoResultV1
                    {
                        StructSize = (uint)sizeof(NativeEditVideoResultV1),
                        ApiVersion = 1
                    };

                    NativeResult res;
                    fixed (NativeEditVideoFrameOpV1* opsPtr = nativeOps)
                    {
                        if (options.FitMode != 0u)
                        {
                            var reqV2 = new NativeEditVideoRequestV2
                            {
                                Base = req,
                                FitMode = options.FitMode,
                                Reserved = 0u
                            };
                            reqV2.Base.StructSize = (uint)sizeof(NativeEditVideoRequestV2);
                            res = NativeMethods.EditVideoFramesV2(
                                context.Handle,
                                inputVideoPath,
                                outputVideoPath,
                                ref reqV2,
                                opsPtr,
                                (uint)nativeOps.Length,
                                ref nativeResult);
                        }
                        else
                        {
                            res = NativeMethods.EditVideoFramesV1(
                                context.Handle,
                                inputVideoPath,
                                outputVideoPath,
                                ref req,
                                opsPtr,
                                (uint)nativeOps.Length,
                                ref nativeResult);
                        }
                    }

                    RegisterEditorOutputs(context);
                    if (res != NativeResult.Ok)
                        return new EditVideoAttempt(
                            res, null, context.GetLastError(), context.CreateFailure(res));

                    var output = new EditVideoResult(
                        nativeResult.Width,
                        nativeResult.Height,
                        nativeResult.HasAudio != 0,
                        nativeResult.UsedHardware != 0,
                        nativeResult.VideoFrames,
                        nativeResult.DurationUs,
                        nativeResult.GetEncoderName());
                    return new EditVideoAttempt(res, output, null, null);
                }
            }
            finally
            {
                foreach (nint ptr in allocatedStrings)
                {
                    if (ptr != nint.Zero)
                        Marshal.FreeCoTaskMem(ptr);
                }
            }
        }, CancellationToken.None);
    }

    internal sealed record EncodeImageSequenceOptions(
        VideoContainer TargetContainer,
        VideoCodec TargetCodec = VideoCodec.H264,
        int Crf = 20,
        uint OutputWidth = 0,
        uint OutputHeight = 0,
        uint FitMode = 0,
        int RotationDegrees = 0,
        bool FlipHorizontal = false,
        bool PreferHardware = false);

    internal sealed record ImageSequenceFrameItem(
        string ImagePath,
        long DurationUs);

    internal static Task<EditVideoAttempt> TryEncodeImageSequenceAsync(
        string outputVideoPath,
        EncodeImageSequenceOptions options,
        IReadOnlyList<ImageSequenceFrameItem> items,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(outputVideoPath))
            throw new ArgumentException("Output video path cannot be empty.", nameof(outputVideoPath));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
            throw new ArgumentException("Image sequence must contain at least one image.", nameof(items));

        return Task.Run(() =>
        {
            if (token.IsCancellationRequested)
                return new EditVideoAttempt(
                    NativeResult.Cancelled, null, "Image sequence encode cancelled.", new OperationCanceledException(token));

            using var context = NativeContext.Create(token);
            var allocatedStrings = new List<nint>(items.Count);
            try
            {
                unsafe
                {
                    if (sizeof(NativeEncodeImageSequenceRequestV1) != 48 ||
                        sizeof(NativeImageSequenceItemV1) != 24 ||
                        sizeof(NativeEditVideoResultV1) != 104)
                    {
                        throw new InvalidDataException("EncodeImageSequence ABI struct layout mismatch.");
                    }

                    var nativeItems = new NativeImageSequenceItemV1[items.Count];
                    for (int i = 0; i < items.Count; i++)
                    {
                        ImageSequenceFrameItem item = items[i];
                        if (string.IsNullOrWhiteSpace(item.ImagePath))
                            return new EditVideoAttempt(
                                NativeResult.InvalidArgument, null, $"Image sequence item #{i + 1} has an empty path.", null);

                        nint pathPtr = Marshal.StringToCoTaskMemUTF8(item.ImagePath);
                        allocatedStrings.Add(pathPtr);

                        nativeItems[i] = new NativeImageSequenceItemV1
                        {
                            StructSize = (uint)sizeof(NativeImageSequenceItemV1),
                            Reserved = 0,
                            DurationUs = Math.Max(1_000L, item.DurationUs),
                            ImagePathUtf8 = pathPtr
                        };
                    }

                    int normalizedRotation = ((options.RotationDegrees % 360) + 360) % 360;
                    var req = new NativeEncodeImageSequenceRequestV1
                    {
                        StructSize = (uint)sizeof(NativeEncodeImageSequenceRequestV1),
                        ApiVersion = 1,
                        TargetContainer = (uint)options.TargetContainer,
                        TargetCodec = (uint)(options.TargetCodec == VideoCodec.Copy ? VideoCodec.H264 : options.TargetCodec),
                        Crf = options.Crf,
                        OutputWidth = options.OutputWidth,
                        OutputHeight = options.OutputHeight,
                        FitMode = options.FitMode,
                        RotationDegrees = normalizedRotation,
                        FlipHorizontal = options.FlipHorizontal ? 1u : 0u,
                        PreferHardware = ConfigureVideoEncoderAdapters(context, options.PreferHardware) ? 1u : 0u,
                        Reserved = 0
                    };

                    var nativeResult = new NativeEditVideoResultV1
                    {
                        StructSize = (uint)sizeof(NativeEditVideoResultV1),
                        ApiVersion = 1
                    };

                    NativeResult res;
                    fixed (NativeImageSequenceItemV1* itemsPtr = nativeItems)
                    {
                        res = NativeMethods.EncodeImageSequenceV1(
                            context.Handle,
                            outputVideoPath,
                            ref req,
                            itemsPtr,
                            (uint)nativeItems.Length,
                            ref nativeResult);
                    }

                    RegisterEditorOutputs(context);
                    if (res != NativeResult.Ok)
                        return new EditVideoAttempt(
                            res, null, context.GetLastError(), context.CreateFailure(res));

                    var output = new EditVideoResult(
                        nativeResult.Width,
                        nativeResult.Height,
                        nativeResult.HasAudio != 0,
                        nativeResult.UsedHardware != 0,
                        nativeResult.VideoFrames,
                        nativeResult.DurationUs,
                        nativeResult.GetEncoderName());
                    return new EditVideoAttempt(res, output, null, null);
                }
            }
            finally
            {
                foreach (nint ptr in allocatedStrings)
                {
                    if (ptr != nint.Zero)
                        Marshal.FreeCoTaskMem(ptr);
                }
            }
        }, CancellationToken.None);
    }
}
