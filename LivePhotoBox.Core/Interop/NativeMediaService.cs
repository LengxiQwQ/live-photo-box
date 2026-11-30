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

/// <summary>
/// Thin control plane service that invokes LivePhotoBox.Native execution plane media operations.
/// </summary>
public static class NativeMediaService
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
            (int)Marshal.OffsetOf<NativeVideoBackendDiagnostics>(nameof(NativeVideoBackendDiagnostics.SelectedEncoder)) != 16 ||
            (int)Marshal.OffsetOf<NativeVideoBackendDiagnostics>(nameof(NativeVideoBackendDiagnostics.FallbackReason)) != 80 ||
            Marshal.SizeOf<NativePreservationObservation>() != 844 ||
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

    internal static Task<NativeHdrGainMapConversionTransaction> StageHeicGainMapToJpegUltraHdrAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        CancellationToken cancellationToken = default) =>
        StageBoundHdrGainMapAsync(sourcePath, outputPath, binding, expectedFileSize, quality,
            hdrOutputPolicy, ImageHdrGainMapTargetSemantic.JpegIsoGainMap, cancellationToken);

    internal static Task<NativeHdrGainMapConversionTransaction> StageJpegGainMapToHeicAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        CancellationToken cancellationToken = default) =>
        StageBoundHdrGainMapAsync(sourcePath, outputPath, binding, expectedFileSize, quality,
            hdrOutputPolicy, ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary, cancellationToken);

    private static async Task<NativeHdrGainMapConversionTransaction> StageBoundHdrGainMapAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        ImageHdrGainMapTargetSemantic targetSemantic,
        CancellationToken cancellationToken)
    {
        var attempt = await TryStageBoundHdrGainMapAsync(sourcePath, outputPath, binding, expectedFileSize, quality,
            hdrOutputPolicy, targetSemantic, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Transaction!;
    }

    internal sealed record HdrStageAttempt(NativeHdrGainMapConversionTransaction? Transaction, Exception? Failure);

    internal static Task<HdrStageAttempt> TryStageBoundHdrGainMapAsync(
        string sourcePath,
        string outputPath,
        ImageHdrGainMapSourceBinding binding,
        long expectedFileSize,
        int quality,
        HdrOutputPolicy hdrOutputPolicy,
        ImageHdrGainMapTargetSemantic targetSemantic,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(binding);

        if (expectedFileSize <= 0 || quality is < 1 or > 100)
            return Task.FromResult(new HdrStageAttempt(null, new InvalidDataException("HDR/GainMap conversion requires a positive source size and quality in [1,100].")));
        if ((targetSemantic == ImageHdrGainMapTargetSemantic.JpegIsoGainMap && binding.SourceContainer != ImageContainer.Heic) ||
            (targetSemantic == ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary && binding.SourceContainer != ImageContainer.Jpeg) ||
            targetSemantic is not ImageHdrGainMapTargetSemantic.JpegIsoGainMap and
                not ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary)
            return Task.FromResult(new HdrStageAttempt(null, new InvalidDataException("The bound GainMap source and target semantic pair is unsupported.")));
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(new HdrStageAttempt(null, new OperationCanceledException(cancellationToken)));

        return Task.Run<HdrStageAttempt>(() =>
        {
            byte[] sourceHash = ParseRequiredSha256(binding.SourceSha256, "source");
            byte[] primaryHash = ParseRequiredSha256(binding.PrimaryImageSha256, "primary image");
            byte[] gainMapHash = ParseRequiredSha256(binding.GainMapSha256, "GainMap");
            var request = new NativeHdrGainMapConversionRequestV1
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHdrGainMapConversionRequestV1>()),
                ApiVersion = 1,
                SourceContainer = (int)binding.SourceContainer,
                TargetSemantic = (int)targetSemantic,
                Quality = quality,
                HdrOutputPolicy = (int)hdrOutputPolicy,
                ItemId = binding.ItemId,
                AuxiliaryIndex = binding.AuxiliaryIndex,
                Representation = (int)binding.Representation,
                Ownership = (int)binding.Ownership,
                OwnerArtifactRole = (int)binding.OwnerArtifactRole,
                SourceRange = new NativeMediaRange
                {
                    Offset = checked((ulong)binding.ByteOffset),
                    Length = checked((ulong)binding.ByteLength)
                },
                ExpectedVolumeSerial = binding.SourceFileIdentity.VolumeSerialNumber,
                ExpectedLinkCount = binding.SourceFileIdentity.LinkCount,
                ExpectedFileIndex = binding.SourceFileIdentity.FileIndex,
                ExpectedFileSize = checked((ulong)expectedFileSize)
            };

            unsafe
            {
                byte* sourceHashBuffer = request.SourceSha256;
                byte* primaryHashBuffer = request.PrimarySha256;
                byte* gainMapHashBuffer = request.GainMapSha256;
                byte* stableIdentityBuffer = request.StableIdentity;
                byte* inspectedStableIdentityBuffer = request.InspectedStableIdentity;
                byte* semanticBuffer = request.Semantic;
                byte* ownerIdentityBuffer = request.OwnerIdentity;
                byte* inspectedOwnerIdentityBuffer = request.InspectedOwnerIdentity;
                byte* relationshipBuffer = request.Relationship;
                sourceHash.CopyTo(new Span<byte>(sourceHashBuffer, 32));
                primaryHash.CopyTo(new Span<byte>(primaryHashBuffer, 32));
                gainMapHash.CopyTo(new Span<byte>(gainMapHashBuffer, 32));
                CopyStrictUtf8(stableIdentityBuffer, binding.StableIdentity, 96);
                CopyStrictUtf8(inspectedStableIdentityBuffer, binding.InspectedStableIdentity, 96);
                CopyStrictUtf8(semanticBuffer, binding.Semantic, 64);
                CopyStrictUtf8(ownerIdentityBuffer, binding.OwnerIdentity, 96);
                CopyStrictUtf8(inspectedOwnerIdentityBuffer, binding.InspectedOwnerIdentity, 96);
                CopyStrictUtf8(relationshipBuffer, binding.Relationship, 64);
            }

            var context = NativeContext.Create(cancellationToken);
            var result = new NativeHdrGainMapConversionResultV1
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHdrGainMapConversionResultV1>()),
                ApiVersion = 1
            };
            try
            {
                NativeResult nativeResult = NativeMethods.StageHdrGainMapV1(
                context.Handle, sourcePath, outputPath, ref request, ref result);
                if (nativeResult != NativeResult.Ok) { var failure = context.CreateFailure(nativeResult); context.Dispose(); return new(null, failure); }
                if (result.TransactionToken == 0)
                    { context.Dispose(); return new(null, new InvalidDataException("Native HDR/GainMap stage did not return an owned transaction token.")); }
                string stagingPath = result.GetStagingPath();
                if (!Path.IsPathFullyQualified(stagingPath))
                    { context.Dispose(); return new(null, new InvalidDataException("Native HDR/GainMap stage path is not absolute.")); }
                return new(new NativeHdrGainMapConversionTransaction(context, result, stagingPath), null);
            }
            catch
            {
                context.Dispose();
                throw;
            }
        }, CancellationToken.None);
    }

    private static byte[] ParseRequiredSha256(string value, string label)
    {
        byte[] bytes;
        try { bytes = Convert.FromHexString(value); }
        catch (FormatException ex) { throw new InvalidDataException($"Bound {label} SHA-256 is malformed.", ex); }
        if (bytes.Length != 32) throw new InvalidDataException($"Bound {label} SHA-256 is not 32 bytes.");
        return bytes;
    }

    private static unsafe void CopyStrictUtf8(byte* destination, string value, int capacity)
    {
        int count = Encoding.UTF8.GetByteCount(value);
        if (count >= capacity)
            throw new InvalidDataException("A bound UTF-8 GainMap identity exceeds its versioned Native ABI field.");
        int written = Encoding.UTF8.GetBytes(value.AsSpan(), new Span<byte>(destination, count));
        destination[written] = 0;
    }

    // R5 codec foundation only: Native encodes two HEVC image items. It does
    // not attach auxC/auxl or assign GainMap/vendor meaning; those remain the
    // project-owned structural writer's responsibility.
    internal static Task<NativeHeicEncodedImagesInfo> EncodeHeicPrimaryAndSecondaryJpegsAsync(
        string primaryJpegPath,
        string secondaryJpegPath,
        string outputHeicPath,
        int quality,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryJpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(secondaryJpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputHeicPath);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var context = NativeContext.Create(cancellationToken);
            var info = new NativeHeicEncodedImagesInfo
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHeicEncodedImagesInfo>())
            };
            NativeResult result = NativeMethods.EncodeHeicPrimaryAndSecondaryJpegs(
                context.Handle, primaryJpegPath, secondaryJpegPath, outputHeicPath, quality, ref info);
            context.ThrowIfFailed(result);
            if (info.PrimaryItemId == 0 || info.SecondaryItemId == 0 || info.PrimaryItemId == info.SecondaryItemId)
            {
                throw new InvalidOperationException("Native HEIC two-image codec staging returned invalid item identities.");
            }
            return info;
        }, cancellationToken);
    }

    // Read-only codec evidence for the actual primary pixel surface. This does
    // not grant vendor or GainMap semantic authority to libheif.
    internal static Task<NativeHeicPrimaryDecodeInfo> DecodeHeicPrimaryAsync(
        string inputHeicPath,
        CancellationToken cancellationToken = default)
        => DecodeHeicPrimaryStrictAsync(inputHeicPath, cancellationToken);

    private static async Task<NativeHeicPrimaryDecodeInfo> DecodeHeicPrimaryStrictAsync(
        string inputHeicPath, CancellationToken cancellationToken)
    {
        var attempt = await TryDecodeHeicPrimaryAsync(inputHeicPath, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Info;
    }

    internal sealed record HeicPrimaryDecodeAttempt(NativeHeicPrimaryDecodeInfo Info, Exception? Failure);

    internal static Task<HeicPrimaryDecodeAttempt> TryDecodeHeicPrimaryAsync(
        string inputHeicPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputHeicPath);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(new HeicPrimaryDecodeAttempt(default, new OperationCanceledException(cancellationToken)));
        return Task.Run(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return new HeicPrimaryDecodeAttempt(default, new OperationCanceledException(cancellationToken));
            using var context = NativeContext.Create(cancellationToken);
            var info = new NativeHeicPrimaryDecodeInfo
            {
                StructSize = checked((uint)Marshal.SizeOf<NativeHeicPrimaryDecodeInfo>())
            };
            NativeResult result = NativeMethods.DecodeHeicPrimaryImage(context.Handle, inputHeicPath, ref info);
            if (result != NativeResult.Ok) return new HeicPrimaryDecodeAttempt(default, context.CreateFailure(result));
            if (info.PrimaryItemId == 0 || info.Width == 0 || info.Height == 0 ||
                info.SourceBitDepth == 0 || info.DecodedSignalBitDepth == 0 || info.DecodedStorageBitDepth == 0)
            {
                return new HeicPrimaryDecodeAttempt(default, new InvalidOperationException("Native HEIC primary decode returned incomplete pixel facts."));
            }
            return new HeicPrimaryDecodeAttempt(info, null);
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

        if (secondaryPath is not null)
        {

        }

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
                            var error = ctx.ReadInspectionFailure()?.ToException() ??
                                (Exception)new InvalidOperationException(ctx.GetLastError() ?? $"Native inspection failed ({res}).");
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

        if (secondaryPath is not null)
        {

        }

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
                            var error = ctx.ReadInspectionFailure()?.ToException() ??
                                (Exception)new InvalidOperationException(ctx.GetLastError() ?? $"Native inspection failed ({res}).");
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

    public static Task<bool> ConvertImageAsync(
        string inputImagePath,
        string outputImagePath,
        ImageContainer targetContainer,
        int quality,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult res = NativeMethods.ConvertImage(
                ctx.Handle,
                inputImagePath,
                outputImagePath,
                (int)targetContainer,
                quality,
                out int outReencoded);

            ctx.ThrowIfFailed(res);

            return outReencoded != 0;
        }, cancellationToken);
    }

    // Private producer binding for ImageConverter.  The staged-output record
    // uses the existing ABI data shape, populated by Native from the CREATE_NEW
    // handle.  Hash/length are then captured from a managed held handle only
    // after that registered file ID has been matched; no pathname-only claim
    // can become artifact ownership.
    internal static Task<NativeImageConversionAttempt> ConvertImageWithOutputEvidenceAsync(
        string inputImagePath,
        string outputImagePath,
        ImageContainer targetContainer,
        int quality,
        CancellationToken cancellationToken = default)
    {

        return Task.Run(() =>
        {
            if(cancellationToken.IsCancellationRequested)return new NativeImageConversionAttempt(false,null,null)
                {ResultCode=NativeResult.Cancelled,Diagnostic="Image operation cancelled."};
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult result = NativeMethods.ConvertImage(
                ctx.Handle,
                inputImagePath,
                outputImagePath,
                (int)targetContainer,
                quality,
                out int outReencoded);
            if (result != NativeResult.Ok)
                return new NativeImageConversionAttempt(false, null, null)
                { ResultCode = result, Diagnostic = ctx.GetLastError() };

            var evidence = TryCaptureRegisteredOutputEvidence(ctx, outputImagePath, MediaArtifactKind.PrimaryImage);
            return new NativeImageConversionAttempt(outReencoded != 0, evidence.Evidence, evidence.Failure);
        }, CancellationToken.None);
    }

    internal sealed record ImageExifRepairProbe(bool Supported, uint Changes, string? Diagnostic);

    // Expected file/capability limitations are data during discovery, not exceptions.
    internal static async Task<ImageExifRepairProbe> ProbeImageExifRepairAsync(string source, uint actions, CancellationToken token)
    {
        var attempt = await TryRepairImageExifAsync(source, null, actions, token).ConfigureAwait(false);
        if (attempt.Failure is NotSupportedException) return new(false, 0, attempt.Failure.Message);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return new(true, attempt.Changes, null);
    }

    internal sealed record ImageExifRepairAttempt(uint Changes, NativeRegisteredOutputEvidence? Evidence, Exception? Failure);

    internal static Task<ImageExifRepairAttempt> TryRepairImageExifAsync(string source, string? output, uint actions, CancellationToken token)
        => Task.Run<ImageExifRepairAttempt>(() =>
        {
            if (token.IsCancellationRequested) return new(0, null, new OperationCanceledException(token));
            using var context = NativeContext.Create(token);
            var result = NativeMethods.RepairImageExif(context.Handle, source, output, actions, out uint changed);
            if (result != NativeResult.Ok) return new(0, null, context.CreateFailure(result));
            var evidence = changed != 0 && output != null ? TryCaptureRegisteredOutputEvidence(context, output, MediaArtifactKind.PrimaryImage) : new RegisteredOutputAttempt(null, null);
            return new(changed, evidence.Evidence, evidence.Failure);
        }, CancellationToken.None);

    internal static async Task<(uint Changes, NativeRegisteredOutputEvidence? Evidence)> RepairImageExifAsync(
        string source, string? output, uint actions, CancellationToken token)
    {
        var attempt = await TryRepairImageExifAsync(source, output, actions, token).ConfigureAwait(false);
        if (attempt.Failure is { } failure)
        {
            if (failure is NotSupportedException) throw new InvalidOperationException(failure.Message, failure);
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        return (attempt.Changes, attempt.Evidence);
    }

    public static Task TransformJpegLosslesslyAsync(
        string inputImagePath,
        string outputImagePath,
        int transform,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult res = NativeMethods.TransformJpegLosslessly(
                ctx.Handle, inputImagePath, outputImagePath, transform);
            ctx.ThrowIfFailed(res);
        }, cancellationToken);
    }

    internal static Task<NativeImageConversionAttempt> TransformJpegLosslesslyWithOutputEvidenceAsync(
        string inputImagePath,
        string outputImagePath,
        int transform,
        CancellationToken cancellationToken = default, bool allowReencode = false)
    {

        return Task.Run(() =>
        {
            if(cancellationToken.IsCancellationRequested)return new NativeImageConversionAttempt(false,null,null)
                {ResultCode=NativeResult.Cancelled,Diagnostic="Image operation cancelled."};
            using var ctx = NativeContext.Create(cancellationToken);
            int encoded = 0;
            NativeResult result = allowReencode && transform == 7
                ? NativeMethods.NormalizeJpegCompatible(ctx.Handle, inputImagePath, outputImagePath, out encoded)
                : NativeMethods.TransformJpegLosslessly(ctx.Handle, inputImagePath, outputImagePath, transform);
            if (result != NativeResult.Ok)
                return new NativeImageConversionAttempt(false, null, null)
                { ResultCode = result, Diagnostic = ctx.GetLastError() };

            var evidence = TryCaptureRegisteredOutputEvidence(ctx, outputImagePath, MediaArtifactKind.PrimaryImage);
            return new NativeImageConversionAttempt(encoded != 0, evidence.Evidence, evidence.Failure);
        }, CancellationToken.None);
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
        bool keepVideoStabilizationEdges = false, bool requireAllIntra = false)
    {


        return Task.Run(() =>
        {
            using var ctx = NativeContext.Create(cancellationToken);
            unsafe
            {
                var native = new NativeVideoBackendDiagnostics
                {
                    StructSize = checked((uint)sizeof(NativeVideoBackendDiagnostics))
                };
                uint apiVersion = repairOrientation ? 2u : (requireAllIntra || (!repairOrientation && preservationPolicy != PreservationPolicy.Strict && keepVideoStabilizationEdges)) ? 3u : preservationPolicy == PreservationPolicy.Strict ? 1u : 3u;
                uint reserved = apiVersion == 3u
                    ? ((!repairOrientation && preservationPolicy != PreservationPolicy.Strict && keepVideoStabilizationEdges ? 1u : 0u) | (requireAllIntra ? 2u : 0u))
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
                NativeResult res = NativeMethods.TranscodeVideoV4(
                    ctx.Handle,
                    inputVideoPath,
                    outputVideoPath,
                    (int)targetContainer,
                    (int)targetCodec,
                    crf,
                    in preservationRequest, ref native, ref complete);
                var preservation = complete.Metadata;
                var diagnostics = ProjectVideoDiagnostics(
                    (VideoBackend)native.Backend,
                    (VideoHardwareMode)native.HardwareMode,
                    native.HardwareFallbackOccurred != 0,
                    ReadFixedUtf8(native.SelectedEncoder, 64),
                    ReadFixedUtf8(native.FallbackReason, 128));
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
                fields[3] is "iH10.10.9.18.9.L" or "iH10.10.9.18.9.F" or "iA10.10.9.18.9.L" or "iA10.10.9.18.9.F" &&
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

    internal static unsafe SourceMediaFacts MapFromNativeFacts(
        in NativeSourceMediaFacts native,
        IReadOnlyList<ConfirmedProtocolResidue>? confirmedResidues = null)
    {
        string? pairingId = null;
        fixed (byte* p = native.PairingIdentifier)
        {
            int len = 0;
            while (len < 128 && p[len] != 0) len++;
            if (len > 0)
            {
                pairingId = Encoding.UTF8.GetString(p, len);
            }
        }

        byte[] primarySha = new byte[32];
        fixed (byte* pSha = native.PrimarySha256)
        {
            fixed (byte* pDst = primarySha)
            {
                Buffer.MemoryCopy(pSha, pDst, 32, 32);
            }
        }
        string primaryShaHex = Convert.ToHexString(primarySha);

        string? secondaryShaHex = null;
        if (native.HasSecondarySource != 0)
        {
            byte[] secondarySha = new byte[32];
            fixed (byte* pSha = native.SecondarySha256)
            {
                fixed (byte* pDst = secondarySha)
                {
                    Buffer.MemoryCopy(pSha, pDst, 32, 32);
                }
            }
            secondaryShaHex = Convert.ToHexString(secondarySha);
        }

        if (native.AuxiliaryCount > NativeRuntime.MaxAuxiliaryItems)
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Unsupported,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                $"Native source facts contain {native.AuxiliaryCount} auxiliary items, exceeding the ABI capacity of {NativeRuntime.MaxAuxiliaryItems}.");
        }

        var auxiliaryItems = new List<AuxiliaryMediaFacts>();
        int auxiliaryCount = checked((int)native.AuxiliaryCount);
        if (auxiliaryCount > 0) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary0));
        if (auxiliaryCount > 1) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary1));
        if (auxiliaryCount > 2) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary2));
        if (auxiliaryCount > 3) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary3));
        if (auxiliaryCount > 4) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary4));
        if (auxiliaryCount > 5) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary5));
        if (auxiliaryCount > 6) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary6));
        if (auxiliaryCount > 7) auxiliaryItems.Add(MapAuxiliary(native.Auxiliary7));

        if (native.PreservationCarrierCount > NativeRuntime.MaxAuxiliaryItems)
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Unsupported,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                $"Native source facts contain {native.PreservationCarrierCount} preservation carriers, exceeding the ABI capacity of {NativeRuntime.MaxAuxiliaryItems}.");
        }

        var preservationCarriers = new List<PreservationCarrier>();
        int carrierCount = checked((int)native.PreservationCarrierCount);
        if (carrierCount > 0) preservationCarriers.Add(MapCarrier(native.Carrier0));
        if (carrierCount > 1) preservationCarriers.Add(MapCarrier(native.Carrier1));
        if (carrierCount > 2) preservationCarriers.Add(MapCarrier(native.Carrier2));
        if (carrierCount > 3) preservationCarriers.Add(MapCarrier(native.Carrier3));
        if (carrierCount > 4) preservationCarriers.Add(MapCarrier(native.Carrier4));
        if (carrierCount > 5) preservationCarriers.Add(MapCarrier(native.Carrier5));
        if (carrierCount > 6) preservationCarriers.Add(MapCarrier(native.Carrier6));
        if (carrierCount > 7) preservationCarriers.Add(MapCarrier(native.Carrier7));

        return new SourceMediaFacts
        {
            Protocol = (SourceProtocol)native.Protocol,
            PrimarySha256 = primaryShaHex,
            SecondarySha256 = secondaryShaHex,
            PrimaryImage = new ImageFacts
            {
                IsPresent = native.PrimaryImage.IsPresent != 0,
                Container = (ImageContainer)native.PrimaryImage.Container,
                Width = native.PrimaryImage.Width,
                Height = native.PrimaryImage.Height,
                ByteOffset = (long)native.PrimaryImage.FileRange.Offset,
                ByteLength = (long)native.PrimaryImage.FileRange.Length
            },
            MotionVideo = native.MotionVideo.IsPresent != 0 ? MapFromNativeVideoFacts(native.MotionVideo) : null,
            GainMap = native.GainMap.IsPresent != 0
                ? MapGainMap(native.GainMap, auxiliaryItems)
                : null,
            AuxiliaryItems = auxiliaryItems,
            Timing = new TimingFacts
            {
                CoverTimestampUs = native.Timing.CoverTimestampUs,
                PrimaryTimestampUs = native.Timing.PrimaryTimestampUs,
                CoverFrameIndex = native.Timing.CoverFrameIndex,
                TotalFrames = native.Timing.TotalFrames
            },
            ProtocolTailOffset = checked((long)native.ProtocolTailRange.Offset),
            ProtocolTailLength = checked((long)native.ProtocolTailRange.Length),
            PairingIdentifier = pairingId,
            ConfirmedResidues = confirmedResidues ?? Array.Empty<ConfirmedProtocolResidue>(),
            PreservationCarriers = preservationCarriers
        };
    }

    private static unsafe AuxiliaryMediaFacts MapAuxiliary(NativeAuxiliaryItemFacts native)
    {
        if (native.StructSize < (uint)sizeof(NativeAuxiliaryItemFacts))
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Ambiguous,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                "Native auxiliary item facts have an incompatible struct_size.");
        }
        string relationship = ReadFixedUtf8String(native.Relationship, 64);
        string stableIdentity = ReadFixedUtf8String(native.StableIdentity, 96);
        string ownerIdentity = ReadFixedUtf8String(native.OwnerIdentity, 96);
        string semantic = ReadFixedUtf8String(native.Semantic, 64);
        string itemType = ReadFixedUtf8String(native.ItemType, 8);
        string sha256 = ReadFixedSha256(native.Sha256);
        if (native.DependencyCount > NativeRuntime.MaxHeifDependencies)
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Unsupported,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                "Native HEIF auxiliary dependency count exceeds the supported graph capacity.");
        }

        var dependencies = new List<HeifDependencyFacts>((int)native.DependencyCount);
        for (int i = 0; i < native.DependencyCount; i++)
        {
            string dependencyType = ReadFixedUtf8String(native.DependencyItemTypes + (i * 8), 8);
            dependencies.Add(new HeifDependencyFacts
            {
                ItemId = native.DependencyItemIds[i],
                ItemType = dependencyType,
                ByteOffset = checked((long)native.DependencyOffsets[i]),
                ByteLength = checked((long)native.DependencyLengths[i])
            });
        }
        return new AuxiliaryMediaFacts
        {
            IsPresent = native.IsPresent != 0,
            Container = (ImageContainer)native.Container,
            Representation = (AuxiliaryRepresentation)native.Representation,
            Ownership = (AuxiliaryOwnership)native.Ownership,
            ItemId = native.ItemId,
            ByteOffset = checked((long)native.FileRange.Offset),
            ByteLength = checked((long)native.FileRange.Length),
            Relationship = relationship,
            StableIdentity = stableIdentity,
            Semantic = semantic,
            OwnerIdentity = ownerIdentity,
            Sha256 = sha256,
            Codec = (AuxiliaryCodec)native.Codec,
            SourceIndex = native.SourceIndex,
            ItemType = itemType,
            GraphComplete = (native.GraphFlags & 0x1u) != 0,
            Dependencies = dependencies
        };
    }

    private static unsafe PreservationCarrier MapCarrier(NativePreservationCarrierFacts native)
    {
        if (native.StructSize < (uint)sizeof(NativePreservationCarrierFacts))
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Ambiguous,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                "Native preservation carrier facts have an incompatible struct_size.");
        }

        string stableIdentity = ReadFixedUtf8String(native.StableIdentity, 96);
        string semantic = ReadFixedUtf8String(native.Semantic, 96);
        string ownerIdentity = ReadFixedUtf8String(native.OwnerIdentity, 96);
        string relationship = ReadFixedUtf8String(native.Relationship, 96);
        string sourceSha256 = ReadFixedSha256(native.Sha256);
        if (native.IsPresent == 0 || native.Kind == (int)PreservationCarrierKind.Unknown ||
            native.ArtifactRole < (int)MediaArtifactKind.PrimaryImage ||
            native.ArtifactRole > (int)MediaArtifactKind.SourceContainer ||
            native.SourceIndex is < 0 or > 1 || native.FileRange.Length == 0 ||
            string.IsNullOrWhiteSpace(stableIdentity) || string.IsNullOrWhiteSpace(semantic) ||
            string.IsNullOrWhiteSpace(ownerIdentity) || string.IsNullOrWhiteSpace(relationship) ||
            string.IsNullOrWhiteSpace(sourceSha256))
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Ambiguous,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                "Native preservation carrier facts are incomplete or inconsistent.");
        }

        return new PreservationCarrier
        {
            ArtifactRole = (MediaArtifactKind)native.ArtifactRole,
            StableIdentity = stableIdentity,
            Semantic = semantic,
            OwnerIdentity = ownerIdentity,
            Relationship = relationship,
            SourceSha256 = sourceSha256,
            Kind = (PreservationCarrierKind)native.Kind,
            SourceIndex = native.SourceIndex,
            SourceOffset = checked((long)native.FileRange.Offset),
            SourceLength = checked((long)native.FileRange.Length),
            ImageContainer = (ImageContainer)native.Container,
            Codec = (AuxiliaryCodec)native.Codec,
            Representation = AuxiliaryRepresentation.Embedded,
            Ownership = AuxiliaryOwnership.Primary,
            Outcome = PreservationOutcome.Preserved
        };
    }

    private static unsafe string ReadFixedSha256(byte* ptr)
    {
        bool allZero = true;
        for (int i = 0; i < 32; i++)
        {
            if (ptr[i] != 0) { allZero = false; break; }
        }
        return allZero ? string.Empty : Convert.ToHexString(new ReadOnlySpan<byte>(ptr, 32));
    }

    private static unsafe GainMapFacts MapGainMap(
        NativeGainMapItemFacts native,
        IReadOnlyList<AuxiliaryMediaFacts> auxiliaryItems)
    {
        if (native.StructSize < (uint)sizeof(NativeGainMapItemFacts) ||
            native.AuxiliaryIndex >= (uint)auxiliaryItems.Count)
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Ambiguous,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                "Native GainMap facts do not identify a unique auxiliary entry.");
        }

        var auxiliary = auxiliaryItems[(int)native.AuxiliaryIndex];
        string relationship;
        byte* pRelationship = native.Relationship;
        relationship = ReadFixedUtf8String(pRelationship, 64);

        if (!auxiliary.IsPresent ||
            auxiliary.Container != (ImageContainer)native.Container ||
            auxiliary.Representation != (AuxiliaryRepresentation)native.Representation ||
            auxiliary.Ownership != (AuxiliaryOwnership)native.Ownership ||
            native.OwnerArtifactRole != (native.Ownership == (int)AuxiliaryOwnership.Primary
                ? (int)MediaArtifactKind.PrimaryImage
                : (int)MediaArtifactKind.AuxiliaryItem) ||
            auxiliary.ItemId != native.ItemId ||
            auxiliary.ByteOffset != checked((long)native.FileRange.Offset) ||
            auxiliary.ByteLength != checked((long)native.FileRange.Length) ||
            !string.Equals(auxiliary.Relationship, relationship, StringComparison.Ordinal))
        {
            throw new SourceInspectionException(
                SourceInspectionFailureCategory.Ambiguous,
                SourceInspectionStage.Container,
                NativeRuntime.FoundationCapability,
                "Native GainMap facts are not bound to the referenced auxiliary entry.");
        }

        return new GainMapFacts
        {
            IsPresent = true,
            Container = (ImageContainer)native.Container,
            Representation = (AuxiliaryRepresentation)native.Representation,
            Ownership = (AuxiliaryOwnership)native.Ownership,
            OwnerArtifactRole = (MediaArtifactKind)native.OwnerArtifactRole,
            AuxiliaryIndex = native.AuxiliaryIndex,
            ItemId = native.ItemId,
            ByteOffset = checked((long)native.FileRange.Offset),
            ByteLength = checked((long)native.FileRange.Length),
            Relationship = relationship
        };
    }

    internal static unsafe string ReadFixedUtf8String(byte* ptr, int maxLen)
    {
        int len = 0;
        while (len < maxLen && ptr[len] != 0) len++;
        return len > 0 ? Encoding.UTF8.GetString(ptr, len) : string.Empty;
    }

    private static VideoFacts MapFromNativeVideoFacts(in NativeVideoItemFacts native)
    {
        return new VideoFacts
        {
            IsPresent = native.IsPresent != 0,
            Container = (VideoContainer)native.Container,
            Codec = (VideoCodec)native.Codec,
            Width = native.Width,
            Height = native.Height,
            RotationDegrees = native.RotationDegrees,
            DurationSeconds = native.DurationSeconds,
            Fps = native.Fps,
            HasAudio = native.HasAudio != 0,
            ByteOffset = (long)native.FileRange.Offset,
            ByteLength = (long)native.FileRange.Length,
            SourceIndex = native.SourceIndex
        };
    }

    internal static unsafe NativeSourceMediaFacts MapToNativeFacts(SourceMediaFacts facts)
    {
        AuxiliaryFactsValidator.Validate(facts);

        var native = new NativeSourceMediaFacts
        {
            StructSize = checked((uint)sizeof(NativeSourceMediaFacts)),
            Protocol = (int)facts.Protocol,
            PrimaryImage = new NativeImageItemFacts
            {
                StructSize = checked((uint)sizeof(NativeImageItemFacts)),
                IsPresent = facts.PrimaryImage.IsPresent ? 1 : 0,
                Container = (int)facts.PrimaryImage.Container,
                Width = facts.PrimaryImage.Width,
                Height = facts.PrimaryImage.Height,
                FileRange = new NativeMediaRange
                {
                    Offset = (ulong)facts.PrimaryImage.ByteOffset,
                    Length = (ulong)facts.PrimaryImage.ByteLength
                }
            }
        };

        if (string.IsNullOrWhiteSpace(facts.PrimarySha256))
        {
            throw new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                "Primary source snapshot SHA-256 is required and cannot be empty.");
        }

        byte[] primSha;
        try
        {
            primSha = Convert.FromHexString(facts.PrimarySha256.Trim());
        }
        catch (FormatException ex)
        {
            throw new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                $"Primary source snapshot SHA-256 is malformed: '{facts.PrimarySha256}'.",
                innerException: ex);
        }

        if (primSha.Length != 32)
        {
            throw new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                $"Primary source snapshot SHA-256 must be 32 bytes (64 hex characters), got {primSha.Length} bytes.");
        }

        bool primIsAllZero = true;
        for (int i = 0; i < 32; i++)
        {
            if (primSha[i] != 0) { primIsAllZero = false; break; }
        }
        if (primIsAllZero)
        {
            throw new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                "Primary source snapshot SHA-256 cannot be all zeroes.");
        }

        for (int i = 0; i < 32; i++)
        {
            native.PrimarySha256[i] = primSha[i];
        }

        bool requiresSecondary =
            facts.MotionVideo is { IsPresent: true, SourceIndex: 1 } ||
            facts.AuxiliaryItems.Any(item => item.IsPresent && item.SourceIndex == 1);
        if (requiresSecondary && string.IsNullOrWhiteSpace(facts.SecondarySha256))
        {
            throw new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                "Secondary source snapshot SHA-256 is required when an inspected relationship resides in secondary source.");
        }

        if (!string.IsNullOrWhiteSpace(facts.SecondarySha256))
        {
            byte[] secSha;
            try
            {
                secSha = Convert.FromHexString(facts.SecondarySha256.Trim());
            }
            catch (FormatException ex)
            {
                throw new LivePhotoBox.Media.Extraction.ExtractionException(
                    LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                    $"Secondary source snapshot SHA-256 is malformed: '{facts.SecondarySha256}'.",
                    innerException: ex);
            }

            if (secSha.Length != 32)
            {
                throw new LivePhotoBox.Media.Extraction.ExtractionException(
                    LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                    $"Secondary source snapshot SHA-256 must be 32 bytes (64 hex characters), got {secSha.Length} bytes.");
            }

            bool secIsAllZero = true;
            for (int i = 0; i < 32; i++)
            {
                if (secSha[i] != 0) { secIsAllZero = false; break; }
            }
            if (secIsAllZero)
            {
                throw new LivePhotoBox.Media.Extraction.ExtractionException(
                    LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                    "Secondary source snapshot SHA-256 cannot be all zeroes.");
            }

            native.HasSecondarySource = 1;
            for (int i = 0; i < 32; i++)
            {
                native.SecondarySha256[i] = secSha[i];
            }
        }

        if (!string.IsNullOrEmpty(facts.PairingIdentifier))
        {
            byte[] idBytes = Encoding.UTF8.GetBytes(facts.PairingIdentifier);
            int copyLen = Math.Min(idBytes.Length, 127);
            for (int i = 0; i < copyLen; i++)
            {
                native.PairingIdentifier[i] = idBytes[i];
            }
            native.PairingIdentifier[copyLen] = 0;
        }

        native.MotionVideo.StructSize = checked((uint)sizeof(NativeVideoItemFacts));
        if (facts.MotionVideo != null)
        {
            native.MotionVideo = new NativeVideoItemFacts
            {
                StructSize = checked((uint)sizeof(NativeVideoItemFacts)),
                IsPresent = facts.MotionVideo.IsPresent ? 1 : 0,
                Container = (int)facts.MotionVideo.Container,
                Codec = (int)facts.MotionVideo.Codec,
                Width = facts.MotionVideo.Width,
                Height = facts.MotionVideo.Height,
                RotationDegrees = facts.MotionVideo.RotationDegrees,
                DurationSeconds = facts.MotionVideo.DurationSeconds,
                Fps = facts.MotionVideo.Fps,
                HasAudio = facts.MotionVideo.HasAudio ? 1 : 0,
                FileRange = new NativeMediaRange
                {
                    Offset = (ulong)facts.MotionVideo.ByteOffset,
                    Length = (ulong)facts.MotionVideo.ByteLength
                },
                SourceIndex = facts.MotionVideo.SourceIndex
            };
        }

        native.GainMap.StructSize = checked((uint)sizeof(NativeGainMapItemFacts));
        if (facts.AuxiliaryItems.Count > NativeRuntime.MaxAuxiliaryItems)
        {
            throw new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                $"Auxiliary item count exceeds the native ABI capacity of {NativeRuntime.MaxAuxiliaryItems}.");
        }

        native.AuxiliaryCount = (uint)facts.AuxiliaryItems.Count;
        for (int i = 0; i < facts.AuxiliaryItems.Count; i++)
        {
            NativeAuxiliaryItemFacts auxiliary = MapToNativeAuxiliary(facts.AuxiliaryItems[i], i);
            switch (i)
            {
                case 0: native.Auxiliary0 = auxiliary; break;
                case 1: native.Auxiliary1 = auxiliary; break;
                case 2: native.Auxiliary2 = auxiliary; break;
                case 3: native.Auxiliary3 = auxiliary; break;
                case 4: native.Auxiliary4 = auxiliary; break;
                case 5: native.Auxiliary5 = auxiliary; break;
                case 6: native.Auxiliary6 = auxiliary; break;
                case 7: native.Auxiliary7 = auxiliary; break;
            }
        }

        if (facts.PreservationCarriers.Count > NativeRuntime.MaxAuxiliaryItems)
        {
            throw new LivePhotoBox.Media.Extraction.ExtractionException(
                LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                $"Preservation carrier count exceeds the native ABI capacity of {NativeRuntime.MaxAuxiliaryItems}.");
        }

        native.PreservationCarrierCount = (uint)facts.PreservationCarriers.Count;
        for (int i = 0; i < facts.PreservationCarriers.Count; i++)
        {
            NativePreservationCarrierFacts carrier = MapToNativeCarrier(facts.PreservationCarriers[i]);
            switch (i)
            {
                case 0: native.Carrier0 = carrier; break;
                case 1: native.Carrier1 = carrier; break;
                case 2: native.Carrier2 = carrier; break;
                case 3: native.Carrier3 = carrier; break;
                case 4: native.Carrier4 = carrier; break;
                case 5: native.Carrier5 = carrier; break;
                case 6: native.Carrier6 = carrier; break;
                case 7: native.Carrier7 = carrier; break;
            }
        }

        if (facts.GainMap != null)
        {
            if (!facts.GainMap.IsPresent ||
                facts.GainMap.AuxiliaryIndex >= (uint)facts.AuxiliaryItems.Count)
            {
                throw new LivePhotoBox.Media.Extraction.ExtractionException(
                    LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                    "GainMap facts must reference one unique auxiliary item.");
            }

            var auxiliary = facts.AuxiliaryItems[(int)facts.GainMap.AuxiliaryIndex];
            if (!IsGainMapBindingConsistent(facts.GainMap, auxiliary))
            {
                throw new LivePhotoBox.Media.Extraction.ExtractionException(
                    LivePhotoBox.Media.Extraction.ExtractionFailureCategory.InvalidFacts,
                    "GainMap facts do not match their referenced auxiliary item.");
            }

            native.GainMap = new NativeGainMapItemFacts
            {
                StructSize = checked((uint)sizeof(NativeGainMapItemFacts)),
                IsPresent = 1,
                Container = (int)facts.GainMap.Container,
                Representation = (int)facts.GainMap.Representation,
                Ownership = (int)facts.GainMap.Ownership,
                OwnerArtifactRole = (int)facts.GainMap.OwnerArtifactRole,
                AuxiliaryIndex = facts.GainMap.AuxiliaryIndex,
                ItemId = facts.GainMap.ItemId,
                FileRange = new NativeMediaRange
                {
                    Offset = (ulong)facts.GainMap.ByteOffset,
                    Length = (ulong)facts.GainMap.ByteLength
                }
            };
            byte* pRelationship = native.GainMap.Relationship;
            byte[] relationship = Encoding.UTF8.GetBytes(facts.GainMap.Relationship ?? string.Empty);
            int copyLength = Math.Min(relationship.Length, 63);
            for (int i = 0; i < copyLength; i++) pRelationship[i] = relationship[i];
            pRelationship[copyLength] = 0;
        }

        native.Timing = new NativeTimingFacts
        {
            StructSize = checked((uint)sizeof(NativeTimingFacts)),
            CoverTimestampUs = facts.Timing.CoverTimestampUs,
            PrimaryTimestampUs = facts.Timing.PrimaryTimestampUs,
            CoverFrameIndex = facts.Timing.CoverFrameIndex,
            TotalFrames = facts.Timing.TotalFrames
        };

        native.ProtocolTailRange = new NativeMediaRange
        {
            Offset = facts.ProtocolTailOffset < 0 ? 0UL : (ulong)facts.ProtocolTailOffset,
            Length = facts.ProtocolTailLength < 0 ? 0UL : (ulong)facts.ProtocolTailLength
        };

        return native;
    }

    private static unsafe NativeAuxiliaryItemFacts MapToNativeAuxiliary(AuxiliaryMediaFacts facts, int sourceIndex)
    {
        var native = new NativeAuxiliaryItemFacts
        {
            StructSize = checked((uint)sizeof(NativeAuxiliaryItemFacts)),
            IsPresent = facts.IsPresent ? 1 : 0,
            Container = (int)facts.Container,
            Representation = (int)facts.Representation,
            Ownership = (int)facts.Ownership,
            ItemId = facts.ItemId,
            FileRange = new NativeMediaRange
            {
                Offset = (ulong)facts.ByteOffset,
                Length = (ulong)facts.ByteLength
            },
            Codec = (int)facts.Codec,
            SourceIndex = facts.SourceIndex
        };
        byte* pRelationship = native.Relationship;
        byte[] relationship = Encoding.UTF8.GetBytes(facts.Relationship ?? string.Empty);
        int copyLength = Math.Min(relationship.Length, 63);
        for (int i = 0; i < copyLength; i++) pRelationship[i] = relationship[i];
        pRelationship[copyLength] = 0;

        byte[] stableIdentity = Encoding.UTF8.GetBytes(facts.StableIdentity);
        byte* pStable = native.StableIdentity;
        copyLength = Math.Min(stableIdentity.Length, 95);
        for (int i = 0; i < copyLength; i++) pStable[i] = stableIdentity[i];
        pStable[copyLength] = 0;

        byte[] ownerIdentity = Encoding.UTF8.GetBytes(facts.OwnerIdentity);
        byte* pOwner = native.OwnerIdentity;
        copyLength = Math.Min(ownerIdentity.Length, 95);
        for (int i = 0; i < copyLength; i++) pOwner[i] = ownerIdentity[i];
        pOwner[copyLength] = 0;

        byte[] semantic = Encoding.UTF8.GetBytes(facts.Semantic);
        byte* pSemantic = native.Semantic;
        copyLength = Math.Min(semantic.Length, 63);
        for (int i = 0; i < copyLength; i++) pSemantic[i] = semantic[i];
        pSemantic[copyLength] = 0;

        byte[] sha = Convert.FromHexString(facts.Sha256);
        if (sha.Length != 32) throw new ArgumentException("Auxiliary SHA-256 must be 32 bytes.", nameof(facts));
        for (int i = 0; i < 32; i++) native.Sha256[i] = sha[i];
        CopyUtf8(native.ItemType, facts.ItemType ?? string.Empty, 8);
        if (facts.Dependencies.Count > NativeRuntime.MaxHeifDependencies)
        {
            throw new ArgumentException(
                $"HEIF dependency count exceeds the native ABI capacity of {NativeRuntime.MaxHeifDependencies}.",
                nameof(facts));
        }
        native.GraphFlags = facts.GraphComplete ? 0x1u : 0u;
        native.DependencyCount = (uint)facts.Dependencies.Count;
        for (int i = 0; i < facts.Dependencies.Count; i++)
        {
            HeifDependencyFacts dependency = facts.Dependencies[i];
            if (dependency.ItemId == 0 || dependency.ByteOffset < 0 || dependency.ByteLength <= 0)
            {
                throw new ArgumentException("HEIF dependencies must have positive item ids and ranges.", nameof(facts));
            }
            native.DependencyItemIds[i] = dependency.ItemId;
            native.DependencyOffsets[i] = (ulong)dependency.ByteOffset;
            native.DependencyLengths[i] = (ulong)dependency.ByteLength;
            CopyUtf8(native.DependencyItemTypes + (i * 8), dependency.ItemType ?? string.Empty, 8);
        }
        return native;
    }

    private static unsafe NativePreservationCarrierFacts MapToNativeCarrier(PreservationCarrier carrier)
    {
        var native = new NativePreservationCarrierFacts
        {
            StructSize = checked((uint)sizeof(NativePreservationCarrierFacts)),
            IsPresent = 1,
            Kind = (int)carrier.Kind,
            SourceIndex = carrier.SourceIndex,
            ArtifactRole = (int)carrier.ArtifactRole,
            Container = (int)carrier.ImageContainer,
            Codec = (int)carrier.Codec,
            FileRange = new NativeMediaRange
            {
                Offset = (ulong)carrier.SourceOffset,
                Length = (ulong)carrier.SourceLength
            }
        };

        CopyUtf8(native.StableIdentity, carrier.StableIdentity, 96);
        CopyUtf8(native.OwnerIdentity, carrier.OwnerIdentity, 96);
        CopyUtf8(native.Relationship, carrier.Relationship, 96);
        CopyUtf8(native.Semantic, carrier.Semantic, 96);
        if (!string.IsNullOrWhiteSpace(carrier.SourceSha256))
        {
            byte[] sha = Convert.FromHexString(carrier.SourceSha256);
            if (sha.Length != 32) throw new ArgumentException("Preservation carrier SHA-256 must be 32 bytes.", nameof(carrier));
            for (int i = 0; i < 32; i++) native.Sha256[i] = sha[i];
        }
        return native;
    }

    private static unsafe void CopyUtf8(byte* destination, string value, int capacity)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        int copyLength = Math.Min(bytes.Length, capacity - 1);
        for (int i = 0; i < copyLength; i++) destination[i] = bytes[i];
        destination[copyLength] = 0;
    }

    private static bool IsGainMapBindingConsistent(GainMapFacts gainMap, AuxiliaryMediaFacts auxiliary)
        => auxiliary.IsPresent &&
           gainMap.OwnerArtifactRole == (gainMap.Ownership == AuxiliaryOwnership.Primary
               ? MediaArtifactKind.PrimaryImage
               : MediaArtifactKind.AuxiliaryItem) &&
           auxiliary.Container == gainMap.Container &&
           auxiliary.Representation == gainMap.Representation &&
           auxiliary.Ownership == gainMap.Ownership &&
           auxiliary.ItemId == gainMap.ItemId &&
           auxiliary.ByteOffset == gainMap.ByteOffset &&
           auxiliary.ByteLength == gainMap.ByteLength &&
           string.Equals(auxiliary.Relationship, gainMap.Relationship, StringComparison.Ordinal);

    public static Task ReassembleJpegGainMapAsync(
        string primaryJpegPath,
        string gainmapJpegPath,
        string outputPath,
        string expectedGainMapSha256,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ReassembleJpegGainMapWithOutputEvidenceAsync(
            primaryJpegPath,
            gainmapJpegPath,
            outputPath,
            expectedGainMapSha256,
            cancellationToken);
    }

    internal static async Task<NativeRegisteredOutputEvidence> ReassembleJpegGainMapWithOutputEvidenceAsync(
        string primaryJpegPath,
        string gainmapJpegPath,
        string outputPath,
        string expectedGainMapSha256,
        CancellationToken cancellationToken = default)
    {
        var attempt = await TryReassembleJpegGainMapAsync(primaryJpegPath, gainmapJpegPath, outputPath,
            expectedGainMapSha256, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Evidence!;
    }

    internal static Task<RegisteredOutputAttempt> TryReassembleJpegGainMapAsync(
        string primaryJpegPath, string gainmapJpegPath, string outputPath,
        string expectedGainMapSha256, CancellationToken cancellationToken = default)
    {
        return Task.Run<RegisteredOutputAttempt>(() =>
        {
            if (cancellationToken.IsCancellationRequested) return new(null, new OperationCanceledException(cancellationToken));
            using var ctx = NativeContext.Create(cancellationToken);
            NativeResult res = NativeMethods.lpb_reassemble_jpeg_gainmap(
                ctx.Handle,
                primaryJpegPath,
                gainmapJpegPath,
                outputPath,
                expectedGainMapSha256);
            if (res != NativeResult.Ok) return new(null, ctx.CreateFailure(res));
            return TryCaptureRegisteredOutputEvidence(ctx, outputPath, MediaArtifactKind.PrimaryImage);
        }, CancellationToken.None);
    }

    internal sealed record PreservationObservationAttempt(PreservationObservation? Observation,Exception? Failure);

    public static async Task<PreservationObservation> CapturePreservationObservationAsync(string mediaPath,
        SourceProtocol protocol,ImageContainer container,CancellationToken cancellationToken=default)
    {
        var attempt=await TryCapturePreservationObservationAsync(mediaPath,protocol,container,cancellationToken).ConfigureAwait(false);
        if(attempt.Failure is { } failure)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Observation!;
    }

    internal static Task<PreservationObservationAttempt> TryCapturePreservationObservationAsync(string mediaPath,
        SourceProtocol protocol,ImageContainer container,CancellationToken cancellationToken=default)
        => Task.Run(() =>
        {
            if(cancellationToken.IsCancellationRequested)return new PreservationObservationAttempt(null,new OperationCanceledException(cancellationToken));
            if(!File.Exists(mediaPath))return new PreservationObservationAttempt(null,new FileNotFoundException("Preservation target media file not found.",mediaPath));
            using var ctx=NativeContext.Create(cancellationToken);
            var native=new NativePreservationObservation { StructSize=checked((uint)Marshal.SizeOf<NativePreservationObservation>()) };
            NativeResult result=NativeMethods.lpb_capture_preservation_observation(ctx.Handle,mediaPath,(int)protocol,(int)container,ref native);
            return result==NativeResult.Ok ? new PreservationObservationAttempt(PreservationObservation.FromNative(in native),null)
                : new PreservationObservationAttempt(null,ctx.CreateFailure(result));
        },CancellationToken.None);

    internal static IReadOnlyList<NativePreservationVerdict> VerifyPreservation(
        PreservationObservation preImage,
        PreservationObservation postImage,
        PreservationObservation? preVideo,
        PreservationObservation? postVideo,
        SourceProtocol protocol,
        DetachedGainMapVerificationState detachedGainMapState,
        out bool allPassed,
        CancellationToken cancellationToken = default, bool strict = true)
    {
        ArgumentNullException.ThrowIfNull(preImage);
        ArgumentNullException.ThrowIfNull(postImage);
        if(cancellationToken.IsCancellationRequested)
        {
            allPassed=false;
            if(strict)throw new OperationCanceledException(cancellationToken);
            return Array.Empty<NativePreservationVerdict>();
        }

        using var ctx = NativeContext.Create(cancellationToken);
        var preNative = new NativePreservationObservation();
        preImage.ToNative(ref preNative);

        var postNative = new NativePreservationObservation();
        postImage.ToNative(ref postNative);

        if (preVideo != null)
        {
            preNative.Flags |= 0x00000080u; // LPB_POBS_HAS_VIDEO_MDAT
            preNative.VideoMdatSha256 = preVideo.VideoMdatSha256 ?? "";
        }

        if (postVideo != null)
        {
            postNative.Flags |= 0x00000080u; // LPB_POBS_HAS_VIDEO_MDAT
            postNative.VideoMdatSha256 = postVideo.VideoMdatSha256 ?? "";
        }

        var verdicts = new NativePreservationVerdict[16];
        NativeResult res = NativeMethods.lpb_verify_preservation(
            ctx.Handle,
            ref preNative,
            ref postNative,
            (int)protocol,
            (uint)detachedGainMapState,
            verdicts,
            (nuint)verdicts.Length,
            out nuint outCount,
            out byte outOverallPassed);

        if(res!=NativeResult.Ok)
        {
            allPassed=false;
            if(strict)ctx.ThrowIfFailed(res);
            return Array.Empty<NativePreservationVerdict>();
        }
        allPassed = outOverallPassed != 0;

        int count = Math.Min((int)outCount, verdicts.Length);
        var result = new NativePreservationVerdict[count];
        Array.Copy(verdicts, result, count);
        return result;
    }
}
