using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Media;

/// <summary>
/// Reference pipeline orchestrator:
/// Inspect -> Extract -> Clean -> Convert -> NeutralMediaBundle.
/// </summary>
public sealed partial class NeutralMediaService : INeutralMediaService
{
    private readonly ISourceInspector _inspector;
    private readonly ISourceExtractor _extractor;
    private readonly ISourceProtocolCleaner _cleaner;
    private readonly IImageConverter _imageConverter;
    private readonly IVideoConverter _videoConverter;
    private readonly LivePhotoBox.Services.NeutralPreparationSessionCache? _sessionCache;

    internal NeutralMediaService(LivePhotoBox.Services.NeutralPreparationSessionCache sessionCache) : this()
        => _sessionCache = sessionCache;

    public NeutralMediaService(
        ISourceInspector? inspector = null,
        ISourceExtractor? extractor = null,
        ISourceProtocolCleaner? cleaner = null,
        IImageConverter? imageConverter = null,
        IVideoConverter? videoConverter = null)
    {
        _inspector = inspector ?? new SourceInspector();
        _extractor = extractor ?? new SourceExtractor();
        _cleaner = cleaner ?? new SourceProtocolCleaner();
        _imageConverter = imageConverter ?? new ImageConverter();
        _videoConverter = videoConverter ?? new VideoConverter();
    }

    public async Task<NeutralMediaBundle> CreateNeutralBundleAsync(
        string primaryPath, string? secondaryPath, IMediaWorkspace workspace,
        MediaFormatRequirement? requirement = null,
        PreservationPolicy preservationPolicy = PreservationPolicy.BestEffort,
        CancellationToken cancellationToken = default)
    {
        var attempt = await TryCreateNeutralBundleAsync(primaryPath, secondaryPath, workspace,
            requirement, preservationPolicy, cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Bundle!;
    }

    internal async Task<NeutralPreparationAttempt> TryCreateNeutralBundleAsync(
        string primaryPath,
        string? secondaryPath,
        IMediaWorkspace workspace,
        MediaFormatRequirement? requirement = null,
        PreservationPolicy preservationPolicy = PreservationPolicy.BestEffort,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(primaryPath);
        ArgumentNullException.ThrowIfNull(workspace);
        if(requirement?.UnspecifiedImageOrientationHandling is not (null or UnspecifiedImageOrientationHandling.Reject or UnspecifiedImageOrientationHandling.UseStoredPixels))
            throw new ArgumentOutOfRangeException(nameof(requirement));

        ImageExecutionRecord? imageExecution = null;
        ImageOrientationResolutionEvidence? orientationResolution=null;
        var videoExecutions = new List<VideoExecutionRecord>();
        ProductOperationStage diagnosticStage = ProductOperationStage.Inspection;
        NeutralPreparationExecution SnapshotExecution() => new()
        {
            Image = imageExecution,
            OrientationResolution=orientationResolution,
            Videos = videoExecutions.ToArray()
        };
        var recoveryMedia = new List<MediaArtifact>();
        NeutralPreparationAttempt Refused(Exception failure)
        {
            if (failure is not OperationCanceledException)
            {
                LivePhotoBox.Services.LogService.Warn(
                    $"中性管线在阶段 {diagnosticStage} 中止 ({Path.GetFileName(primaryPath)}): {failure.Message}");
            }
            var execution = SnapshotExecution();
            NeutralPreparationDiagnostics.Attach(failure, diagnosticStage, execution);
            return new(null, failure, diagnosticStage, execution) { RecoveryMedia = recoveryMedia.ToArray() };
        }
        try
        {
        if (cancellationToken.IsCancellationRequested)
            return Refused(new OperationCanceledException(cancellationToken));

        // 1. Inspect
        InspectionPlanAttempt inspection;
        if (_inspector is SourceInspector)
            inspection = await NativeMediaService.TryInspectMediaWithPlanAsync(primaryPath, secondaryPath, cancellationToken).ConfigureAwait(false);
        else
            inspection = new(await _inspector.InspectWithPlanAsync(primaryPath, secondaryPath, cancellationToken).ConfigureAwait(false), null);
        if (!inspection.Succeeded) return Refused(inspection.Failure!);
        using InspectedSource inspected = inspection.Source!;
        SourceMediaFacts facts = inspected.Facts;

        // 2. Extract
        diagnosticStage = ProductOperationStage.Extraction;
        var extraction = _extractor is SourceExtractor concreteExtractor
            ? await concreteExtractor.TryExtractAsync(inspected.ExtractionPlan,primaryPath,secondaryPath,workspace,cancellationToken).ConfigureAwait(false)
            : new ExtractionProductAttempt(await _extractor.ExtractAsync(inspected.ExtractionPlan,primaryPath,secondaryPath,workspace,cancellationToken).ConfigureAwait(false),null);
        if (!extraction.Succeeded) return Refused(extraction.Failure!);
        ExtractedMediaBundle extracted = extraction.Bundle!;
        // Extraction transfers this authority to the bundle owner; the cleaner
        // borrows it. End its retained NativeContext lease on every exit, before
        // disposing the inspected source that owns the context itself.
        using CleanupPlan? cleanupAuthority = extracted.CleanupPlan;


        // 3. Clean source Live/Motion Photo protocol
        diagnosticStage = ProductOperationStage.Cleaning;
        ProtocolCleanResult cleanResult = await _cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
            ExtractionPlan = inspected.ExtractionPlan,
            PreservationPolicy = preservationPolicy
        }, workspace, cancellationToken).ConfigureAwait(false);

        if (!cleanResult.Success || cleanResult.CleanedImage == null)
        {
            if (cleanResult.FailureCategory == CleanerFailureCategory.Cancelled || cancellationToken.IsCancellationRequested)
                return Refused(new OperationCanceledException(cancellationToken));
            return Refused(new InvalidOperationException($"Failed to clean source protocol: {cleanResult.ErrorMessage}"));
        }

        MediaArtifact finalImage = cleanResult.CleanedImage;
        recoveryMedia.Add(finalImage);
        if (cleanResult.CleanedVideo is { } recoveredVideo) recoveryMedia.Add(recoveredVideo);
        MediaArtifact? compoundOrdinaryRecords = null;
        if (finalImage.CompoundPrimary is not null && requirement is { ImageContainer: not ImageContainer.Unknown } &&
            (preservationPolicy == PreservationPolicy.BestEffort || requirement.ImageContainer != finalImage.ImageContainer))
        {
            if (preservationPolicy != PreservationPolicy.BestEffort)
                return Refused(new NotSupportedException("The opaque source-prefix lineage cannot authorize cross-container image conversion."));
            using var compoundSourceLease = new NeutralArtifactReadLeaseSet();
            if (compoundSourceLease.TryPin(finalImage) is { } compoundLeaseFailure) return Refused(compoundLeaseFailure);
            var compoundInspection = finalImage.CompoundPrimary.TryInspect(finalImage.Path, cancellationToken);
            if (compoundInspection.Failure is { } compoundFailure) return Refused(compoundFailure);
            var obs = compoundInspection.Observation;
            string recordsPath = workspace.AllocateFilePath("compound-prefix-records", ".bin");
            var materialization = finalImage.CompoundPrimary.TryMaterializeOpaqueRecords(finalImage.Path, recordsPath, cancellationToken);
            if (materialization.Failure is { } materializationFailure) return Refused(materializationFailure);
            compoundOrdinaryRecords = materialization.Artifact!;
            string slicedPath = workspace.AllocateFilePath("known-primary", ".jpg");
            if (obs.KnownLength > long.MaxValue) return Refused(new InvalidDataException("Known primary extent exceeds the supported file range."));
            long knownLength = (long)obs.KnownLength;
            using var src = SourceReadAttempt.Open(finalImage.Path);
            if (!src.Succeeded) return Refused(new IOException($"Cannot retain compound primary (system error {src.Error})."));
            var created = TransactionStreamWriteAttempt.TryCreate(slicedPath);
            if (created.Failure is { } creationFailure) return Refused(creationFailure);
            using var dst = created.Stream!;
            if (!WindowsFileIdentity.TryCapture(dst.SafeFileHandle, out var fileIdentity, out int identityError))
                return Refused(new IOException($"Cannot identify owned primary output (system error {identityError})."));
            if (MediaFileHashAttempt.CopyHeldFileTo(src.Handle, dst, cancellationToken, prefixLength: knownLength) is { } copyFailure)
                return Refused(copyFailure);
            var slicedHash = MediaFileHashAttempt.ComputeHeld(dst.SafeFileHandle, knownLength, cancellationToken);
            if (slicedHash.Failure is { } hashFailure) return Refused(hashFailure);
            string sha = slicedHash.Sha256!;
            WorkspaceOwnershipRegistry.RegisterCreatedFile(slicedPath, fileIdentity!, checked((long)obs.KnownLength), sha, "sliced-known-primary");
            finalImage = finalImage with
            {
                Path = slicedPath,
                ByteLength = checked((long)obs.KnownLength),
                Sha256 = sha,
                FileIdentity = fileIdentity,
                CompoundPrimary = null
            };
        }
        MediaArtifact? finalVideo = cleanResult.CleanedVideo;
        VideoConversionResult? explicitVideoPreparation = null;
        // A caller may explicitly compose two ordinary media files. Inspector
        // deliberately does not manufacture a source-live pairing for them.
        // Prepare that independently validated companion through the existing
        // Native media path, without changing source protocol/cleanup authority.
        if (finalVideo is null && secondaryPath is not null && facts.Protocol == SourceProtocol.NonLive)
        {
            diagnosticStage = ProductOperationStage.VideoConversion;
            if (facts.PairingIdentifier is not null || facts.MotionVideo is not null ||
                facts.SecondarySha256 is not { Length: 64 })
                return Refused(new InvalidDataException("Explicit media preparation requires an inspected non-live companion identity."));
            if (await VerifyProductSourceAsync(workspace, secondaryPath, facts.SecondarySha256, cancellationToken).ConfigureAwait(false) is { } companionSourceFailure)
                return Refused(companionSourceFailure);
            using var companionRead = SourceReadAttempt.Open(secondaryPath);
            if (!companionRead.Succeeded || !companionRead.TryGetLength(out long companionLength, out _))
                return Refused(new IOException($"Cannot retain the explicit companion (system error {companionRead.Error})."));
            var companionProbe = await ProbeProductVideoAsync(secondaryPath, cancellationToken).ConfigureAwait(false);
            if (!companionProbe.Succeeded)
            {
                if (companionProbe.Result == NativeResult.Unsupported ||
                    companionProbe.Diagnostic?.StartsWith("Unsupported:", StringComparison.Ordinal) == true)
                    return Refused(new NotSupportedException(companionProbe.Diagnostic ?? "Unsupported companion video."));
                return Refused(new InvalidDataException(companionProbe.Diagnostic ?? "Companion video probe failed."));
            }
            VideoFacts companionFacts = companionProbe.Facts!;
            if (!companionFacts.IsPresent || companionFacts.Container == VideoContainer.Unknown ||
                companionFacts.Codec == VideoCodec.Unknown)
                return Refused(new InvalidDataException("Explicit companion is not a supported, independently valid video."));
            explicitVideoPreparation = await ConvertProductVideoAsync(new VideoConversionRequest
            {
                SourceArtifact = new MediaArtifact
                {
                    Path = secondaryPath, Kind = MediaArtifactKind.MotionVideo,
                    VideoContainer = companionFacts.Container, VideoCodec = companionFacts.Codec,
                    Sha256 = facts.SecondarySha256, ByteLength = companionLength
                },
                TargetContainer = requirement?.VideoContainer is VideoContainer.Mp4 or VideoContainer.Mov
                    ? requirement.VideoContainer : companionFacts.Container,
                TargetCodec = requirement?.VideoCodec is VideoCodec.H264 or VideoCodec.Hevc && requirement.VideoCodec != companionFacts.Codec
                    ? requirement.VideoCodec
                    : companionFacts.RotationDegrees != 0 || companionFacts.Reflection != 0 || companionFacts.HasDisplayAperture
                        ? companionFacts.Codec : VideoCodec.Copy,
                TargetDirectory = workspace.RootDirectory, PreservationPolicy = preservationPolicy,
                KeepVideoStabilizationEdges = requirement?.KeepVideoStabilizationEdges ?? false,
                RequireAllIntra = requirement?.RequireAllIntra ?? false,
                PreferHardwareAcceleration = requirement?.PreferHardwareAcceleration ?? false,
                TrustedSourceFacts = new VideoConversionSourceFacts
                {
                    Container = companionFacts.Container, Codec = companionFacts.Codec,
                    HasAudio = companionFacts.HasAudio, RotationDegrees = companionFacts.RotationDegrees,
                    DurationSeconds = companionFacts.DurationSeconds
                }
            }, cancellationToken).ConfigureAwait(false);
            videoExecutions.Add(explicitVideoPreparation.ExecutionRecord);
            if (!explicitVideoPreparation.Success || explicitVideoPreparation.OutputArtifact is null)
                return Refused(new InvalidOperationException("Explicit companion preparation failed: " + explicitVideoPreparation.ErrorMessage));
            finalVideo = explicitVideoPreparation.OutputArtifact;
            if (await VerifyProductSourceAsync(workspace, secondaryPath, facts.SecondarySha256, cancellationToken).ConfigureAwait(false) is { } preparedSourceFailure)
                return Refused(preparedSourceFailure);
        }
        using var finalReadLeases = new NeutralArtifactReadLeaseSet();
        if (finalReadLeases.TryPin(finalImage) is { } imageLeaseFailure) return Refused(imageLeaseFailure);
        if (finalReadLeases.TryPin(finalVideo) is { } videoLeaseFailure) return Refused(videoLeaseFailure);
        if (finalReadLeases.TryPin(cleanResult.CleanedGainMap) is { } gainMapLeaseFailure) return Refused(gainMapLeaseFailure);
        foreach (AuxiliaryMediaDescriptor item in cleanResult.AuxiliaryMedia.Count > 0
            ? cleanResult.AuxiliaryMedia : extracted.AuxiliaryMedia)
            if (finalReadLeases.TryPin(item.MaterializedArtifact) is { } auxiliaryLeaseFailure) return Refused(auxiliaryLeaseFailure);
        foreach(var carrier in cleanResult.PreservationCarriers.Count>0
            ?cleanResult.PreservationCarriers:extracted.PreservationCarriers)
            if (finalReadLeases.TryPin(carrier.MaterializedArtifact) is { } carrierLeaseFailure) return Refused(carrierLeaseFailure);

        // A cleaned JPEG and verified GainMap bytes are first tested as a
        // possible compound neutral image. Only the final Native Inspector
        // can establish that representation. If the authoritative Inspector
        // reports the appended bytes as ambiguous, retain the already-clean,
        // independently inspected primary and carry the same GainMap as a
        // detached semantic artifact.
        bool gainMapEmbeddedInPrimary = false;
        diagnosticStage = ProductOperationStage.Inspection;
        var primaryInspection = await TryInspectPrimaryAsync(finalImage, cancellationToken).ConfigureAwait(false);
        if (primaryInspection.Failure is { } primaryInspectionFailure) return Refused(primaryInspectionFailure);
        SourceMediaFacts neutralInputFacts = primaryInspection.Facts!;
        gainMapEmbeddedInPrimary = neutralInputFacts.GainMap is { IsPresent: true };
        if (cleanResult.CleanedGainMap != null
            && finalImage.ImageContainer == ImageContainer.Jpeg && !gainMapEmbeddedInPrimary)
        {
            if (!IsVerifiedNeutralPrimary(neutralInputFacts))
                return Refused(new InvalidDataException("Cleaned primary is not a verified neutral image before auxiliary representation selection."));

            MediaArtifact cleanedPrimary = finalImage;
            var reassembly = await TryReassembleJpegGainMapAsync(
                finalImage, cleanResult.CleanedGainMap, cleanResult.GainMapExpectedSha256,
                workspace, cancellationToken)
                .ConfigureAwait(false);
            if (reassembly.Failure is { } reassemblyFailure) return Refused(reassemblyFailure);
            MediaArtifact reassembledCandidate = reassembly.Artifact!;
            if (finalReadLeases.TryPin(reassembledCandidate) is { } reassembledLeaseFailure) return Refused(reassembledLeaseFailure);

            var candidateInspection = await TryInspectPrimaryAsync(reassembledCandidate, cancellationToken).ConfigureAwait(false);
            if (candidateInspection.Failure is null)
            {
                SourceMediaFacts candidateFacts = candidateInspection.Facts!;
                if (IsVerifiedNeutralPrimary(candidateFacts) && candidateFacts.GainMap is { IsPresent: true })
                {
                    finalImage = reassembledCandidate;
                    neutralInputFacts = candidateFacts;
                    gainMapEmbeddedInPrimary = true;
                }
                else
                {
                    finalImage = cleanedPrimary;
                }
            }
            else if (candidateInspection.Failure is SourceInspectionException { Category: SourceInspectionFailureCategory.Ambiguous })
            {
                // The append is not a recognized compound representation.
                // Keep the pre-inspected primary and let the verified
                // materialized handoff represent the GainMap as detached.
                finalImage = cleanedPrimary;
            }
            else return Refused(candidateInspection.Failure!);
        }

        // Resolve only the complete neutral owner, after any GainMap mirror has
        // been reassembled and re-inspected. A split primary is not the whole
        // byte inventory required by the metadata-only Native proof.
        if(requirement?.UnspecifiedImageOrientationHandling==UnspecifiedImageOrientationHandling.UseStoredPixels&&finalImage.ImageContainer==ImageContainer.Jpeg)
        {
            var directionAttempt=await NativeMediaService.TryObserveImageOrientationAsync(finalImage.Path,ImageContainer.Jpeg,cancellationToken,allowUnknown:true).ConfigureAwait(false);
            if(directionAttempt.Failure is { } directionError)return Refused(directionError);
            var direction=directionAttempt.Observation!.Value;
            if(direction.Status==NativeImageOrientationStatus.Unknown)
            {
                diagnosticStage=ProductOperationStage.ImageConversion;
                using var resolved=await NativeStoredOrientationResolver.ResolveAsync(finalImage,workspace.AllocateFilePath("stored-direction",".jpg"),
                    UnspecifiedImageOrientationHandling.UseStoredPixels,cancellationToken).ConfigureAwait(false);
                if (finalReadLeases.TryPin(resolved.Output) is { } resolvedLeaseFailure) return Refused(resolvedLeaseFailure);
                finalImage=resolved.Output;orientationResolution=resolved.Evidence;
                var resolvedInspection = await TryInspectPrimaryAsync(finalImage,cancellationToken).ConfigureAwait(false);
                if (resolvedInspection.Failure is { } resolvedFailure) return Refused(resolvedFailure);
                neutralInputFacts=resolvedInspection.Facts!;
                if(!IsVerifiedNeutralPrimary(neutralInputFacts)||neutralInputFacts.PrimarySha256!=orientationResolution.OutputSha256)
                    return Refused(new InvalidDataException("Resolved direction artifact did not retain its exact neutral source identity."));
            }
        }

        // Bind R3 authority to the actual cleaned neutral artifact (not the
        // pre-clean source facts). This is also the identity handed to an
        // explicit cross-container semantic conversion below.
        if (!IsVerifiedNeutralPrimary(neutralInputFacts))
            return Refused(new InvalidDataException("Cleaned primary did not pass authoritative post-clean inspection."));
        ImageHdrGainMapSourceBinding? hdrGainMapBinding = null;
        if (neutralInputFacts.GainMap is { IsPresent: true })
        {
            var bindingAttempt = await CreateHdrGainMapBindingAsync(
                finalImage, neutralInputFacts,
                cleanResult.AuxiliaryMedia.Count > 0 ? cleanResult.AuxiliaryMedia : extracted.AuxiliaryMedia,
                workspace, cancellationToken, gainMapEmbeddedInPrimary,
                gainMapEmbeddedInPrimary ? cleanResult.CleanedGainMap : null).ConfigureAwait(false);
            if (bindingAttempt.Failure is { } bindingFailure) return Refused(bindingFailure);
            hdrGainMapBinding = bindingAttempt.Binding;
        }
        var auxiliaryHandoff = new List<AuxiliaryMediaDescriptor>(
            cleanResult.AuxiliaryMedia.Count > 0 ? cleanResult.AuxiliaryMedia : extracted.AuxiliaryMedia);
        if (auxiliaryHandoff.Count == 0 && hdrGainMapBinding != null && neutralInputFacts.GainMap is { IsPresent: true })
        {
            var observed = neutralInputFacts.AuxiliaryItems[checked((int)neutralInputFacts.GainMap.AuxiliaryIndex)];
            auxiliaryHandoff.Add(new AuxiliaryMediaDescriptor
            {
                ArtifactRole = MediaArtifactKind.GainMap,
                StableIdentity = observed.StableIdentity,
                Semantic = observed.Semantic,
                OwnerIdentity = observed.OwnerIdentity,
                Relationship = observed.Relationship,
                SourceIndex = 0,
                SourceOffset = observed.ByteOffset,
                SourceLength = observed.ByteLength,
                SourceSha256 = observed.Sha256,
                ImageContainer = observed.Container,
                Codec = observed.Codec,
                Representation = observed.Representation,
                Ownership = observed.Ownership,
                ItemType = observed.ItemType,
                GraphComplete = observed.GraphComplete
            });
        }

        PreservationOutcome imageOutcome = cleanResult.PreservationOutcome;
        bool gainMapSemanticallyReencoded = false;
        PreservationOutcome videoOutcome = explicitVideoPreparation?.ExecutionRecord.Truth.PreservationOutcome ?? (cleanResult.CleanedVideo == null
            ? PreservationOutcome.Preserved
            : cleanResult.PreservationOutcome);
        ConversionExecutionTruth? imageConversionTruth = null;
        ConversionExecutionTruth? videoConversionTruth = explicitVideoPreparation?.ExecutionRecord.Truth;
        VideoFacts? resolvedVideoFacts = null;
        NativeImageOrientationObservationV1? preConversionImageOrientation = null;
        bool imageWasConverted = false;
        VerifiedImageOrientationMapping? physicalImageMapping=null;
        bool videoWasConverted = videoConversionTruth is not null &&
            videoConversionTruth.ActualOperationKind != ConversionOperationKind.Passthrough;

        // 4. Convert formats if requested
        if (requirement != null)
        {
            // Convert Image if target differs, or if an Apple-only HEIC GainMap
            // requires normalization to standard ISO/IEC 21496-1 tmap HEIC.
            bool normalizeAppleHeicGainMapToIso =
                requirement.RequireIsoGainMap &&
                requirement.ImageContainer == ImageContainer.Heic &&
                finalImage.ImageContainer == ImageContainer.Heic &&
                hdrGainMapBinding is not null &&
                string.Equals(hdrGainMapBinding.Relationship, "urn:com:apple:photo:2020:aux:hdrgainmap", StringComparison.Ordinal);

            if (requirement.ImageContainer != ImageContainer.Unknown &&
                (requirement.ImageContainer != finalImage.ImageContainer || normalizeAppleHeicGainMapToIso))
            {
                diagnosticStage = ProductOperationStage.ImageConversion;
                var beforeDirection = await NativeMediaService
                    .TryObserveImageOrientationAsync(
                        finalImage.Path,
                        neutralInputFacts.PrimaryImage.Container,
                        cancellationToken)
                    .ConfigureAwait(false);
                if(beforeDirection.Failure is { } beforeDirectionError)return Refused(beforeDirectionError);
                preConversionImageOrientation=beforeDirection.Observation!.Value;

                var imgConv = await ConvertImageForProductAsync(new ImageConversionRequest
                {
                    SourceArtifact = finalImage,
                    TargetContainer = requirement.ImageContainer,
                    TargetDirectory = workspace.RootDirectory,
                    PreservationPolicy = preservationPolicy,
                    TrustedSourceFacts = ImageConversionEligibility.ToConversionFacts(neutralInputFacts),
                    TrustedHdrGainMapBinding = hdrGainMapBinding,
                    TargetHdrGainMapSemantic = hdrGainMapBinding is null
                        ? ImageHdrGainMapTargetSemantic.Unknown
                        : requirement.ImageContainer switch
                        {
                            ImageContainer.Jpeg => ImageHdrGainMapTargetSemantic.JpegIsoGainMap,
                            ImageContainer.Heic => ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary,
                            _ => ImageHdrGainMapTargetSemantic.Unknown
                        }
                }, cancellationToken).ConfigureAwait(false);

                imageExecution = imgConv.ExecutionRecord;
                if (!imgConv.Success || imgConv.OutputArtifact == null)
                {
                    return Refused(new InvalidOperationException($"Image conversion failed in neutral pipeline: {imgConv.ErrorMessage}"));
                }

                imageConversionTruth = imgConv.ExecutionRecord.Truth;
                physicalImageMapping=GetVerifiedPhysicalMapping(imgConv.ExecutionRecord);
                if(physicalImageMapping is { } mapping&&
                    (!string.Equals(mapping.SourceSha256,neutralInputFacts.PrimarySha256,StringComparison.OrdinalIgnoreCase)||
                     !string.Equals(mapping.OutputSha256,imgConv.OutputArtifact.Sha256,StringComparison.OrdinalIgnoreCase)))
                    return Refused(new InvalidDataException("Verified physical direction mapping does not bind the actual conversion input and output."));
                imageWasConverted = imageConversionTruth.ActualOperationKind != ConversionOperationKind.Passthrough;

                if (preservationPolicy == PreservationPolicy.Strict &&
                    imgConv.ExecutionRecord.PreservationOutcome != PreservationOutcome.Preserved)
                {
                    return Refused(new InvalidOperationException("Strict preservation policy failed during image conversion."));
                }

                finalImage = imgConv.OutputArtifact;
                if (finalReadLeases.TryPin(finalImage) is { } convertedImageLeaseFailure) return Refused(convertedImageLeaseFailure);
                imageOutcome = CombineOutcome(imageOutcome, imgConv.ExecutionRecord.PreservationOutcome);
                gainMapSemanticallyReencoded =
                    imgConv.ExecutionRecord.Truth.ActualOperationKind == ConversionOperationKind.HdrGainMapConversion &&
                    imgConv.ExecutionRecord.Truth.HdrGainMap == ConversionComponentOutcome.Reencoded;
                if (gainMapSemanticallyReencoded)
                {
                    // The converter only reports this truth after the target
                    // semantic and staged output graph have passed Native and
                    // managed post-validation. Reflect that verified output
                    // representation in the neutral artifact manifest.
                    gainMapEmbeddedInPrimary = true;

                    // The binding handed to the caller authorizes a future
                    // semantic conversion of the current neutral artifact.
                    // Replace the source-container identity with facts freshly
                    // inspected from the committed target before returning it.
                    var convertedInspection = await TryInspectPrimaryAsync(finalImage, cancellationToken).ConfigureAwait(false);
                    if (convertedInspection.Failure is { } convertedInspectionFailure) return Refused(convertedInspectionFailure);
                    SourceMediaFacts convertedFacts = convertedInspection.Facts!;
                    AuxiliaryMediaDescriptor convertedGainMap = CreateInspectedGainMapDescriptor(
                        convertedFacts, imageOutcome);
                    auxiliaryHandoff.RemoveAll(item => item.ArtifactRole == MediaArtifactKind.GainMap ||
                        string.Equals(item.Semantic, "GainMap", StringComparison.Ordinal));
                    auxiliaryHandoff.Add(convertedGainMap);
                    var convertedBinding = await CreateHdrGainMapBindingAsync(
                        finalImage, convertedFacts, [convertedGainMap], workspace, cancellationToken,
                        wasReassembledIntoPrimary: false, reassembledGainMapArtifact: null)
                        .ConfigureAwait(false);
                    if (convertedBinding.Failure is { } bindingFailure) return Refused(bindingFailure);
                    hdrGainMapBinding = convertedBinding.Binding;
                }
            }

            if (finalVideo != null)
            {
                diagnosticStage = ProductOperationStage.Inspection;
                var probe = await ProbeProductVideoAsync(finalVideo.Path, cancellationToken).ConfigureAwait(false);
                if (!probe.Succeeded) return Refused(new InvalidDataException(probe.Diagnostic ?? "Neutral video probe failed."));
                resolvedVideoFacts = probe.Facts!;

                if (!resolvedVideoFacts.IsPresent ||
                    resolvedVideoFacts.Container is not (VideoContainer.Mp4 or VideoContainer.Mov) ||
                    resolvedVideoFacts.Codec == VideoCodec.Unknown)
                {
                    return Refused(new InvalidDataException("Neutral video facts could not be verified."));
                }

                finalVideo = finalVideo with
                {
                    VideoContainer = resolvedVideoFacts.Container,
                    VideoCodec = resolvedVideoFacts.Codec,
                    MimeType = resolvedVideoFacts.Container switch
                    {
                        VideoContainer.Mp4 => "video/mp4",
                        VideoContainer.Mov => "video/quicktime",
                        _ => throw new InvalidDataException("Neutral video container is unsupported.")
                    }
                };
            }

            // KeepSource strips the live wrapper, not pixels, auxiliary tracks or display metadata.
            // Explicit compatible targets can still materialize the display area.
            bool keepSource = requirement is { ImageContainer: ImageContainer.Unknown,
                VideoContainer: VideoContainer.Unknown, VideoCodec: VideoCodec.Copy,
                TargetFps: null or <= 0 };
            bool prepareDisplay = !keepSource && preservationPolicy != PreservationPolicy.Strict &&
                (resolvedVideoFacts is { RotationDegrees: not 0 } or { Reflection: not 0 } or { HasDisplayAperture: true });
            // Strict preservation never lossily transcodes non-AAC audio;
            // compatible (BestEffort) MP4 preparation inventories actual audio:
            // AAC is copied; supported non-AAC is encoded once. Do not infer
            // audio compatibility merely from matching video/container facts.
            // An explicit companion has already traversed the compatible target
            // container path, including its actual AAC inventory/preparation.
            bool prepareAudio = requirement.RequireAacAudio &&
                preservationPolicy != PreservationPolicy.Strict &&
                resolvedVideoFacts?.HasAudio == true &&
                explicitVideoPreparation is null;
            bool prepareAllIntra = requirement.RequireAllIntra && explicitVideoPreparation is null;
            bool prepareContainerCleanup = false;
            if (!keepSource && preservationPolicy != PreservationPolicy.Strict &&
                finalVideo != null && !prepareAudio && !prepareDisplay && !prepareAllIntra &&
                (requirement.TargetFps is not > 0) &&
                (requirement.VideoContainer == VideoContainer.Unknown || requirement.VideoContainer == finalVideo.VideoContainer) &&
                (requirement.VideoCodec is VideoCodec.Copy or VideoCodec.Unknown || requirement.VideoCodec == finalVideo.VideoCodec))
            {
                bool requireMp4Ftyp = (requirement.VideoContainer != VideoContainer.Unknown
                    ? requirement.VideoContainer
                    : finalVideo.VideoContainer) == VideoContainer.Mp4;
                var normCheck = await NativeMediaService.TryCheckVideoNeedsTargetNormalizationAsync(
                    finalVideo.Path, requireMp4Ftyp, cancellationToken).ConfigureAwait(false);
                if (!normCheck.Succeeded)
                {
                    if (cancellationToken.IsCancellationRequested)
                        return Refused(new OperationCanceledException(cancellationToken));
                    return Refused(new IOException(normCheck.Diagnostic ?? "Native video target compatibility check failed."));
                }
                prepareContainerCleanup = normCheck.NeedsNormalization;
            }
            bool targetDiffers = prepareAudio || prepareDisplay || prepareAllIntra || prepareContainerCleanup || (requirement.TargetFps is > 0) ||
                (requirement.VideoContainer != VideoContainer.Unknown && requirement.VideoContainer != finalVideo?.VideoContainer) ||
                (requirement.VideoCodec != VideoCodec.Copy && requirement.VideoCodec != VideoCodec.Unknown && requirement.VideoCodec != finalVideo?.VideoCodec);

            // Preserve the cleaned movie by default. Convert only when the target
            // representation or actual display transform requires it.
            if (finalVideo != null && targetDiffers)
            {
                if (resolvedVideoFacts == null) return Refused(new InvalidDataException("Neutral video facts were not resolved."));
                VideoFacts videoFacts = resolvedVideoFacts;
                VideoCodec converterTargetCodec = requirement.VideoCodec is VideoCodec.Unknown or VideoCodec.Copy ||
                    requirement.VideoCodec == videoFacts.Codec
                    ? VideoCodec.Copy
                    : requirement.VideoCodec;
                if (prepareDisplay && converterTargetCodec == VideoCodec.Copy)
                    converterTargetCodec = videoFacts.Codec;
                diagnosticStage = ProductOperationStage.VideoConversion;
                var vidConv = await ConvertProductVideoAsync(new VideoConversionRequest
                {
                    SourceArtifact = finalVideo,
                    TargetContainer = requirement.VideoContainer != VideoContainer.Unknown ? requirement.VideoContainer : finalVideo.VideoContainer,
                    TargetCodec = converterTargetCodec,
                    TargetDirectory = workspace.RootDirectory,
                    TargetFps = requirement.TargetFps ?? 0,
                    KeepVideoStabilizationEdges = requirement.KeepVideoStabilizationEdges,
                    RequireAllIntra = requirement.RequireAllIntra,
                    PreferHardwareAcceleration = requirement.PreferHardwareAcceleration,
                    PreservationPolicy = preservationPolicy,
                    TrustedSourceFacts = new VideoConversionSourceFacts
                    {
                        Container = videoFacts.Container,
                        Codec = videoFacts.Codec,
                        HasAudio = videoFacts.HasAudio,
                        RotationDegrees = videoFacts.RotationDegrees,
                        DurationSeconds = videoFacts.DurationSeconds
                    }
                }, cancellationToken).ConfigureAwait(false);

                videoExecutions.Add(vidConv.ExecutionRecord);
                if (!vidConv.Success || vidConv.OutputArtifact == null)
                {
                    return Refused(new InvalidOperationException($"Video conversion failed in neutral pipeline: {vidConv.ErrorMessage}"));
                }

                finalVideo = vidConv.OutputArtifact;
                if (finalReadLeases.TryPin(finalVideo) is { } convertedVideoLeaseFailure) return Refused(convertedVideoLeaseFailure);
                videoConversionTruth = vidConv.ExecutionRecord.Truth;
                videoWasConverted = true;
                videoOutcome = CombineOutcome(videoOutcome, vidConv.ExecutionRecord.Truth.PreservationOutcome);
            }

            if (finalVideo != null &&
                requirement.VideoCodec != VideoCodec.Copy &&
                requirement.VideoCodec != VideoCodec.Unknown &&
                finalVideo.VideoCodec != requirement.VideoCodec)
            {
                return Refused(new InvalidDataException(
                    $"Neutral video codec mismatch: expected {requirement.VideoCodec}, actual {finalVideo.VideoCodec}."));
            }

            if (preservationPolicy == PreservationPolicy.Strict &&
                videoOutcome != PreservationOutcome.Preserved)
            {
                return Refused(new InvalidOperationException("Strict preservation policy failed during video cleaning or conversion."));
            }
        }

        // The bundle represents final media, so probe the actual post-clean /
        diagnosticStage = ProductOperationStage.Inspection;
        // post-conversion video even when no format requirement requested a
        // conversion. The earlier requirement probe is only conversion input.
        if (finalVideo != null)
        {
            var finalProbe = await ProbeProductVideoAsync(finalVideo.Path, cancellationToken).ConfigureAwait(false);
            if (!finalProbe.Succeeded) return Refused(new InvalidDataException(finalProbe.Diagnostic ?? "Final video probe failed."));
            resolvedVideoFacts = finalProbe.Facts!;
            if (!resolvedVideoFacts.IsPresent ||
                resolvedVideoFacts.Container is not (VideoContainer.Mp4 or VideoContainer.Mov) ||
                resolvedVideoFacts.Codec == VideoCodec.Unknown)
            {
                return Refused(new InvalidDataException("Final neutral video facts could not be verified."));
            }

            finalVideo = finalVideo with
            {
                VideoContainer = resolvedVideoFacts.Container,
                VideoCodec = resolvedVideoFacts.Codec,
                MimeType = resolvedVideoFacts.Container switch
                {
                    VideoContainer.Mp4 => "video/mp4",
                    VideoContainer.Mov => "video/quicktime",
                    _ => throw new InvalidDataException("Final neutral video container is unsupported.")
                }
            };
        }

        // Final guard: a neutral bundle must not expose a still image that the
        // Native Inspector still recognizes as a Live/Motion Photo. This is a
        // post-clean check, not a second protocol parser or a writer check.
        var finalInspection = await TryInspectPrimaryAsync(finalImage, cancellationToken).ConfigureAwait(false);
        if (finalInspection.Failure is { } finalInspectionFailure) return Refused(finalInspectionFailure);
        SourceMediaFacts neutralFacts = finalInspection.Facts!;
        if (neutralFacts.Protocol != SourceProtocol.NonLive
            || neutralFacts.MotionVideo != null
            || neutralFacts.ProtocolTailLength != 0
            || neutralFacts.PairingIdentifier != null)
        {
            return Refused(new InvalidDataException(
                $"Neutral media validation failed: Inspector reported {neutralFacts.Protocol} for the cleaned image."));
        }

        // Capture final media-semantic facts only after the post-clean Inspector
        // has identified the exact non-live primary returned in the bundle.
        var finalDirection=await NativeMediaService.TryObserveImageOrientationAsync(finalImage.Path,
            neutralFacts.PrimaryImage.Container,cancellationToken,allowUnknown:!imageWasConverted).ConfigureAwait(false);
        if(finalDirection.Failure is { } directionFailure)return Refused(directionFailure);
        NativeImageOrientationObservationV1 finalImageOrientation=finalDirection.Observation!.Value;
        var finalObservation=await NativeMediaService.TryCapturePreservationObservationAsync(finalImage.Path,
            SourceProtocol.Unknown,neutralFacts.PrimaryImage.Container,cancellationToken).ConfigureAwait(false);
        if(finalObservation.Failure is { } observationFailure)return Refused(observationFailure);
        PreservationObservation finalImageObservation=finalObservation.Observation!;
        if (finalImageObservation.IccParseError)
            return Refused(new InvalidDataException("Final image ICC profile could not be authoritatively inspected."));

        NativeHeicPrimaryDecodeInfo? finalHeicPrimary = null;
        if (neutralFacts.PrimaryImage.Container == ImageContainer.Heic)
        {
            var primaryAttempt = await NativeMediaService.TryDecodeHeicPrimaryAsync(finalImage.Path, cancellationToken)
                .ConfigureAwait(false);
            if (primaryAttempt.Failure is { } primaryFailure) return Refused(primaryFailure);
            finalHeicPrimary = primaryAttempt.Info;
            if (finalHeicPrimary.Value.HasNclx > 1 || finalHeicPrimary.Value.IsHdrRelevant > 1 ||
                finalHeicPrimary.Value.HasIcc > 1)
                return Refused(new InvalidDataException("Native HEIC primary decode returned invalid color/HDR flags."));
        }

        // Carry verified descriptors and opaque preservation evidence across
        // the Cleaner boundary. Manifest rows are built later from the final
        // Inspector graph plus materialized artifacts that pass byte checks.
        for (int i = 0; i < auxiliaryHandoff.Count; i++)
        {
            AuxiliaryMediaDescriptor descriptor = auxiliaryHandoff[i];
            if (descriptor.MaterializedArtifact != null &&
                cleanResult.CleanedGainMap != null &&
                descriptor.MaterializedArtifact.Kind == MediaArtifactKind.GainMap)
            {
                auxiliaryHandoff[i] = descriptor with { MaterializedArtifact = cleanResult.CleanedGainMap };
            }
        }
        var preservationCarriers = new List<PreservationCarrier>(
            cleanResult.PreservationCarriers.Count > 0 ? cleanResult.PreservationCarriers : extracted.PreservationCarriers);
        if (compoundOrdinaryRecords is { } ordinaryPrefix)
        {
            preservationCarriers.RemoveAll(x => x.Semantic == "OpaqueSourcePrefix" && x.OwnerIdentity == "primary:0");
            preservationCarriers.Add(new PreservationCarrier
            {
                StableIdentity = "camera-records:compound-prefix", Semantic = OrdinaryMetadataPreservation.Semantic,
                OwnerIdentity = "primary:0", Relationship = OrdinaryMetadataPreservation.Relationship,
                SourceSha256 = ordinaryPrefix.Sha256!, SourceLength = ordinaryPrefix.ByteLength,
                SourceOffset = 0, SourceIndex = 0, Kind = PreservationCarrierKind.OpaqueFragment,
                ArtifactRole = MediaArtifactKind.PrimaryImage, Representation = AuxiliaryRepresentation.Materialized,
                Ownership = AuxiliaryOwnership.Primary, Outcome = PreservationOutcome.Preserved,
                MaterializedArtifact = ordinaryPrefix
            });
        }
        var handoffFailure = await VerifyAuxiliaryHandoffAsync(auxiliaryHandoff, workspace, cancellationToken).ConfigureAwait(false);
        if (handoffFailure is not null) return Refused(handoffFailure);
        VerifyPreservationCarrierHandoff(preservationCarriers);

        // 5. Build the semantic manifest only from final Inspector facts and
        // verified materialized handoff artifacts. The cleaner's typed
        // GainMap slot is never treated as proof of final representation.
        NeutralManifestProjection manifestProjection = await BuildArtifactManifestAsync(
            finalImage,
            finalVideo,
            neutralFacts,
            auxiliaryHandoff,
            cleanResult,
            imageOutcome,
            videoOutcome,
            gainMapSemanticallyReencoded,
            workspace,
            cancellationToken).ConfigureAwait(false);
        if (manifestProjection.Failure is { } manifestFailure) return Refused(manifestFailure);
        List<NeutralArtifactManifest> manifest = manifestProjection.Manifest;
        foreach(var carrier in preservationCarriers.Where(OrdinaryMetadataPreservation.IsRecordCarrier))
        {
            var ordinaryAttempt=await OrdinaryMetadataPreservation.TryVerifyAsync(carrier,cancellationToken).ConfigureAwait(false);
            if (ordinaryAttempt.Failure is { } ordinaryFailure) return Refused(ordinaryFailure);
            var artifact=ordinaryAttempt.Artifact!;
            manifest.Add(new NeutralArtifactManifest
            {
                Role="OrdinaryMetadata",Path=artifact.Path,Sha256=artifact.Sha256!,StableIdentity=carrier.StableIdentity,
                Semantic=carrier.Semantic,OwnerIdentity=carrier.OwnerIdentity,Relationship=carrier.Relationship,
                SourceOffset=0,SourceLength=artifact.ByteLength,SourceSha256=artifact.Sha256!,ByteLength=artifact.ByteLength,
                Representation=AuxiliaryRepresentation.Materialized,SemanticRepresentation=NeutralAuxiliaryRepresentation.Materialized,
                Ownership=AuxiliaryOwnership.Primary,AuxiliaryCodec=AuxiliaryCodec.Copy,PreservationOutcome=PreservationOutcome.Preserved
            });
        }
        using var finalPrimaryRead = SourceReadAttempt.Open(finalImage.Path);
        if (!finalPrimaryRead.Succeeded) return Refused(new IOException($"Cannot verify final primary manifest (system error {finalPrimaryRead.Error})."));
        if (!finalPrimaryRead.TryGetLength(out long finalPrimaryLength, out int finalLengthError))
            return Refused(new IOException($"Cannot verify final primary length (system error {finalLengthError})."));
        ValidateFinalManifest(manifest, finalPrimaryLength);
        GainMapRepresentation gainMapRep = manifestProjection.GainMapRepresentation;

        NativeGainMapMetadataV1? finalGainMapMetadata = null;
        if (gainMapRep is GainMapRepresentation.Embedded or GainMapRepresentation.Both)
        {
            if (neutralFacts.GainMap is not { IsPresent: true })
                return Refused(new InvalidDataException("Embedded GainMap metadata inspection requires a freshly inspected primary binding."));

            string? materializedGainMapPath = null;
            if (gainMapRep == GainMapRepresentation.Both)
            {
                materializedGainMapPath = manifestProjection.GainMapArtifact?.Path;
                if (materializedGainMapPath == null) return Refused(new InvalidDataException("Both GainMap representation requires its verified materialized artifact."));
            }

            var metadataAttempt = finalImage.CompoundPrimary is { } compoundPrimary
                ? compoundPrimary.TryInspectGainMap(finalImage.Path, materializedGainMapPath, cancellationToken)
                : await NativeMediaService.TryInspectGainMapMetadataAsync(finalImage.Path, materializedGainMapPath, cancellationToken).ConfigureAwait(false);
            if (metadataAttempt.Failure is { } metadataFailure) return Refused(metadataFailure);
            finalGainMapMetadata = metadataAttempt.Metadata;
        }

        // Capture-date preservation is not video timeline authority. Native
        // observes source fact presence and maps it onto the pinned final video.
        NeutralTimingSemantics finalTiming = new() { EvidenceState = NeutralEvidenceState.NotApplicable };
        if (finalVideo is not null)
        {
            var timingAttempt = await NativeNeutralTiming.TryObserveAsync(primaryPath, secondaryPath, finalVideo, facts, cancellationToken).ConfigureAwait(false);
            if (timingAttempt.Failure is { } timingFailure) return Refused(timingFailure);
            finalTiming = timingAttempt.Timing!;
        }

        NeutralMediaSemantics semantics = ProjectNeutralSemantics(
            manifest,
            finalImage,
            finalVideo,
            neutralFacts,
            finalTiming,
            cleanResult.PreservationReport,
            imageOutcome,
            videoOutcome,
            imageConversionTruth,
            videoConversionTruth,
            resolvedVideoFacts,
            preConversionImageOrientation,
            finalImageOrientation,
            finalImageObservation,
            finalHeicPrimary,
            finalGainMapMetadata,
            imageWasConverted,
            videoWasConverted,
            gainMapRep,physicalImageMapping);


        LivePhotoBox.Services.LogService.Debug(
            $"中性管线完成 ({Path.GetFileName(primaryPath)}): protocol={facts.Protocol}, img={finalImage.ImageContainer}, " +
            $"vid={finalVideo?.VideoContainer.ToString() ?? "None"}/{finalVideo?.VideoCodec.ToString() ?? "None"}, timing={finalTiming.EvidenceState}");

        return new NeutralMediaBundle
        {
            PrimaryImage = finalImage,
            MotionVideo = finalVideo,
            GainMap = manifestProjection.GainMapArtifact,
            HdrGainMapBinding = hdrGainMapBinding,
            GainMapRepresentation = gainMapRep,
            SourceProvenance = facts,
            RemovedProtocolFacts = [.. extracted.ExtractedProtocolFacts, .. cleanResult.RemovedFacts],
            Manifest = manifest,
            AuxiliaryMedia = auxiliaryHandoff,
            PreservationCarriers = preservationCarriers,
            Timing = facts.Timing,
            Semantics = semantics,
            PreparationExecution = SnapshotExecution()
        };
        }
        catch (Exception exception)
        {
            return Refused(exception);
        }
    }

    // Standalone single-image preparation (CLI `convert` / GUI image & still export):
    // uses component-1 inspection so lone dual-file images (Apple MakerNote CID /
    // legacy vivo trailer) as well as single-file Motion Photos are authorized for
    // cleaning before format or HDR GainMap conversion.
    internal async Task<NeutralPreparationAttempt> TryCreateStandaloneImageBundleAsync(
        string imagePath,
        IMediaWorkspace workspace,
        MediaFormatRequirement? requirement = null,
        PreservationPolicy preservationPolicy = PreservationPolicy.BestEffort,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        ArgumentNullException.ThrowIfNull(workspace);
        if (cancellationToken.IsCancellationRequested)
            return new(null, new OperationCanceledException(cancellationToken), ProductOperationStage.Inspection);

        var stage = ProductOperationStage.Inspection;
        try
        {
            var imageInspection = await NativeMediaService.TryInspectComponentWithPlanAsync(1, imagePath, null, cancellationToken).ConfigureAwait(false);
            if (!imageInspection.Succeeded)
                return new(null, imageInspection.Failure, ProductOperationStage.Inspection);
            using var imagePlan = imageInspection.Source!;
            stage = ProductOperationStage.Extraction;
            var imageExtraction = _extractor is SourceExtractor imageExtractor
                ? await imageExtractor.TryExtractAsync(imagePlan.ExtractionPlan, imagePath, null, workspace, cancellationToken).ConfigureAwait(false)
                : new ExtractionProductAttempt(await _extractor.ExtractAsync(imagePlan.ExtractionPlan, imagePath, null, workspace, cancellationToken).ConfigureAwait(false), null);
            if (!imageExtraction.Succeeded)
                return new(null, imageExtraction.Failure, ProductOperationStage.Extraction);
            var image = imageExtraction.Bundle!;
            using var imageAuthority = image.CleanupPlan;
            stage = ProductOperationStage.Cleaning;
            var cleanImage = await _cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = image,
                ExtractionPlan = imagePlan.ExtractionPlan,
                PreservationPolicy = preservationPolicy
            }, workspace, cancellationToken).ConfigureAwait(false);
            if (!cleanImage.Success || cleanImage.CleanedImage is null)
            {
                if (cleanImage.FailureCategory == CleanerFailureCategory.Cancelled || cancellationToken.IsCancellationRequested)
                    return new(null, new OperationCanceledException(cancellationToken), ProductOperationStage.Cleaning);
                return new(null, new InvalidDataException("Selected image could not be independently cleaned: " + cleanImage.ErrorMessage), ProductOperationStage.Cleaning);
            }

            MediaArtifact selectedPrimary = cleanImage.CleanedImage;
            if (cleanImage.CleanedGainMap != null && selectedPrimary.ImageContainer == ImageContainer.Jpeg)
            {
                stage = ProductOperationStage.Inspection;
                var observedAttempt = await TryInspectPrimaryAsync(selectedPrimary, cancellationToken).ConfigureAwait(false);
                if (observedAttempt.Failure is { } observedFailure)
                    return new(null, observedFailure, ProductOperationStage.Inspection);
                if (observedAttempt.Facts!.GainMap is not { IsPresent: true })
                {
                    stage = ProductOperationStage.Cleaning;
                    var reassembly = await TryReassembleJpegGainMapAsync(selectedPrimary, cleanImage.CleanedGainMap,
                        cleanImage.GainMapExpectedSha256, workspace, cancellationToken).ConfigureAwait(false);
                    if (reassembly.Failure is { } reassemblyFailure)
                        return new(null, reassemblyFailure, ProductOperationStage.Cleaning);
                    selectedPrimary = reassembly.Artifact!;
                }
            }

            using var imageLease = new NeutralArtifactReadLeaseSet();
            if (imageLease.TryPin(selectedPrimary) is { } selectedLeaseFailure)
                return new(null, selectedLeaseFailure, ProductOperationStage.Cleaning);

            return await TryCreateNeutralBundleAsync(
                selectedPrimary.Path,
                secondaryPath: null,
                workspace,
                requirement,
                preservationPolicy,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return new(null, ex, stage);
        }
    }

    // Each stage owns a fresh exact extraction/cleanup plan. Components never
    // acquire a source-pair identity from the caller's composition request.
    internal async Task<NeutralMediaBundle> CreateCompositionBundleAsync(string imagePath, string videoPath,
        IMediaWorkspace workspace, MediaFormatRequirement requirement, PreservationPolicy policy, CancellationToken token)
    {
        var attempt = await TryCreateCompositionBundleAsync(imagePath,videoPath,workspace,requirement,policy,token).ConfigureAwait(false);
        if (attempt.Failure is { } failure) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return attempt.Bundle!;
    }

    internal async Task<NeutralPreparationAttempt> TryCreateCompositionBundleAsync(string imagePath, string videoPath,
        IMediaWorkspace workspace, MediaFormatRequirement requirement, PreservationPolicy policy, CancellationToken token)
    {
        var stage = ProductOperationStage.Inspection;
        try
        {
            var imageInspection = await NativeMediaService.TryInspectComponentWithPlanAsync(1, imagePath, null, token).ConfigureAwait(false);
            if (!imageInspection.Succeeded) return new(null, imageInspection.Failure);
            using var imagePlan = imageInspection.Source!;
            stage = ProductOperationStage.Extraction;
            var imageExtraction = _extractor is SourceExtractor imageExtractor
                ? await imageExtractor.TryExtractAsync(imagePlan.ExtractionPlan,imagePath,null,workspace,token).ConfigureAwait(false)
                : new ExtractionProductAttempt(await _extractor.ExtractAsync(imagePlan.ExtractionPlan,imagePath,null,workspace,token).ConfigureAwait(false),null);
            if (!imageExtraction.Succeeded) return new(null,imageExtraction.Failure,ProductOperationStage.Extraction);
            var image = imageExtraction.Bundle!;
            using var imageAuthority = image.CleanupPlan;
            stage = ProductOperationStage.Cleaning;
            var cleanImage = await _cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = image,
                ExtractionPlan = imagePlan.ExtractionPlan, PreservationPolicy = policy }, workspace, token).ConfigureAwait(false);
            if (!cleanImage.Success || cleanImage.CleanedImage is null)
            {
                if (cleanImage.FailureCategory == CleanerFailureCategory.Cancelled || token.IsCancellationRequested)
                    return new(null, new OperationCanceledException(token), ProductOperationStage.Cleaning);
                return new(null, new InvalidDataException("Selected image could not be independently cleaned: " + cleanImage.ErrorMessage), ProductOperationStage.Cleaning);
            }
            MediaArtifact selectedPrimary = cleanImage.CleanedImage;
            if (cleanImage.CleanedGainMap != null && selectedPrimary.ImageContainer == ImageContainer.Jpeg)
            {
                stage = ProductOperationStage.Inspection;
                var observedAttempt = await TryInspectPrimaryAsync(selectedPrimary, token).ConfigureAwait(false);
                if (observedAttempt.Failure is { } observedFailure) return new(null, observedFailure);
                var observed = observedAttempt.Facts!;
                if (observed.GainMap is not { IsPresent: true })
                {
                    stage = ProductOperationStage.Cleaning;
                    var reassembly = await TryReassembleJpegGainMapAsync(selectedPrimary,cleanImage.CleanedGainMap,
                        cleanImage.GainMapExpectedSha256,workspace,token).ConfigureAwait(false);
                    if (reassembly.Failure is { } reassemblyFailure) return new(null, reassemblyFailure);
                    selectedPrimary = reassembly.Artifact!;
                }
            }
            using var imageLease = new NeutralArtifactReadLeaseSet();
            if (imageLease.TryPin(selectedPrimary) is { } selectedLeaseFailure) return new(null, selectedLeaseFailure);
            stage = ProductOperationStage.Inspection;
            var videoInspection = await NativeMediaService.TryInspectComponentWithPlanAsync(2, selectedPrimary.Path, videoPath, token).ConfigureAwait(false);
            if (!videoInspection.Succeeded) return new(null, videoInspection.Failure);
            using var videoPlan = videoInspection.Source!;
            stage = ProductOperationStage.Extraction;
            var videoExtraction = _extractor is SourceExtractor videoExtractor
                ? await videoExtractor.TryExtractAsync(videoPlan.ExtractionPlan,selectedPrimary.Path,videoPath,workspace,token).ConfigureAwait(false)
                : new ExtractionProductAttempt(await _extractor.ExtractAsync(videoPlan.ExtractionPlan,selectedPrimary.Path,videoPath,workspace,token).ConfigureAwait(false),null);
            if (!videoExtraction.Succeeded) return new(null,videoExtraction.Failure,ProductOperationStage.Extraction);
            var video = videoExtraction.Bundle!;
            using var videoAuthority = video.CleanupPlan;
            stage = ProductOperationStage.Cleaning;
            var cleanVideo = await _cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = video,
                ExtractionPlan = videoPlan.ExtractionPlan, PreservationPolicy = policy }, workspace, token).ConfigureAwait(false);
            if (!cleanVideo.Success || cleanVideo.CleanedImage is null || cleanVideo.CleanedVideo is null)
            {
                if (cleanVideo.FailureCategory == CleanerFailureCategory.Cancelled || token.IsCancellationRequested)
                    return new(null, new OperationCanceledException(token), ProductOperationStage.Cleaning);
                return new(null, new InvalidDataException("Selected video could not be independently cleaned: " + cleanVideo.ErrorMessage), ProductOperationStage.Cleaning);
            }
            MediaArtifact finalPrimary = cleanVideo.CleanedImage;
            if (cleanVideo.CleanedGainMap != null && finalPrimary.ImageContainer == ImageContainer.Jpeg)
            {
                stage = ProductOperationStage.Inspection;
                var observedAttempt = await TryInspectPrimaryAsync(finalPrimary, token).ConfigureAwait(false);
                if (observedAttempt.Failure is { } observedFailure) return new(null, observedFailure);
                var observed = observedAttempt.Facts!;
                if (observed.GainMap is not { IsPresent: true })
                {
                    stage = ProductOperationStage.Cleaning;
                    var reassembly = await TryReassembleJpegGainMapAsync(finalPrimary,cleanVideo.CleanedGainMap,
                        cleanVideo.GainMapExpectedSha256,workspace,token).ConfigureAwait(false);
                    if (reassembly.Failure is { } reassemblyFailure) return new(null, reassemblyFailure);
                    finalPrimary = reassembly.Artifact!;
                }
            }
            using var videoLease = new NeutralArtifactReadLeaseSet();
            if (videoLease.TryPin(finalPrimary) is { } primaryLeaseFailure) return new(null, primaryLeaseFailure);
            if (videoLease.TryPin(cleanVideo.CleanedVideo) is { } motionLeaseFailure) return new(null, motionLeaseFailure);
            // The ordinary neutral pair enters the common media converters/writers.
            // The high-quality selected static image remains the primary throughout.
            var attempt = await TryCreateNeutralBundleAsync(finalPrimary.Path, cleanVideo.CleanedVideo.Path,
                workspace, requirement, policy, token).ConfigureAwait(false);
            if (!attempt.Succeeded) return attempt;
            var result = attempt.Bundle!;
            if (result.MotionVideo != null)
            {
                stage = ProductOperationStage.Inspection;
                var timingAttempt = await NativeNeutralTiming.TryObserveCompositionAsync(selectedPrimary.Path,videoPath,
                    result.MotionVideo,videoPlan.Facts,token).ConfigureAwait(false);
                if (timingAttempt.Failure is { } timingFailure) return new(null, timingFailure, ProductOperationStage.Inspection);
                result = result with { Semantics = result.Semantics with { Timing = timingAttempt.Timing! } };
            }
            return result;
        }
        catch (Exception ex)
        {
            return new(null, ex, stage);
        }
    }

    private async Task<NativeMediaService.VideoProbeAttempt> ProbeProductVideoAsync(string path, CancellationToken token)
        => _videoConverter is VideoConverter
            ? await NativeMediaService.TryProbeVideoAsync(path, token).ConfigureAwait(false)
            : new(NativeResult.Ok, await _videoConverter.ProbeAsync(path, token).ConfigureAwait(false), null);

    private Task<VideoConversionResult> ConvertProductVideoAsync(VideoConversionRequest request, CancellationToken token) =>
        _sessionCache is not null && _videoConverter is VideoConverter cachedConverter
            ? _sessionCache.ConvertVideoAsync(cachedConverter, request, token)
            : _videoConverter is VideoConverter converter
                ? converter.TryConvertAsync(request, token)
                : _videoConverter.ConvertAsync(request, token);

    private Task<ImageConversionResult> ConvertImageForProductAsync(ImageConversionRequest request, CancellationToken token) =>
        _sessionCache is not null && _imageConverter is ImageConverter cachedConverter
            ? _sessionCache.ConvertImageAsync(cachedConverter, request, token)
            : _imageConverter is ImageConverter converter
                ? converter.TryConvertAsync(request, token)
                : _imageConverter.ConvertAsync(request, token);
}
