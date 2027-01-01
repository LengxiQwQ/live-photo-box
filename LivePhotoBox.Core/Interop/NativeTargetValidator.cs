using System;
using System.IO;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Collections.Generic;
using System.Linq;
using LivePhotoBox.Media.Models;

namespace LivePhotoBox.Interop;

// Expectations constrain actual freshly observed bytes. They are not observed facts
// and do not confer Writer or Cleaner mutation authority.
internal sealed record TargetValidationExpectations(
    uint TargetProfile, uint MediaFormat, uint VideoCodec, long? CoverTimestampUs)
{
    internal bool UseV2 { get; init; }
    internal uint TargetVersion { get; init; } = 1;
    internal NativeCompoundPrimaryObservation? Compound { get; init; }
    internal long? PrimaryTimestampUs { get; init; }
    internal IReadOnlyList<TargetAuxiliaryExpectation> Auxiliaries { get; init; } = [];
    internal IReadOnlyList<TargetOrdinaryMetadataExpectation> OrdinaryMetadata {get;init;}=[];
    internal uint? ImageWidth { get; init; }
    internal uint? ImageHeight { get; init; }
    internal uint? ImageOrientation { get; init; }
    internal uint? VideoWidth { get; init; }
    internal uint? VideoHeight { get; init; }
    internal uint? VideoOrientation { get; init; }
    internal int? ImageRotationDegrees { get; init; }
    internal int? VideoRotationDegrees { get; init; }
    internal NeutralReflection? ImageReflection { get; init; }
    internal NeutralReflection? VideoReflection { get; init; }
}

internal sealed record TargetAuxiliaryExpectation(uint Semantic, uint Container, ulong ByteLength, string Sha256);
internal sealed record TargetOrdinaryMetadataExpectation(ulong ByteLength,string Sha256,uint Container);

internal class TargetValidationException(string message) : IOException(message);
internal sealed class TargetTransportMismatchException(string message) : TargetValidationException(message);

internal sealed record TargetValidationReport(NativeResult InvocationResult,
    NativeTargetValidationResultV1 Observed, string Sha256)
{
    internal NativeTargetValidationResultV2? ObservedV2 { get; init; }
    internal NativeTargetValidationResultV3? ObservedV3 {get;init;}
    internal string? ErrorDetail { get; init; }
    internal long? ValidatedCoverTimestampUs { get; init; }
    internal long? ValidatedPrimaryTimestampUs { get; init; }
    internal bool CanPublish => InvocationResult == NativeResult.Ok &&
        Observed.StructuralStatus == 1 && Observed.GenericMediaStatus == 1 &&
        Observed.PreservationStatus == 0 && Observed.DeviceStatus == 0&&
        (!ObservedV3.HasValue||(ObservedV3.Value.MetadataPreservationStatus==1&&ObservedV3.Value.MetadataCount==1));
}

internal static class NativeTargetValidator
{
    // This hook observes the actual reopened window; it cannot provide a verdict.
    internal static AsyncLocal<Action<WindowsSplitOutputPublisher.TargetPublicationStage, FileStream>?> ReaderOpenedForTests { get; } = new();
    internal static AsyncLocal<Action?> ReadCallbackForTests { get; } = new();
    internal static TargetValidationReport ValidateStage(
        WindowsSplitOutputPublisher.TargetPublicationStage stage,TargetValidationExpectations expected,CancellationToken token)
    {
        using FileStream reader=stage.OpenRead();
        ReaderOpenedForTests.Value?.Invoke(stage,reader);
        var report=Observe(reader,expected,token);
        RequirePass(report,expected);
        if(report.Observed.ObservedByteLength!=(ulong)stage.ByteLength || !string.Equals(report.Sha256,stage.Sha256,StringComparison.Ordinal))
            throw new TargetTransportMismatchException("Fresh target observations do not match the sealed publication bytes.");
        return report;
    }

    internal sealed record ValidationAttempt(TargetValidationReport? Report,Exception? Failure);
    internal static ValidationAttempt TryValidateStage(WindowsSplitOutputPublisher.TargetPublicationStage stage,
        TargetValidationExpectations expected,CancellationToken token)
    {
        if(token.IsCancellationRequested)return new(null,new OperationCanceledException(token));
        var readAttempt = stage.TryOpenRead();
        if (readAttempt.Failure is { } readFailure) return new(null, readFailure);
        using FileStream reader=readAttempt.Reader!;
        ReaderOpenedForTests.Value?.Invoke(stage,reader);
        var report=ObserveCore(reader,expected,token,false);
        if(PassFailure(report,expected) is { } failure)return new(report,failure);
        if(report.Observed.ObservedByteLength!=(ulong)stage.ByteLength || !string.Equals(report.Sha256,stage.Sha256,StringComparison.Ordinal))
            return new(report,new TargetTransportMismatchException("Fresh target observations do not match the sealed publication bytes."));
        return new(report,null);
    }

    // Read-only entry also permits independently constructed artifacts to exercise
    // the exact observer. Publication always uses ValidateStage's guarded reopen.
    internal static TargetValidationReport Observe(FileStream reader,TargetValidationExpectations expected,CancellationToken token)
        => ObserveCore(reader,expected,token,true);

    private static unsafe TargetValidationReport ObserveCore(FileStream reader,
        TargetValidationExpectations expected,CancellationToken token,bool strict)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(expected);
        if(token.IsCancellationRequested)
        {
            if(strict)throw new OperationCanceledException(token);
            return new(NativeResult.Cancelled,default,string.Empty) { ErrorDetail="Target validation cancelled." };
        }
        using var context = NativeContext.Create(token);
        using var operation = context.AcquireOperationLease();
        var state = new ReaderState(reader.SafeFileHandle, token);
        GCHandle user = default;
        bool retained = false;
        try
        {
            reader.SafeFileHandle.DangerousAddRef(ref retained);
            user = GCHandle.Alloc(state);
            var source = new NativeTargetReaderV1
            {
                StructSize = (uint)sizeof(NativeTargetReaderV1), Version = 1,
                ByteLength = checked((ulong)RandomAccess.GetLength(reader.SafeFileHandle)),
                User = GCHandle.ToIntPtr(user),
                ReadAt = (nint)(delegate* unmanaged[Cdecl]<nint, ulong, byte*, uint, uint*, NativeResult>)&ReadAt
            };
            var request = new NativeTargetValidationRequestV1
            {
                StructSize = (uint)sizeof(NativeTargetValidationRequestV1), Version = 1,
                TargetProfile = expected.TargetProfile, TargetVersion = expected.TargetVersion,
                MediaFormat = expected.MediaFormat, MemberCount = 1,
                ExpectedVideoCodec = expected.VideoCodec,
                CoverTimestampPresent = expected.CoverTimestampUs.HasValue ? 1u : 0,
                CoverTimestampUs = expected.CoverTimestampUs ?? 0
            };
            var observed = new NativeTargetValidationResultV1
            { StructSize = (uint)sizeof(NativeTargetValidationResultV1), Version = 1 };
            NativeTargetValidationResultV2? actualV2 = null;
            NativeTargetValidationResultV3? actualV3=null;
            NativeResult result;
            if (expected.UseV2)
            {
                if (expected.Auxiliaries.Count > 2) throw new InvalidDataException("The R3 request admits at most two unique supported auxiliary assets.");
                NativeTargetAuxiliaryExpectationV2* auxiliaries = stackalloc NativeTargetAuxiliaryExpectationV2[2];
                for (int i = 0; i < expected.Auxiliaries.Count; i++)
                {
                    var row = expected.Auxiliaries[i];
                    byte[] digest = Convert.FromHexString(row.Sha256);
                    if (digest.Length != 32 || row.ByteLength == 0 || row.Semantic is not (1 or 2 or 3 or 4 or 5))
                        throw new InvalidDataException("Target auxiliary expectation is incomplete.");
                    auxiliaries[i] = new NativeTargetAuxiliaryExpectationV2
                    {
                        StructSize = (uint)sizeof(NativeTargetAuxiliaryExpectationV2), Version = 2,
                        Semantic = row.Semantic, Container = row.Container, ByteLength = row.ByteLength
                    };
                    for (int j = 0; j < 32; j++) auxiliaries[i].Sha256[j] = digest[j];
                }
                request.ExpectedAuxiliaryCount = (uint)expected.Auxiliaries.Count;
                var requestV2 = new NativeTargetValidationRequestV2
                {
                    StructSize = (uint)sizeof(NativeTargetValidationRequestV2), Version = 2, Base = request,
                    PrimaryTimestampPresent = expected.PrimaryTimestampUs.HasValue ? 1u : 0,
                    PrimaryTimestampUs = expected.PrimaryTimestampUs ?? 0,
                    AuxiliaryCount = (uint)expected.Auxiliaries.Count,
                    Auxiliaries = expected.Auxiliaries.Count == 0 ? 0 : (nint)auxiliaries
                };
                var observedV2 = new NativeTargetValidationResultV2
                { StructSize = (uint)sizeof(NativeTargetValidationResultV2), Version = 2 };
                if(expected.OrdinaryMetadata.Count!=0)
                {
                    if(expected.OrdinaryMetadata.Count!=1||expected.Compound.HasValue)throw new InvalidDataException("Ordinary metadata expectations require one unambiguous primary owner.");
                    var row=expected.OrdinaryMetadata[0];byte[] hash=Convert.FromHexString(row.Sha256);
                    if(hash.Length!=32||row.ByteLength==0||row.ByteLength>32UL*1024*1024)throw new InvalidDataException("Ordinary metadata expectation is incomplete.");
                    var metadata=new NativeTargetOrdinaryMetadataExpectationV1{StructSize=(uint)sizeof(NativeTargetOrdinaryMetadataExpectationV1),Version=1,Kind=1,ByteLength=row.ByteLength};
                    for(int j=0;j<32;j++)metadata.Sha256[j]=hash[j];
                    var requestV4=new NativeTargetValidationRequestV4{StructSize=(uint)sizeof(NativeTargetValidationRequestV4),Version=4,
                        Base=new NativeTargetValidationRequestV3{StructSize=(uint)sizeof(NativeTargetValidationRequestV3),Version=3,Base=requestV2},MetadataCount=1,Metadata=(nint)(&metadata)};
                    var observedV3=new NativeTargetValidationResultV3{StructSize=(uint)sizeof(NativeTargetValidationResultV3),Version=3};
                    result=NativeMethods.TargetValidateV4(operation.Handle,&requestV4,&source,&observedV3);
                    observedV2=observedV3.Base;actualV3=observedV3;
                }
                else if (expected.Compound is { } compound)
                {
                    var requestV3 = new NativeTargetValidationRequestV3
                    { StructSize = (uint)sizeof(NativeTargetValidationRequestV3), Version = 3, Base = requestV2, Compound = compound };
                    result = NativeMethods.TargetValidateV3(operation.Handle, &requestV3, &source, &observedV2);
                }
                else result = NativeMethods.TargetValidateV2(operation.Handle, &requestV2, &source, &observedV2);
                observed = observedV2.Base;
                actualV2 = observedV2;
            }
            else
            {
                if (expected.PrimaryTimestampUs.HasValue || expected.Auxiliaries.Count != 0||expected.OrdinaryMetadata.Count!=0)
                    throw new InvalidDataException("Version one cannot drop version two semantic expectations.");
                result = NativeMethods.TargetValidate(operation.Handle, &request, &source, &observed);
            }
            if(token.IsCancellationRequested || result==NativeResult.Cancelled || state.Failure is OperationCanceledException)
            {
                if(strict)throw new OperationCanceledException("Native target validation was cancelled.",token);
                return new(NativeResult.Cancelled,observed,string.Empty) { ErrorDetail="Target validation cancelled." };
            }
            if(state.Failure is not null)
            {
                if(strict)throw new IOException("Reading the fresh target artifact failed.",state.Failure);
                return new(NativeResult.InternalError,observed,string.Empty) { ErrorDetail=state.Failure.Message };
            }
            string? errDetail = context.GetLastError();

            return new TargetValidationReport(result, observed, observed.GetSha256())
            {
                ObservedV2 = actualV2,
                ObservedV3 = actualV3,
                ErrorDetail = errDetail,
                ValidatedCoverTimestampUs = expected.CoverTimestampUs,
                ValidatedPrimaryTimestampUs = expected.PrimaryTimestampUs
            };
        }
        finally
        {
            if (user.IsAllocated) user.Free();
            if (retained) reader.SafeFileHandle.DangerousRelease();
            GC.KeepAlive(reader);
        }
    }

    internal static void RequirePass(TargetValidationReport report,TargetValidationExpectations expected)
    {
        if(PassFailure(report,expected) is { } failure)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static Exception? PassFailure(TargetValidationReport report, TargetValidationExpectations expected)
    {
        if(report.InvocationResult==NativeResult.Cancelled)return new OperationCanceledException("Native target validation was cancelled.");
        var facts = report.Observed;
        // Security invariant: the 0 <= observed <= requested checks below rely strictly on
        // lpb_target_validate_v2 having already verified observed == expected || observed == last_frame_pts_us
        // for the exact ValidatedCoverTimestampUs / ValidatedPrimaryTimestampUs (failing closed via CanPublish).
        bool allowEofCoverClamp = expected.UseV2 &&
            expected.TargetProfile is 1 or 2 or 3 or 4 or 5 &&
            expected.CoverTimestampUs is long requestedCover &&
            report.ValidatedCoverTimestampUs == requestedCover;
        bool allowEofPrimaryClamp = expected.UseV2 &&
            expected.TargetProfile == 3 &&
            expected.PrimaryTimestampUs is long requestedPrimary &&
            report.ValidatedPrimaryTimestampUs == requestedPrimary;
        if (!report.CanPublish || facts.ObservedTargetProfile != expected.TargetProfile ||
            facts.ObservedTargetVersion != expected.TargetVersion || facts.ObservedMediaFormat != expected.MediaFormat ||
            facts.ObservedVideoCodec != expected.VideoCodec || facts.ObservedAuxiliaryCount != expected.Auxiliaries.Count ||
            (expected.CoverTimestampUs is long cover &&
                (facts.CoverEncoding != 1 ||
                    (allowEofCoverClamp
                        ? facts.ObservedCoverTimestampUs < 0 || facts.ObservedCoverTimestampUs > cover
                        : facts.ObservedCoverTimestampUs != cover))) ||
            (!expected.CoverTimestampUs.HasValue && (expected.UseV2 ? facts.CoverEncoding is not (2 or 3) : facts.CoverEncoding != 2)) ||
            !Matches(expected.ImageWidth, facts.ImageWidth) || !Matches(expected.ImageHeight, facts.ImageHeight) ||
            !Matches(expected.ImageOrientation, facts.ImageOrientation) ||
            !MatchesOrientation(expected.ImageRotationDegrees, expected.ImageReflection, facts.ImageOrientation) ||
            !Matches(expected.VideoWidth, facts.VideoWidth) || !Matches(expected.VideoHeight, facts.VideoHeight) ||
            !Matches(expected.VideoOrientation, facts.VideoOrientation) ||
            !MatchesOrientation(expected.VideoRotationDegrees, expected.VideoReflection, facts.VideoOrientation))
            return new TargetValidationException($"Target validation rejected publication: invocation={report.InvocationResult}, " +
                $"structure={facts.StructuralStatus}, media={facts.GenericMediaStatus}, " +
                $"category={facts.FailureCategory}, stage={facts.FailureStage}, rule={facts.RuleId}. Detail: {report.ErrorDetail}");
        if (expected.UseV2)
        {
            if (report.ObservedV2 is not { } actual || actual.StructSize != Marshal.SizeOf<NativeTargetValidationResultV2>() ||
                actual.Version != 2 || actual.AuxiliaryCount != expected.Auxiliaries.Count ||
                (expected.PrimaryTimestampUs.HasValue
                    ? actual.PrimaryTimestampEncoding != 1 ||
                        (allowEofPrimaryClamp
                            ? actual.ObservedPrimaryTimestampUs < 0 || actual.ObservedPrimaryTimestampUs > expected.PrimaryTimestampUs.Value
                            : actual.ObservedPrimaryTimestampUs != expected.PrimaryTimestampUs.Value)
                    : actual.PrimaryTimestampEncoding is not (0 or 2 or 3)))
                return new TargetValidationException("Fresh version two target timing or auxiliary observations differ from expectations.");
            NativeTargetAuxiliaryObservedV2[] rows = [actual.Auxiliary0, actual.Auxiliary1];
            if (expected.Auxiliaries.Select(row => row.Semantic).Distinct().Count() != expected.Auxiliaries.Count)
                return new TargetValidationException("Duplicate target auxiliary semantic expectations.");
            for (int i = 0; i < expected.Auxiliaries.Count; i++)
            {
                TargetAuxiliaryExpectation row = expected.Auxiliaries[i];
                var matches = rows.Take((int)actual.AuxiliaryCount).Where(value => value.Semantic == row.Semantic).ToArray();
                if (matches.Length != 1 || matches[0].Container != row.Container || matches[0].ByteLength != row.ByteLength ||
                    !string.Equals(matches[0].GetSha256(), row.Sha256, StringComparison.OrdinalIgnoreCase))
                    return new TargetValidationException("Fresh target auxiliary bytes differ from their Neutral semantic asset.");
            }
        }
        else if (report.ObservedV2.HasValue)
            return new TargetValidationException("Unexpected version two observation for a version one request.");
        if(expected.OrdinaryMetadata.Count!=0)
        {
            if(expected.OrdinaryMetadata.Count!=1||report.ObservedV3 is not {} ordinary||
                ordinary.StructSize!=Marshal.SizeOf<NativeTargetValidationResultV3>()||ordinary.Version!=3||ordinary.Reserved!=0||
                ordinary.MetadataPreservationStatus!=1||ordinary.MetadataCount!=1||ordinary.Metadata.Kind!=1||ordinary.Metadata.OwnerIndex!=0||
                ordinary.Metadata.ChunkCount==0||ordinary.Metadata.ByteLength!=expected.OrdinaryMetadata[0].ByteLength||
                ordinary.Metadata.Container!=expected.OrdinaryMetadata[0].Container||
                !string.Equals(ordinary.Metadata.GetSha256(),expected.OrdinaryMetadata[0].Sha256,StringComparison.OrdinalIgnoreCase))
                return new TargetValidationException("Fresh ordinary metadata bytes or ownership differ from their final Neutral semantic artifact.");
        }
        else if(report.ObservedV3.HasValue)
            return new TargetValidationException("Unexpected ordinary metadata proof for a request without its semantic artifact.");
        return null;
    }

    private static bool Matches(uint? expected, uint actual) => !expected.HasValue || expected.Value == actual;

    private static bool MatchesOrientation(int? rotation, NeutralReflection? reflection, uint actual)
    {
        if (!rotation.HasValue && !reflection.HasValue) return true;
        // Same canonical rotation + horizontal-reflection decomposition as
        // preservation_observation.cpp normalize_exif_orientation; matrices in
        // inspect_isobmff_reader use this identical EXIF 1..8 ordering.
        (int Rotation, NeutralReflection Reflection)? observed = actual switch
        {
            1 => (0, NeutralReflection.None), 2 => (0, NeutralReflection.Horizontal),
            3 => (180, NeutralReflection.None), 4 => (180, NeutralReflection.Horizontal),
            5 => (90, NeutralReflection.Horizontal), 6 => (90, NeutralReflection.None),
            7 => (270, NeutralReflection.Horizontal), 8 => (270, NeutralReflection.None),
            _ => null
        };
        if (observed is not { } value || reflection == NeutralReflection.Unknown ||
            (rotation.HasValue && rotation.Value is not (0 or 90 or 180 or 270))) return false;
        // Vertical reflection is the equivalent horizontal reflection plus a
        // half turn. Unknown channels stay unconstrained; no facts are created.
        int? canonicalRotation = rotation.HasValue
            ? (rotation.Value + (reflection == NeutralReflection.Vertical ? 180 : 0)) % 360 : null;
        NeutralReflection? canonicalReflection = reflection == NeutralReflection.Vertical
            ? NeutralReflection.Horizontal : reflection;
        return (!canonicalRotation.HasValue || value.Rotation == canonicalRotation.Value) &&
            (!canonicalReflection.HasValue || value.Reflection == canonicalReflection.Value);
    }

    private sealed class ReaderState(SafeFileHandle handle, CancellationToken token)
    {
        internal SafeFileHandle Handle { get; } = handle;
        internal CancellationToken Token { get; } = token;
        internal Exception? Failure { get; set; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NativeResult ReadAt(nint user, ulong offset, byte* destination,
        uint count, uint* bytesRead)
    {
        if (bytesRead == null) return NativeResult.InvalidArgument;
        *bytesRead = 0;
        ReaderState? state = null;
        try
        {
            if (user == 0 || (count != 0 && destination == null) || count > int.MaxValue || offset > long.MaxValue)
                return NativeResult.InvalidArgument;
            state = (ReaderState)GCHandle.FromIntPtr(user).Target!;
            if(state.Token.IsCancellationRequested) {state.Failure??=new OperationCanceledException(state.Token);return NativeResult.Cancelled;}
            ReadCallbackForTests.Value?.Invoke();
            var target = new Span<byte>(destination, checked((int)count));
            int total = 0;
            while (total < target.Length)
            {
                if(state.Token.IsCancellationRequested) {state.Failure??=new OperationCanceledException(state.Token);return NativeResult.Cancelled;}
                int read = RandomAccess.Read(state.Handle, target[total..], checked((long)offset + total));
                if(read==0) {state.Failure??=new EndOfStreamException("Fresh target reader returned fewer bytes than requested.");return NativeResult.InternalError;}
                total += read;
            }
            *bytesRead = count;
            return NativeResult.Ok;
        }
        catch (Exception exception)
        {
            if (state is not null) state.Failure ??= exception;
            return exception is OperationCanceledException ? NativeResult.Cancelled : NativeResult.InternalError;
        }
    }
}
