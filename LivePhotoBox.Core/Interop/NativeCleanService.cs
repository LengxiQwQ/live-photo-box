using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Interop;

/// <summary>
/// Thin control plane service that invokes LivePhotoBox.Native execution plane protocol cleaning operations.
/// </summary>
internal static class NativeCleanService
{
    internal static Action? TestPostSnapshotHook { get; set; }
    // Optional binding of the post-snapshot hook to one specific Native
    // context.  A clean invoked on any other context must ignore the hook
    // instead of running foreign test code against an unrelated (and possibly
    // already destroyed) context.
    internal static nint TestPostSnapshotHookContext { get; set; }
    internal static Action<nint, nint>? TestCleanerSnapshotHandleConfigurator { get; set; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void NativePostSnapshotCallback(nint contextHandle)
    {
        if (TestPostSnapshotHookContext != nint.Zero && contextHandle != TestPostSnapshotHookContext)
        {
            return;
        }
        TestPostSnapshotHook?.Invoke();
    }

    /// <summary>
    /// Plan-authorized destructive clean (P3).  The Native side derives every
    /// fact, action and target from the cleanup-plan record; this method only
    /// passes the plan token, generation, and input/output paths.
    /// </summary>
    internal sealed record CleanAttempt(IReadOnlyList<RemovedProtocolFact>? Facts, CleanerException? Failure)
    {
        internal NativeResult ResultCode { get; init; } = NativeResult.Ok;
    }

    internal static async Task<IReadOnlyList<RemovedProtocolFact>> CleanSourceProtocolWithCleanupPlanAsync(
        CleanupPlanAttempt attempt,
        string inputImagePath,
        string? inputVideoPath,
        string? cleanupSourcePath,
        string outputImagePath,
        string? outputVideoPath,
        CancellationToken cancellationToken = default)
    {
        var result = await TryCleanSourceProtocolWithCleanupPlanAsync(attempt, inputImagePath, inputVideoPath,
            cleanupSourcePath, outputImagePath, outputVideoPath, cancellationToken).ConfigureAwait(false);
        if (result.ResultCode == NativeResult.Cancelled) throw new OperationCanceledException(cancellationToken);
        if (result.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result.Facts!;
    }

    internal static Task<CleanAttempt> TryCleanSourceProtocolWithCleanupPlanAsync(
        CleanupPlanAttempt attempt,
        string inputImagePath,
        string? inputVideoPath,
        string? cleanupSourcePath,
        string outputImagePath,
        string? outputVideoPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(inputImagePath);
        ArgumentNullException.ThrowIfNull(outputImagePath);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run<CleanAttempt>(() =>
        {
            if (TestPostSnapshotHook != null)
            {
                unsafe
                {
                    delegate* unmanaged[Cdecl]<nint, void> fn = &NativePostSnapshotCallback;
                    TestCleanerSnapshotHandleConfigurator?.Invoke(attempt.ContextLease.Handle, (nint)fn);
                }
            }
            Span<NativeRemovedProtocolFact> factsBuf = stackalloc NativeRemovedProtocolFact[256];
            unsafe
            {
                fixed (NativeRemovedProtocolFact* pFacts = factsBuf)
                {
                    for (int i = 0; i < factsBuf.Length; i++)
                    {
                        pFacts[i].StructSize = (uint)sizeof(NativeRemovedProtocolFact);
                    }

                    nuint outCount = 0;
                    NativeResult res = attempt.Backend.CleanSourceProtocolWithCleanupPlan(
                        attempt.ContextLease.Handle,
                        attempt.NativeHandle,
                        attempt.Generation,
                        inputImagePath,
                        inputVideoPath,
                        cleanupSourcePath,
                        outputImagePath,
                        outputVideoPath,
                        pFacts,
                        (nuint)factsBuf.Length,
                        out outCount);

                    if (res != NativeResult.Ok)
                    {
                        string? msg = ReadLastError(attempt.ContextLease.Handle, attempt.Backend);
                        // These bracketed tokens are the existing machine error
                        // codes, not human-readable prose used for a retry.
                        CleanerFailureCategory? io = msg?.StartsWith("[DiskFull]", StringComparison.Ordinal) == true ? CleanerFailureCategory.DiskFull
                            : msg?.StartsWith("[AccessDenied]", StringComparison.Ordinal) == true ? CleanerFailureCategory.AccessDenied
                            : msg?.StartsWith("[LockedFile]", StringComparison.Ordinal) == true ? CleanerFailureCategory.LockedFile
                            : msg?.StartsWith("[OutputCreateFailed]", StringComparison.Ordinal) == true ? CleanerFailureCategory.OutputCreateFailed : null;
                        var category = io ?? (res switch
                        {
                            NativeResult.Cancelled => CleanerFailureCategory.Cancelled,
                            NativeResult.SourceChanged => CleanerFailureCategory.ArtifactChangedSinceExtraction,
                            NativeResult.AuthorityViolation => CleanerFailureCategory.NativeAuthorityViolation,
                            NativeResult.PlanReplayed => CleanerFailureCategory.CleanupAuthorizationMissing,
                            _ => CleanerFailureCategory.StructureChanged
                        });
                        var stage = res == NativeResult.SourceChanged ? CleanerFailureStage.ArtifactVerification
                            : res is NativeResult.AuthorityViolation or NativeResult.PlanReplayed ? CleanerFailureStage.Authorization
                            : CleanerFailureStage.Staging;
                        return new CleanAttempt(null, new CleanerException(category, stage,
                            SourceProtocol.Unknown, msg ?? $"Native cleanup failed ({res}).")) { ResultCode = res };
                    }

                    var factsList = new List<RemovedProtocolFact>();
                    int count = Math.Min((int)outCount, factsBuf.Length);
                    for (int i = 0; i < count; i++)
                    {
                        string proto = ReadFixedUtf8String(pFacts[i].ProtocolName, 64);
                        string comp = ReadFixedUtf8String(pFacts[i].Component, 64);
                        string desc = ReadFixedUtf8String(pFacts[i].Description, 128);
                        string residueId = ReadFixedUtf8String(pFacts[i].ResidueId, 64);
                        string op = ReadFixedUtf8String(pFacts[i].Operation, 64);
                        string beforeFp = ReadFixedUtf8String(pFacts[i].BeforeFingerprint, 64);
                        string afterSt = ReadFixedUtf8String(pFacts[i].AfterStatus, 64);

                        factsList.Add(new RemovedProtocolFact
                        {
                            ProtocolName = proto,
                            Component = comp,
                            Description = desc,
                            ResidueId = string.IsNullOrEmpty(residueId) ? null : residueId,
                            ArtifactRole = (MediaArtifactKind)pFacts[i].ArtifactRole,
                            StructureKind = (ResidueStructureKind)pFacts[i].StructureKind,
                            Operation = string.IsNullOrEmpty(op) ? "Strip" : op,
                            BeforeFingerprint = string.IsNullOrEmpty(beforeFp) ? null : beforeFp,
                            AfterStatus = string.IsNullOrEmpty(afterSt) ? "Removed" : afterSt
                        });
                    }

                    return new CleanAttempt(factsList, null);
                }
            }
        }, cancellationToken);
    }

    /// <summary>Native-captured identity of one staged (pre-commit) cleaner output.</summary>
    internal readonly record struct CleanStagedOutputRecord(
        MediaArtifactKind ArtifactRole,
        uint AuxiliaryIndex,
        uint VolumeSerial,
        ulong FileIndex,
        ulong FileSize,
        uint LinkCount,
        string FinalPath);

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct NativeCleanStagedOutputRecord
    {
        public uint StructSize;
        public int ArtifactRole;
        public uint AuxiliaryIndex;
        public NativeFileIdentity Identity;
        public fixed byte FinalPath[1024];
    }

    internal static IReadOnlyList<CleanStagedOutputRecord> QueryStagedOutputs(CleanupPlanAttempt attempt)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        return QueryStagedOutputs(attempt.ContextLease.Handle, attempt.Backend);
    }

    /// <summary>
    /// Reads the staged-output ownership registry that the Native cleaner
    /// populated from the creating handles (never from pathname re-opens).
    /// The Managed layer may only ever roll back / publish objects that this
    /// registry reports: a file that merely appears inside the staging
    /// directory is foreign until the Native side proves it created it.
    /// </summary>
    internal static IReadOnlyList<CleanStagedOutputRecord> QueryStagedOutputs(
        nint contextHandle,
        ICleanupNativeBackend? backend = null)
    {
        var result = new List<CleanStagedOutputRecord>();
        if (contextHandle == nint.Zero)
        {
            return result;
        }

        ICleanupNativeBackend effectiveBackend = backend ?? ProductionCleanupNativeBackend.Instance;
        unsafe
        {
            nuint count = effectiveBackend.CleanGetStagedOutputs(contextHandle, nint.Zero, 0);
            if (count == 0)
            {
                return result;
            }

            var buf = new NativeCleanStagedOutputRecord[count];
            fixed (NativeCleanStagedOutputRecord* p = buf)
            {
                nuint written = effectiveBackend.CleanGetStagedOutputs(contextHandle, (nint)p, count);
                for (nuint i = 0; i < written && i < count; i++)
                {
                    NativeCleanStagedOutputRecord* pRec = &p[i];
                    string path = ReadFixedUtf8String(pRec->FinalPath, 1024);
                    result.Add(new CleanStagedOutputRecord(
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

    private static string? ReadLastError(nint contextHandle, ICleanupNativeBackend backend)
    {
        try
        {
            Span<byte> buf = stackalloc byte[512];
            unsafe
            {
                fixed (byte* pBuf = buf)
                {
                    // The error buffer lives in the same Native build that
                    // executed the operation; reading it through the other
                    // build is cross-DLL ABI garbage.
                    nuint required = 0;
                    NativeResult res = backend.GetLastError(contextHandle, (nint)pBuf, (nuint)buf.Length, out required);
                    if (res == NativeResult.Ok && required > 0)
                    {
                        int len = 0;
                        while (len < (int)required && buf[len] != 0) len++;
                        return Encoding.UTF8.GetString(buf[..len]);
                    }
                }
            }
        }
        catch
        {
            // Best effort.
        }
        return null;
    }

    private static unsafe string ReadFixedUtf8String(byte* ptr, int maxLen)
    {
        int len = 0;
        while (len < maxLen && ptr[len] != 0) len++;
        return len == 0 ? string.Empty : Encoding.UTF8.GetString(ptr, len);
    }
}
