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
    static NativeMediaService() => ValidateNativeFactsLayout();

    private static void ValidateNativeFactsLayout()
    {
        if (Marshal.SizeOf<NativeHeicImageInfo>() != 36 ||
            (int)Marshal.OffsetOf<NativeHeicImageInfo>(nameof(NativeHeicImageInfo.NclxPrimaries)) != 24 ||
            (int)Marshal.OffsetOf<NativeHeicImageInfo>(nameof(NativeHeicImageInfo.HasAlpha)) != 30 ||
            Marshal.SizeOf<NativeHeicPrimaryDecodeInfo>() != 40 ||
            (int)Marshal.OffsetOf<NativeHeicPrimaryDecodeInfo>(nameof(NativeHeicPrimaryDecodeInfo.NclxPrimaries)) != 28 ||
            (int)Marshal.OffsetOf<NativeHeicPrimaryDecodeInfo>(nameof(NativeHeicPrimaryDecodeInfo.HasAlpha)) != 34 ||
            Marshal.SizeOf<NativeHeicAuxiliaryInfo>() != 168 ||
            (int)Marshal.OffsetOf<NativeHeicAuxiliaryInfo>(nameof(NativeHeicAuxiliaryInfo.NclxPrimaries)) != 28 ||
            (int)Marshal.OffsetOf<NativeHeicAuxiliaryInfo>(nameof(NativeHeicAuxiliaryInfo.AuxiliaryType)) != 38 ||
            Marshal.SizeOf<NativeHeicEncodedImagesInfo>() != 28 ||
            (int)Marshal.OffsetOf<NativeHeicEncodedImagesInfo>(nameof(NativeHeicEncodedImagesInfo.SecondaryItemId)) != 8 ||
            (int)Marshal.OffsetOf<NativeHeicEncodedImagesInfo>(nameof(NativeHeicEncodedImagesInfo.SecondaryWidth)) != 20 ||
            Marshal.SizeOf<NativeGainMapMetadataV1>() != 176 ||
            (int)Marshal.OffsetOf<NativeGainMapMetadataV1>(nameof(NativeGainMapMetadataV1.GainMapMin)) != 16 ||
            (int)Marshal.OffsetOf<NativeGainMapMetadataV1>(nameof(NativeGainMapMetadataV1.AppleMakerNote33)) != 160 ||
            Marshal.SizeOf<NativeHdrGainMapConversionRequestV1>() != 696 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.SourceRange)) != 48 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.SourceSha256)) != 88 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.StableIdentity)) != 184 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionRequestV1>(nameof(NativeHdrGainMapConversionRequestV1.Relationship)) != 632 ||
            Marshal.SizeOf<NativeHdrGainMapConversionResultV1>() != 1288 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.GainMapRange)) != 40 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.OutputSha256)) != 56 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.HdrCapacityMin)) != 120 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.GainMapMin)) != 136 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.OffsetHdr)) != 232 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.TransactionToken)) != 256 ||
            (int)Marshal.OffsetOf<NativeHdrGainMapConversionResultV1>(nameof(NativeHdrGainMapConversionResultV1.StagingPath)) != 264 ||
            Marshal.SizeOf<NativeGainMapItemFacts>() != 112 ||
            (int)Marshal.OffsetOf<NativeGainMapItemFacts>(nameof(NativeGainMapItemFacts.FileRange)) != 32 ||
            (int)Marshal.OffsetOf<NativeGainMapItemFacts>(nameof(NativeGainMapItemFacts.Relationship)) != 48 ||
            Marshal.SizeOf<NativeAuxiliaryItemFacts>() != 2208 ||
            (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>(nameof(NativeAuxiliaryItemFacts.Codec)) != 104 ||
            (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>(nameof(NativeAuxiliaryItemFacts.Sha256)) != 112 ||
            (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>(nameof(NativeAuxiliaryItemFacts.ItemType)) != 400 ||
            (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>(nameof(NativeAuxiliaryItemFacts.GraphFlags)) != 408 ||
            (int)Marshal.OffsetOf<NativeAuxiliaryItemFacts>(nameof(NativeAuxiliaryItemFacts.DependencyCount)) != 412 ||
            Marshal.SizeOf<NativePreservationCarrierFacts>() != 464 ||
            Marshal.SizeOf<NativeSourceMediaFacts>() != 21872 ||
            (int)Marshal.OffsetOf<NativeSourceMediaFacts>(nameof(NativeSourceMediaFacts.GainMap)) != 128 ||
            (int)Marshal.OffsetOf<NativeSourceMediaFacts>(nameof(NativeSourceMediaFacts.Timing)) != 240 ||
            (int)Marshal.OffsetOf<NativeSourceMediaFacts>(nameof(NativeSourceMediaFacts.PrimarySha256)) != 416 ||
            (int)Marshal.OffsetOf<NativeSourceMediaFacts>(nameof(NativeSourceMediaFacts.SecondarySha256)) != 448 ||
            (int)Marshal.OffsetOf<NativeSourceMediaFacts>(nameof(NativeSourceMediaFacts.HasSecondarySource)) != 480 ||
            (int)Marshal.OffsetOf<NativeSourceMediaFacts>(nameof(NativeSourceMediaFacts.AuxiliaryCount)) != 484 ||
            (int)Marshal.OffsetOf<NativeSourceMediaFacts>(nameof(NativeSourceMediaFacts.PreservationCarrierCount)) != 18152 ||
            Marshal.SizeOf<NativeVideoPreservationRequestV1>() != 16 ||
            Marshal.SizeOf<NativeVideoPreservationResultV1>() != 96 ||
            (int)Marshal.OffsetOf<NativeVideoPreservationResultV1>(nameof(NativeVideoPreservationResultV1.SourceSha256)) != 32 ||
            Marshal.SizeOf<NativeVideoBackendDiagnostics>() != 208 ||
            Marshal.SizeOf<NativeVideoBackendDiagnosticsV2>() != 216 ||
            (int)Marshal.OffsetOf<NativeVideoBackendDiagnosticsV2>(nameof(NativeVideoBackendDiagnosticsV2.SelectedAdapterLuid)) != 208 ||
            (int)Marshal.OffsetOf<NativeVideoBackendDiagnostics>(nameof(NativeVideoBackendDiagnostics.SelectedEncoder)) != 16 ||
            (int)Marshal.OffsetOf<NativeVideoBackendDiagnostics>(nameof(NativeVideoBackendDiagnostics.FallbackReason)) != 80 ||
            Marshal.SizeOf<NativePreservationObservation>() != 844 ||
            Marshal.SizeOf<NativePreservationVerdict>() != 264 ||
            Marshal.SizeOf<NativeImageOrientationObservationV1>() != 32 ||
            (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.Status)) != 8 ||
            (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.ClockwiseRotationDegrees)) != 12 ||
            (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.Reflection)) != 16 ||
            (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.RotationEvidence)) != 20 ||
            (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.ReflectionEvidence)) != 24 ||
            (int)Marshal.OffsetOf<NativeImageOrientationObservationV1>(nameof(NativeImageOrientationObservationV1.Reserved0)) != 28)
        {
            throw new InvalidOperationException("Managed Native facts layout does not match ABI v12.");
        }
    }

    internal sealed record ImageOrientationAttempt(NativeImageOrientationObservationV1? Observation,Exception? Failure);
    internal static async Task<NativeImageOrientationObservationV1> ObserveImageOrientationAsync(string imagePath,
        ImageContainer container,CancellationToken cancellationToken=default,bool allowUnknown=false)
    {
        var attempt=await TryObserveImageOrientationAsync(imagePath,container,cancellationToken,allowUnknown).ConfigureAwait(false);
        if(attempt.Failure is { } failure)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Observation!.Value;
    }

    internal static Task<ImageOrientationAttempt> TryObserveImageOrientationAsync(
        string imagePath,
        ImageContainer container,
        CancellationToken cancellationToken = default,
        bool allowUnknown = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        if (container is not (ImageContainer.Jpeg or ImageContainer.Heic))
            throw new ArgumentOutOfRangeException(nameof(container), "Image orientation observation requires a supported final image container.");


        return Task.Run(() =>
        {
            if(cancellationToken.IsCancellationRequested)return new ImageOrientationAttempt(null,new OperationCanceledException(cancellationToken));
            using var context = NativeContext.Create(cancellationToken);
            var observation = new NativeImageOrientationObservationV1
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeImageOrientationObservationV1>()),
                ApiVersion = 1
            };
            NativeResult result = NativeMethods.ObserveImageOrientationV1(
                context.Handle, imagePath, (int)container, ref observation);
            if(result!=NativeResult.Ok)return new ImageOrientationAttempt(null,context.CreateFailure(result));

            if (allowUnknown && observation.StructSize >= Marshal.SizeOf<NativeImageOrientationObservationV1>() &&
                observation.ApiVersion == 1 && observation.Status == NativeImageOrientationStatus.Unknown &&
                observation.ClockwiseRotationDegrees == 0 && observation.Reflection == NativeImageOrientationReflection.None &&
                observation.RotationEvidence == NativeImageOrientationEvidence.Unknown &&
                observation.ReflectionEvidence == NativeImageOrientationEvidence.Unknown && observation.Reserved0 == 0)
                return new ImageOrientationAttempt(observation,null);

            if (observation.StructSize < Marshal.SizeOf<NativeImageOrientationObservationV1>() ||
                observation.ApiVersion != 1 ||
                observation.Status != NativeImageOrientationStatus.Verified ||
                observation.ClockwiseRotationDegrees is not (0 or 90 or 180 or 270) ||
                observation.Reflection is not (NativeImageOrientationReflection.None or NativeImageOrientationReflection.Horizontal) ||
                observation.RotationEvidence != NativeImageOrientationEvidence.Verified ||
                observation.ReflectionEvidence != NativeImageOrientationEvidence.Verified ||
                observation.Reserved0 != 0)
            {
                return new ImageOrientationAttempt(null,new InvalidDataException("Native could not establish an unambiguous final image orientation."));
            }
            return new ImageOrientationAttempt(observation,null);
        }, CancellationToken.None);
    }

    internal sealed record GainMapMetadataAttempt(NativeGainMapMetadataV1? Metadata, Exception? Failure);
    internal static async Task<NativeGainMapMetadataV1> InspectGainMapMetadataAsync(string primaryImagePath,
        string? materializedGainMapPath = null, CancellationToken cancellationToken = default)
    {
        var attempt = await TryInspectGainMapMetadataAsync(primaryImagePath, materializedGainMapPath, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Metadata!.Value;
    }
    internal static Task<GainMapMetadataAttempt> TryInspectGainMapMetadataAsync(string primaryImagePath,
        string? materializedGainMapPath = null, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested) return new GainMapMetadataAttempt(null, new OperationCanceledException(cancellationToken));
            using var primary = SourceReadAttempt.Open(primaryImagePath);
            if (!primary.Succeeded) return new GainMapMetadataAttempt(null, new IOException($"Cannot read GainMap owner (system error {primary.Error})."));
            using var gainmap = materializedGainMapPath == null ? null : SourceReadAttempt.Open(materializedGainMapPath);
            if (gainmap is { Succeeded: false }) return new GainMapMetadataAttempt(null, new IOException($"Cannot read materialized GainMap (system error {gainmap.Error})."));
            using var context = NativeContext.Create(cancellationToken);
            var metadata = new NativeGainMapMetadataV1 { StructSize = checked((uint)Marshal.SizeOf<NativeGainMapMetadataV1>()), ApiVersion = 1 };
            NativeResult result = NativeMethods.InspectGainMapMetadataV1(context.Handle, primaryImagePath, materializedGainMapPath, ref metadata);
            if (result != NativeResult.Ok) return new GainMapMetadataAttempt(null, context.CreateFailure(result));
            if (cancellationToken.IsCancellationRequested) return new GainMapMetadataAttempt(null, new OperationCanceledException(cancellationToken));
            if (metadata.Kind is not (1 or 2))
                return new GainMapMetadataAttempt(null, new InvalidDataException("Native GainMap metadata inspector returned an unknown metadata kind."));
            return new GainMapMetadataAttempt(metadata, null);
        }, CancellationToken.None);
    }

    private static void RequireCompleteHeifFileInventory(NativeContext context,in NativeSourceMediaFacts facts)
    {
        if(facts.PrimaryImage.Container != (int)ImageContainer.Heic)return;
        var info=new NativeRuntimeInfoData { StructSize=(uint)Marshal.SizeOf<NativeRuntimeInfoData>() };
        context.ThrowIfFailed(NativeMethods.GetRuntimeInfo(context.Handle,ref info));
        ValidateHeifFileInventoryCapability(info.Capabilities);
    }

    internal static void ValidateHeifFileInventoryCapability(ulong capabilities)
    {
        if((capabilities&NativeRuntime.HeifOriginalFileResourceCapability)==0)
            throw new SourceInspectionException(SourceInspectionFailureCategory.Unsupported,SourceInspectionStage.Container,
                NativeRuntime.HeifOriginalFileResourceCapability,"The loaded Native runtime cannot prove complete HEIF Original file resource inventory.");
    }

    public static Task<SourceMediaFacts> InspectMediaAsync(
        string primaryPath, string? secondaryPath = null, CancellationToken cancellationToken = default)
    {
        // Keep the strict API's synchronous argument/path preflight behavior.
        var inspection = InspectMediaCoreAsync(primaryPath, secondaryPath, cancellationToken, discovery: false);
        return ReadFactsAsync(inspection);

        static async Task<SourceMediaFacts> ReadFactsAsync(Task<SourceInspectionResult> pending)
            => (await pending.ConfigureAwait(false)).Facts!;
    }

    internal static Task<SourceInspectionResult> InspectMediaForDiscoveryAsync(
        string primaryPath, string? secondaryPath = null, CancellationToken cancellationToken = default)
        => InspectMediaCoreAsync(primaryPath, secondaryPath, cancellationToken, discovery: true);

    private static Task<SourceInspectionResult> InspectMediaCoreAsync(
        string primaryPath,
        string? secondaryPath,
        CancellationToken cancellationToken, bool discovery)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(primaryPath);
        if (discovery && (string.IsNullOrWhiteSpace(primaryPath) || secondaryPath is not null && string.IsNullOrWhiteSpace(secondaryPath)))
            return Task.FromResult(SourceInspectionResult.Rejected(new(SourceInspectionFailureCategory.Io,
                SourceInspectionStage.Read, NativeRuntime.FoundationCapability, "The selected media path is empty.")));
        if (!discovery) PreflightInspectionPath(primaryPath, "Primary");
        if (secondaryPath is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!discovery) PreflightInspectionPath(secondaryPath, "Secondary");
        }

        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            unsafe
            {
                var nativeFacts = new NativeSourceMediaFacts
                {
                    StructSize = checked((uint)sizeof(NativeSourceMediaFacts)),
                    PrimaryImage = new NativeImageItemFacts { StructSize = checked((uint)sizeof(NativeImageItemFacts)) },
                    MotionVideo = new NativeVideoItemFacts { StructSize = checked((uint)sizeof(NativeVideoItemFacts)) },
                    GainMap = new NativeGainMapItemFacts { StructSize = checked((uint)sizeof(NativeGainMapItemFacts)) },
                    Timing = new NativeTimingFacts { StructSize = checked((uint)sizeof(NativeTimingFacts)) }
                };

                Span<NativeConfirmedResidue> residuesBuf = stackalloc NativeConfirmedResidue[64];
                fixed (NativeConfirmedResidue* pResidues = residuesBuf)
                {
                    for (int i = 0; i < residuesBuf.Length; i++)
                    {
                        pResidues[i].StructSize = checked((uint)sizeof(NativeConfirmedResidue));
                    }

                    NativeResult res = NativeMethods.InspectMediaWithResidues(
                        ctx.Handle,
                        primaryPath,
                        secondaryPath,
                        ref nativeFacts,
                        pResidues,
                        (nuint)residuesBuf.Length,
                        out nuint outResiduesCount);
                    if (discovery && (res is NativeResult.InvalidArgument or NativeResult.Unsupported) &&
                        ctx.ReadInspectionFailure() is { } failure)
                        return SourceInspectionResult.Rejected(failure);
                    ctx.ThrowIfFailed(res);

                    if (discovery && nativeFacts.PrimaryImage.Container == (int)ImageContainer.Heic)
                    {
                        var runtime = new NativeRuntimeInfoData { StructSize = (uint)Marshal.SizeOf<NativeRuntimeInfoData>() };
                        ctx.ThrowIfFailed(NativeMethods.GetRuntimeInfo(ctx.Handle, ref runtime));
                        if ((runtime.Capabilities & NativeRuntime.HeifOriginalFileResourceCapability) == 0)
                            return SourceInspectionResult.Rejected(new(SourceInspectionFailureCategory.Unsupported,
                                SourceInspectionStage.Container, NativeRuntime.HeifOriginalFileResourceCapability,
                                "The loaded Native runtime cannot prove complete HEIF Original file resource inventory."));
                    }
                    else RequireCompleteHeifFileInventory(ctx,nativeFacts);

                    var residuesList = new List<ConfirmedProtocolResidue>();
                    int count = Math.Min((int)outResiduesCount, residuesBuf.Length);
                    for (int i = 0; i < count; i++)
                    {
                        string resId = ReadFixedUtf8String(pResidues[i].ResidueId, 64);
                        string selector = ReadFixedUtf8String(pResidues[i].Selector, 128);
                        string semantic = ReadFixedUtf8String(pResidues[i].ExpectedSemantic, 64);
                        string fingerprint = ReadFixedUtf8String(pResidues[i].ExpectedFingerprint, 64);

                        residuesList.Add(new ConfirmedProtocolResidue
                        {
                            Id = resId,
                            OwnerProtocol = (SourceProtocol)pResidues[i].OwnerProtocol,
                            ArtifactRole = (MediaArtifactKind)pResidues[i].ArtifactRole,
                            StructureKind = (ResidueStructureKind)pResidues[i].StructureKind,
                            Selector = selector,
                            ExpectedSemantic = string.IsNullOrEmpty(semantic) ? null : semantic,
                            ExpectedFingerprint = string.IsNullOrEmpty(fingerprint) ? null : fingerprint,
                            CoordinateSpace = (CoordinateSpace)pResidues[i].CoordinateSpace,
                            RemovalMode = (ResidueRemovalMode)pResidues[i].RemovalMode,
                            RequiredAfterExtraction = pResidues[i].RequiredAfterExtraction != 0
                        });
                    }

                    return SourceInspectionResult.Accepted(MapFromNativeFacts(nativeFacts, residuesList));
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Inspects the source and keeps the issuing Native context alive inside an
    /// opaque, single-use extraction plan. The returned facts are diagnostic
    /// data; extraction authority remains in the plan handle.
    /// </summary>
    public static async Task<InspectedSource> InspectMediaWithPlanAsync(
        string primaryPath,
        string? secondaryPath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PreflightInspectionPath(primaryPath, "Primary");
        if (secondaryPath is not null) PreflightInspectionPath(secondaryPath, "Secondary");
        var attempt = await TryInspectMediaWithPlanAsync(primaryPath, secondaryPath, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Source!;
    }

    internal static Task<InspectionPlanAttempt> TryInspectMediaWithPlanAsync(
        string primaryPath,
        string? secondaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new InspectionPlanAttempt(null, new OperationCanceledException(cancellationToken)));
        ArgumentNullException.ThrowIfNull(primaryPath);

        return Task.Run<InspectionPlanAttempt>(() =>
        {
            NativeContext ctx = NativeContext.Create(cancellationToken);
            try
            {
                unsafe
                {
                    var nativeFacts = new NativeSourceMediaFacts
                    {
                        StructSize = checked((uint)sizeof(NativeSourceMediaFacts)),
                        PrimaryImage = new NativeImageItemFacts { StructSize = checked((uint)sizeof(NativeImageItemFacts)) },
                        MotionVideo = new NativeVideoItemFacts { StructSize = checked((uint)sizeof(NativeVideoItemFacts)) },
                        GainMap = new NativeGainMapItemFacts { StructSize = checked((uint)sizeof(NativeGainMapItemFacts)) },
                        Timing = new NativeTimingFacts { StructSize = checked((uint)sizeof(NativeTimingFacts)) }
                    };

                    Span<NativeConfirmedResidue> residuesBuf = stackalloc NativeConfirmedResidue[64];
                    fixed (NativeConfirmedResidue* pResidues = residuesBuf)
                    {
                        for (int i = 0; i < residuesBuf.Length; i++)
                        {
                            pResidues[i].StructSize = checked((uint)sizeof(NativeConfirmedResidue));
                        }

                        NativeResult res = NativeMethods.InspectMediaWithPlan(
                            ctx.Handle,
                            primaryPath,
                            secondaryPath,
                            ref nativeFacts,
                            out nint nativePlan,
                            pResidues,
                            (nuint)residuesBuf.Length,
                            out nuint outResiduesCount,
                            out ulong planGeneration);
                        if (res != NativeResult.Ok)
                        {
                            Exception error = res == NativeResult.Cancelled || cancellationToken.IsCancellationRequested
                                ? new OperationCanceledException(ctx.GetLastError() ?? "Native inspection cancelled.", cancellationToken)
                                : ctx.ReadInspectionFailure()?.ToException() ??
                                  ctx.CreateFailure(res);
                            ctx.Dispose();
                            return new InspectionPlanAttempt(null, error);
                        }

                        RequireCompleteHeifFileInventory(ctx,nativeFacts);

                        var residuesList = new List<ConfirmedProtocolResidue>();
                        int count = Math.Min((int)outResiduesCount, residuesBuf.Length);
                        for (int i = 0; i < count; i++)
                        {
                            residuesList.Add(new ConfirmedProtocolResidue
                            {
                                Id = ReadFixedUtf8String(pResidues[i].ResidueId, 64),
                                OwnerProtocol = (SourceProtocol)pResidues[i].OwnerProtocol,
                                ArtifactRole = (MediaArtifactKind)pResidues[i].ArtifactRole,
                                StructureKind = (ResidueStructureKind)pResidues[i].StructureKind,
                                Selector = ReadFixedUtf8String(pResidues[i].Selector, 128),
                                ExpectedSemantic = EmptyToNull(ReadFixedUtf8String(pResidues[i].ExpectedSemantic, 64)),
                                ExpectedFingerprint = EmptyToNull(ReadFixedUtf8String(pResidues[i].ExpectedFingerprint, 64)),
                                CoordinateSpace = (CoordinateSpace)pResidues[i].CoordinateSpace,
                                RemovalMode = (ResidueRemovalMode)pResidues[i].RemovalMode,
                                RequiredAfterExtraction = pResidues[i].RequiredAfterExtraction != 0
                            });
                        }

                        SourceMediaFacts facts = MapFromNativeFacts(nativeFacts, residuesList);
                        return new InspectionPlanAttempt(new InspectedSource(facts, new ExtractionPlan(ctx, nativePlan, planGeneration, facts)), null);
                    }
                }
            }
            catch
            {
                ctx.Dispose();
                throw;
            }
        }, CancellationToken.None);
    }

    internal static async Task<InspectedSource> InspectComponentWithPlanAsync(
        uint component,
        string primaryPath,
        string? secondaryPath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PreflightInspectionPath(primaryPath, "Primary");
        if (secondaryPath is not null) PreflightInspectionPath(secondaryPath, "Secondary");
        var attempt = await TryInspectComponentWithPlanAsync(component, primaryPath, secondaryPath, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Source!;
    }

    internal static Task<InspectionPlanAttempt> TryInspectComponentWithPlanAsync(
        uint component,
        string primaryPath,
        string? secondaryPath = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new InspectionPlanAttempt(null, new OperationCanceledException(cancellationToken)));
        ArgumentNullException.ThrowIfNull(primaryPath);

        return Task.Run<InspectionPlanAttempt>(() =>
        {
            NativeContext ctx = NativeContext.Create(cancellationToken);
            try
            {
                unsafe
                {
                    var nativeFacts = new NativeSourceMediaFacts
                    {
                        StructSize = checked((uint)sizeof(NativeSourceMediaFacts)),
                        PrimaryImage = new NativeImageItemFacts { StructSize = checked((uint)sizeof(NativeImageItemFacts)) },
                        MotionVideo = new NativeVideoItemFacts { StructSize = checked((uint)sizeof(NativeVideoItemFacts)) },
                        GainMap = new NativeGainMapItemFacts { StructSize = checked((uint)sizeof(NativeGainMapItemFacts)) },
                        Timing = new NativeTimingFacts { StructSize = checked((uint)sizeof(NativeTimingFacts)) }
                    };

                    Span<NativeConfirmedResidue> residuesBuf = stackalloc NativeConfirmedResidue[64];
                    fixed (NativeConfirmedResidue* pResidues = residuesBuf)
                    {
                        for (int i = 0; i < residuesBuf.Length; i++)
                        {
                            pResidues[i].StructSize = checked((uint)sizeof(NativeConfirmedResidue));
                        }

                        NativeResult res = NativeMethods.InspectComponentWithPlan(
                            ctx.Handle,
                            component,
                            primaryPath,
                            secondaryPath,
                            ref nativeFacts,
                            out nint nativePlan,
                            pResidues,
                            (nuint)residuesBuf.Length,
                            out nuint outResiduesCount,
                            out ulong planGeneration);
                        if (res != NativeResult.Ok)
                        {
                            Exception error = res == NativeResult.Cancelled || cancellationToken.IsCancellationRequested
                                ? new OperationCanceledException(ctx.GetLastError() ?? "Native inspection cancelled.", cancellationToken)
                                : ctx.ReadInspectionFailure()?.ToException() ??
                                  ctx.CreateFailure(res);
                            ctx.Dispose();
                            return new InspectionPlanAttempt(null, error);
                        }

                        RequireCompleteHeifFileInventory(ctx,nativeFacts);

                        var residuesList = new List<ConfirmedProtocolResidue>();
                        int count = Math.Min((int)outResiduesCount, residuesBuf.Length);
                        for (int i = 0; i < count; i++)
                        {
                            residuesList.Add(new ConfirmedProtocolResidue
                            {
                                Id = ReadFixedUtf8String(pResidues[i].ResidueId, 64),
                                OwnerProtocol = (SourceProtocol)pResidues[i].OwnerProtocol,
                                ArtifactRole = (MediaArtifactKind)pResidues[i].ArtifactRole,
                                StructureKind = (ResidueStructureKind)pResidues[i].StructureKind,
                                Selector = ReadFixedUtf8String(pResidues[i].Selector, 128),
                                ExpectedSemantic = EmptyToNull(ReadFixedUtf8String(pResidues[i].ExpectedSemantic, 64)),
                                ExpectedFingerprint = EmptyToNull(ReadFixedUtf8String(pResidues[i].ExpectedFingerprint, 64)),
                                CoordinateSpace = (CoordinateSpace)pResidues[i].CoordinateSpace,
                                RemovalMode = (ResidueRemovalMode)pResidues[i].RemovalMode,
                                RequiredAfterExtraction = pResidues[i].RequiredAfterExtraction != 0
                            });
                        }

                        SourceMediaFacts facts = MapFromNativeFacts(nativeFacts, residuesList);
                        return new InspectionPlanAttempt(new InspectedSource(facts, new ExtractionPlan(ctx, nativePlan, planGeneration, facts)), null);
                    }
                }
            }
            catch
            {
                ctx.Dispose();
                throw;
            }
        }, CancellationToken.None);
    }

    private static string? EmptyToNull(string value) => string.IsNullOrEmpty(value) ? null : value;

    private static void PreflightInspectionPath(string path, string role)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw CreateInspectionIoFailure($"{role} media path is empty or whitespace.");
        }

        try
        {
            // Resolve only to validate path syntax. Keep the caller's path for
            // the ABI call so preflight cannot change alias semantics.
            _ = Path.GetFullPath(path);
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1,
                options: FileOptions.SequentialScan);
            _ = stream.ReadByte();
        }
        catch (ArgumentException ex)
        {
            throw CreateInspectionIoFailure($"{role} media path is invalid.", ex);
        }
        catch (NotSupportedException ex)
        {
            throw CreateInspectionIoFailure($"{role} media path is invalid.", ex);
        }
        catch (FileNotFoundException ex)
        {
            throw CreateInspectionIoFailure($"{role} media path is missing or unreadable.", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw CreateInspectionIoFailure($"{role} media path is missing or unreadable.", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw CreateInspectionIoFailure($"{role} media path is missing or unreadable.", ex);
        }
        catch (IOException ex)
        {
            throw CreateInspectionIoFailure($"{role} media path is missing or unreadable.", ex);
        }
    }

    private static SourceInspectionException CreateInspectionIoFailure(
        string reason,
        Exception? innerException = null) =>
        innerException is null
            ? new SourceInspectionException(
                SourceInspectionFailureCategory.Io,
                SourceInspectionStage.Read,
                NativeRuntime.FoundationCapability,
                reason)
            : new SourceInspectionException(
                SourceInspectionFailureCategory.Io,
                SourceInspectionStage.Read,
                NativeRuntime.FoundationCapability,
                reason,
                innerException);
}
