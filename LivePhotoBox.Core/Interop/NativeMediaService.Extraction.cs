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
using LivePhotoBox.Media.Workspace;
namespace LivePhotoBox.Interop;

public static partial class NativeMediaService
{
    public static Task ExtractMediaAsync(
        ExtractionPlan plan,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath,
        CancellationToken cancellationToken = default) =>
        ExtractMediaAsync(plan, primaryPath, secondaryPath, outputImagePath, outputVideoPath, outputGainmapPath, null, cancellationToken);

    internal static async Task ExtractMediaAsync(
        ExtractionPlan plan,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath,
        Action<NativeContext>? configureContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        using ExtractionPlanAttempt attempt = plan.BeginExtractionAttempt(cancellationToken);
        await ExtractMediaAsync(
            attempt,
            primaryPath,
            secondaryPath,
            outputImagePath,
            outputVideoPath,
            outputGainmapPath,
            auxiliaryOutputs: null,
            cleanupSourcePath: null,
            configureContext: configureContext,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        try
        {
            NativeResult verifyResult = NativeMethods.VerifyExtractionOutputs(
                attempt.ContextLease.Handle,
                attempt.NativeHandle,
                attempt.Generation);
            if (verifyResult != NativeResult.Ok)
            {
                attempt.Context.ThrowIfFailed(verifyResult);
            }

            NativeResult commitResult = NativeMethods.CommitExtractionOutputs(
                attempt.ContextLease.Handle,
                attempt.NativeHandle,
                attempt.Generation);
            if (commitResult != NativeResult.Ok)
            {
                attempt.Context.ThrowIfFailed(commitResult);
            }
        }
        catch
        {
            NativeMethods.RollbackExtractionOutputs(
                attempt.ContextLease.Handle,
                attempt.NativeHandle,
                attempt.Generation);
            throw;
        }
    }

    internal static unsafe Task ExtractMediaAsync(
        ExtractionPlanAttempt attempt,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath,
        Action<NativeContext>? configureContext,
        CancellationToken cancellationToken = default)
        => ExtractMediaAsync(
            attempt,
            primaryPath,
            secondaryPath,
            outputImagePath,
            outputVideoPath,
            outputGainmapPath,
            auxiliaryOutputs: null,
            cleanupSourcePath: null,
            configureContext,
            cancellationToken);

    internal static async Task ExtractMediaAsync(
        ExtractionPlanAttempt attempt,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath,
        IReadOnlyList<NativeAuxiliaryOutputBinding>? auxiliaryOutputs,
        string? cleanupSourcePath,
        Action<NativeContext>? configureContext,
        CancellationToken cancellationToken = default)
    {
        var failure = await TryExtractMediaAsync(attempt,primaryPath,secondaryPath,outputImagePath,outputVideoPath,
            outputGainmapPath,auxiliaryOutputs,cleanupSourcePath,configureContext,cancellationToken).ConfigureAwait(false);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal static unsafe Task<Exception?> TryExtractMediaAsync(
        ExtractionPlanAttempt attempt,
        string primaryPath,
        string? secondaryPath,
        string? outputImagePath,
        string? outputVideoPath,
        string? outputGainmapPath,
        IReadOnlyList<NativeAuxiliaryOutputBinding>? auxiliaryOutputs,
        string? cleanupSourcePath,
        Action<NativeContext>? configureContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        // Cancellation is deliberately not passed to Task.Run: a pre-cancelled
        // token must not prevent the caller-owned attempt from being finished.
        return Task.Run<Exception?>(() =>
        {
                    configureContext?.Invoke(attempt.Context);
                    if (cancellationToken.IsCancellationRequested) return new OperationCanceledException(cancellationToken);

                    if (auxiliaryOutputs is null || auxiliaryOutputs.Count == 0)
                    {
                        NativeResult res = cleanupSourcePath is null
                            ? NativeMethods.ExtractMediaWithPlan(
                                attempt.ContextLease.Handle,
                                attempt.NativeHandle,
                                primaryPath,
                                secondaryPath,
                                outputImagePath,
                                outputVideoPath,
                                outputGainmapPath)
                            : NativeMethods.ExtractMediaWithPlanOutputsV2(
                                attempt.ContextLease.Handle,
                                attempt.NativeHandle,
                                primaryPath,
                                secondaryPath,
                                outputImagePath,
                                outputVideoPath,
                                outputGainmapPath,
                                cleanupSourcePath,
                                null,
                                0);
                        if (res != NativeResult.Ok) return attempt.Context.CreateFailure(res);
                    }
                    else
                    {
                        unsafe
                        {
                            NativeExtractionOutput* nativeOutputs = stackalloc NativeExtractionOutput[auxiliaryOutputs.Count];
                            var allocatedPaths = new List<nint>(auxiliaryOutputs.Count);
                            try
                            {
                                for (int i = 0; i < auxiliaryOutputs.Count; i++)
                                {
                                    NativeAuxiliaryOutputBinding binding = auxiliaryOutputs[i]
                                        ?? throw new ArgumentException("Auxiliary extraction output binding cannot be null.", nameof(auxiliaryOutputs));
                                    if (string.IsNullOrWhiteSpace(binding.Path))
                                        throw new ArgumentException("Auxiliary extraction output path cannot be empty.", nameof(auxiliaryOutputs));
                                    nativeOutputs[i] = new NativeExtractionOutput
                                    {
                                        StructSize = checked((uint)sizeof(NativeExtractionOutput)),
                                        AuxiliaryIndex = binding.AuxiliaryIndex,
                                        OutputPath = Marshal.StringToCoTaskMemUTF8(binding.Path)
                                    };
                                    allocatedPaths.Add(nativeOutputs[i].OutputPath);
                                }

                                NativeResult res = cleanupSourcePath is null
                                    ? NativeMethods.ExtractMediaWithPlanOutputs(
                                        attempt.ContextLease.Handle,
                                        attempt.NativeHandle,
                                        primaryPath,
                                        secondaryPath,
                                        outputImagePath,
                                        outputVideoPath,
                                        outputGainmapPath,
                                        nativeOutputs,
                                        (nuint)auxiliaryOutputs.Count)
                                    : NativeMethods.ExtractMediaWithPlanOutputsV2(
                                        attempt.ContextLease.Handle,
                                        attempt.NativeHandle,
                                        primaryPath,
                                        secondaryPath,
                                        outputImagePath,
                                        outputVideoPath,
                                        outputGainmapPath,
                                        cleanupSourcePath,
                                        nativeOutputs,
                                        (nuint)auxiliaryOutputs.Count);
                                if (res != NativeResult.Ok) return attempt.Context.CreateFailure(res);
                            }
                            finally
                            {
                                foreach (nint allocatedPath in allocatedPaths)
                                    Marshal.FreeCoTaskMem(allocatedPath);
                            }
                        }
                    }
                    return null;
        }, CancellationToken.None);
    }

    internal sealed record NativeAuxiliaryOutputBinding(uint AuxiliaryIndex, string Path);

    internal sealed record NativeCarrierOutputBinding(uint CarrierIndex,string Path);

    internal static async Task ExtractMediaWithCarrierOutputsAsync(
        ExtractionPlanAttempt attempt,string primaryPath,string? secondaryPath,
        string? outputImagePath,string? outputVideoPath,string? outputGainmapPath,string? cleanupSourcePath,
        IReadOnlyList<NativeAuxiliaryOutputBinding> auxiliaryOutputs,IReadOnlyList<NativeCarrierOutputBinding> carrierOutputs,
        Action<NativeContext>? configureContext,CancellationToken cancellationToken=default)
    {
        var failure = await TryExtractMediaWithCarrierOutputsAsync(attempt,primaryPath,secondaryPath,outputImagePath,
            outputVideoPath,outputGainmapPath,cleanupSourcePath,auxiliaryOutputs,carrierOutputs,configureContext,cancellationToken).ConfigureAwait(false);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    internal static unsafe Task<Exception?> TryExtractMediaWithCarrierOutputsAsync(
        ExtractionPlanAttempt attempt,string primaryPath,string? secondaryPath,
        string? outputImagePath,string? outputVideoPath,string? outputGainmapPath,string? cleanupSourcePath,
        IReadOnlyList<NativeAuxiliaryOutputBinding> auxiliaryOutputs,IReadOnlyList<NativeCarrierOutputBinding> carrierOutputs,
        Action<NativeContext>? configureContext,CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(attempt);ArgumentNullException.ThrowIfNull(auxiliaryOutputs);ArgumentNullException.ThrowIfNull(carrierOutputs);
        if(auxiliaryOutputs.Count>8||carrierOutputs.Count>8)throw new ArgumentOutOfRangeException(nameof(carrierOutputs));
        return Task.Run<Exception?>(()=>
        {
            configureContext?.Invoke(attempt.Context);if(cancellationToken.IsCancellationRequested)return new OperationCanceledException(cancellationToken);
            NativeExtractionOutput* auxiliary=stackalloc NativeExtractionOutput[auxiliaryOutputs.Count];
            NativeCarrierExtractionOutputV1* carriers=stackalloc NativeCarrierExtractionOutputV1[carrierOutputs.Count];
            var paths=new List<nint>(auxiliaryOutputs.Count+carrierOutputs.Count);
            try
            {
                for(int i=0;i<auxiliaryOutputs.Count;i++)
                {
                    var binding=auxiliaryOutputs[i]??throw new ArgumentException("Missing auxiliary output binding.");
                    ArgumentException.ThrowIfNullOrWhiteSpace(binding.Path);nint path=Marshal.StringToCoTaskMemUTF8(binding.Path);paths.Add(path);
                    auxiliary[i]=new(){StructSize=(uint)sizeof(NativeExtractionOutput),AuxiliaryIndex=binding.AuxiliaryIndex,OutputPath=path};
                }
                for(int i=0;i<carrierOutputs.Count;i++)
                {
                    var binding=carrierOutputs[i]??throw new ArgumentException("Missing ordinary metadata output binding.");
                    ArgumentException.ThrowIfNullOrWhiteSpace(binding.Path);nint path=Marshal.StringToCoTaskMemUTF8(binding.Path);paths.Add(path);
                    carriers[i]=new(){StructSize=(uint)sizeof(NativeCarrierExtractionOutputV1),Version=1,CarrierIndex=binding.CarrierIndex,OutputPath=path};
                }
                var result=NativeMethods.ExtractMediaWithPlanOutputsV3(attempt.ContextLease.Handle,attempt.NativeHandle,
                    primaryPath,secondaryPath,outputImagePath,outputVideoPath,outputGainmapPath,cleanupSourcePath,
                    auxiliary,(nuint)auxiliaryOutputs.Count,carriers,(nuint)carrierOutputs.Count);
                if (result != NativeResult.Ok) return attempt.Context.CreateFailure(result);
                return null;
            }
            finally{foreach(nint path in paths)Marshal.FreeCoTaskMem(path);}
        },CancellationToken.None);
    }

    /// <summary>
    /// Captures the extraction outputs projected from Native's creating-handle
    /// records.  The caller must invoke this while the extraction attempt is
    /// active and before Native commits or rolls it back.
    /// </summary>
    internal sealed record ExtractionOutputEvidenceAttempt(IReadOnlyList<NativeExtractionOutputEvidence>? Evidence, Exception? Failure);

    internal static IReadOnlyList<NativeExtractionOutputEvidence> CaptureExtractionOutputEvidence(
        ExtractionPlanAttempt attempt, IReadOnlyList<NativeExtractionOutputBinding> expectedOutputs)
    {
        var result = TryCaptureExtractionOutputEvidence(attempt, expectedOutputs);
        if (result.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result.Evidence!;
    }

    internal static ExtractionOutputEvidenceAttempt TryCaptureExtractionOutputEvidence(
        ExtractionPlanAttempt attempt, IReadOnlyList<NativeExtractionOutputBinding> expectedOutputs)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(expectedOutputs);
        if (expectedOutputs.Count == 0)
            throw new ArgumentException("At least one Native extraction output binding is required.", nameof(expectedOutputs));

        var expectedByPath = new Dictionary<string, NativeExtractionOutputBinding>(StringComparer.OrdinalIgnoreCase);
        var expectedRoles = new HashSet<(MediaArtifactKind ArtifactRole, uint AuxiliaryIndex)>();
        foreach (NativeExtractionOutputBinding binding in expectedOutputs)
        {
            ArgumentNullException.ThrowIfNull(binding);
            ArgumentException.ThrowIfNullOrWhiteSpace(binding.Path);
            string fullPath = NormalizeExtractionReceiptPath(binding.Path);
            if (!expectedByPath.TryAdd(fullPath, binding))
                return new(null, new InvalidDataException("Native extraction output bindings contain a duplicate destination path."));
            if (!expectedRoles.Add((binding.ArtifactRole, binding.AuxiliaryIndex)))
                return new(null, new InvalidDataException("Native extraction output bindings contain a duplicate role/index pair."));
        }

        IReadOnlyList<StagedOutputReceipt> records = QueryContextStagedOutputs(attempt.ContextLease.Handle);
        if (records.Count != expectedByPath.Count)
        {
            return new(null, new InvalidDataException(
                $"Native extraction registered {records.Count} staged outputs; expected {expectedByPath.Count} output receipts."));
        }

        var recordsByPath = new Dictionary<string, StagedOutputReceipt>(StringComparer.OrdinalIgnoreCase);
        foreach (StagedOutputReceipt record in records)
        {
            if (string.IsNullOrWhiteSpace(record.FinalPath))
                return new(null, new InvalidDataException("Native extraction returned an empty staged-output path."));
            string fullPath = NormalizeExtractionReceiptPath(record.FinalPath);
            if (!recordsByPath.TryAdd(fullPath, record))
                return new(null, new InvalidDataException("Native extraction returned duplicate staged-output paths."));
        }

        var captured = new List<NativeExtractionOutputEvidence>(expectedByPath.Count);
        foreach ((string expectedFullPath, NativeExtractionOutputBinding binding) in expectedByPath)
        {
            if (!recordsByPath.TryGetValue(expectedFullPath, out StagedOutputReceipt record))
            {
                return new(null, new InvalidDataException(
                    $"Native extraction did not return the creating-handle receipt for '{binding.Path}'."));
            }

            if (record.ArtifactRole != binding.ArtifactRole ||
                record.AuxiliaryIndex != binding.AuxiliaryIndex ||
                record.LinkCount != 1 || record.FileSize == 0)
            {
                return new(null, new InvalidDataException(
                    "Native extraction staged-output role, auxiliary index, or creating-handle identity did not match the requested output."));
            }

            var expectedIdentity = new WindowsFileIdentity
            {
                VolumeSerialNumber = record.VolumeSerial,
                FileIndex = record.FileIndex,
                LinkCount = record.LinkCount,
                FileAttributes = 0
            };

            // Native retains rollback handles until commit.  Open a compatible
            // read-only handle which grants all share modes; the receipt's
            // volume/file ID, not this path open, remains the ownership source.
            using var owned = SourceReadAttempt.Open(record.FinalPath, 7);
            if (!owned.Succeeded)
                return new(null, new IOException($"Cannot open Native extraction receipt (system error {owned.Error})."));
            if (!WindowsFileIdentity.TryCapture(owned.Handle, out var actual, out int error) ||
                actual!.IsReparsePoint || (actual.FileAttributes & 16) != 0 || actual.LinkCount != 1 ||
                actual.VolumeSerialNumber != expectedIdentity.VolumeSerialNumber || actual.FileIndex != expectedIdentity.FileIndex)
                return new(null, new InvalidDataException($"Native extraction receipt no longer identifies its creating object (system error {error})."));
            if (!owned.TryGetLength(out long length, out error) || length <= 0 || (ulong)length != record.FileSize)
                return new(null, new InvalidDataException($"Native extraction receipt length differs from its creating handle (system error {error})."));
            var hash = MediaFileHashAttempt.ComputeHeld(owned.Handle, length, CancellationToken.None);
            if (hash.Failure is { } hashFailure) return new(null, hashFailure);
            if (!owned.TryGetLength(out long finalLength, out error) || finalLength != length ||
                !WindowsFileIdentity.TryCapture(owned.Handle, out var finalIdentity, out error) || !actual.Matches(finalIdentity!))
                return new(null, new InvalidDataException("Native extraction output changed while collecting evidence."));

            captured.Add(new NativeExtractionOutputEvidence(
                binding.ArtifactRole, binding.AuxiliaryIndex, binding.Path, actual, length, hash.Sha256!));
        }

        return new(captured, null);
    }

    private static string NormalizeExtractionReceiptPath(string path)
    {
        // GetFinalPathNameByHandle returns extended DOS/UNC syntax. Compare
        // the same absolute namespace spelling without treating the prefix as
        // a different destination; identity still comes from Native's handle.
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                 path.Length >= 7 && char.IsAsciiLetter(path[4]) && path[5] == ':' && path[6] == '\\')
            path = path[4..];
        return Path.GetFullPath(path);
    }

    private static SafeFileHandle OpenExtractionReceiptReadHandle(string path)
    {
        SafeFileHandle handle = CreateFileForExtractionReceipt(
            path,
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            OpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new System.ComponentModel.Win32Exception(
                error,
                $"Unable to open Native extraction receipt path '{path}' read-only.");
        }
        return handle;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileForExtractionReceipt(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
}
