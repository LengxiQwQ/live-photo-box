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

public sealed partial class NeutralMediaService
{
    private static NeutralMediaSemantics ProjectNeutralSemantics(
        IReadOnlyList<NeutralArtifactManifest> manifest,
        MediaArtifact finalImage,
        MediaArtifact? finalVideo,
        SourceMediaFacts finalFacts,
        NeutralTimingSemantics finalTiming,
        PreservationReport? preservationReport,
        PreservationOutcome imageOutcome,
        PreservationOutcome videoOutcome,
        ConversionExecutionTruth? imageConversionTruth,
        ConversionExecutionTruth? videoConversionTruth,
        VideoFacts? resolvedVideoFacts,
        NativeImageOrientationObservationV1? preConversionImageOrientation,
        NativeImageOrientationObservationV1 finalImageOrientation,
        PreservationObservation finalImageObservation,
        NativeHeicPrimaryDecodeInfo? finalHeicPrimary,
        NativeGainMapMetadataV1? finalGainMapMetadata,
        bool imageWasConverted,
        bool videoWasConverted,
        GainMapRepresentation gainMapRepresentation,
        VerifiedImageOrientationMapping? physicalImageMapping=null)
    {
        NeutralArtifactManifest primaryManifest = manifest.Single(item => item.Role == "PrimaryImage");
        NeutralArtifactSemantics primary = new()
        {
            Role = NeutralArtifactRole.PrimaryImage,
            ContentIdentity = ContentIdentity(primaryManifest.Sha256),
            Semantic = "Primary",
            ImageContainer = finalImage.ImageContainer,
            ImageCodec = finalImage.ImageCodec,
            PreservationOutcome = imageOutcome,
            EvidenceState = finalFacts.PrimaryImage.IsPresent
                ? NeutralEvidenceState.Verified
                : NeutralEvidenceState.Unknown
        };

        NeutralArtifactSemantics? motion = null;
        if (finalVideo != null)
        {
            NeutralArtifactManifest videoManifest = manifest.Single(item => item.Role == "MotionVideo");
            bool videoStructureVerified = videoWasConverted
                ? videoConversionTruth is { ActualOperationKind: not ConversionOperationKind.Unsupported }
                : resolvedVideoFacts is { IsPresent: true, Container: not VideoContainer.Unknown, Codec: not VideoCodec.Unknown };
            motion = new NeutralArtifactSemantics
            {
                Role = NeutralArtifactRole.MotionVideo,
                ContentIdentity = ContentIdentity(videoManifest.Sha256),
                Semantic = "MotionVideo",
                VideoContainer = finalVideo.VideoContainer,
                VideoCodec = finalVideo.VideoCodec,
                PreservationOutcome = videoOutcome,
                EvidenceState = videoStructureVerified
                    ? NeutralEvidenceState.Verified
                    : NeutralEvidenceState.Unknown
            };
        }

        NeutralAuxiliarySemantics? gainMap = ProjectFinalGainMap(manifest);
        var auxiliarySemantics = ProjectOtherAuxiliaryMedia(manifest);
        var ordinarySemantics=manifest.Where(x=>x.Role=="OrdinaryMetadata").Select(x=>new NeutralOrdinaryMetadataSemantics
        {
            StableIdentity=x.StableIdentity,Semantic=x.Semantic,OwnerIdentity=x.OwnerIdentity,Relationship=x.Relationship,
            Sha256=x.Sha256,ByteLength=x.ByteLength,Representation=x.SemanticRepresentation,
            PreservationOutcome=x.PreservationOutcome,EvidenceState=NeutralEvidenceState.VerifiedPreserved
        }).ToArray();

        NeutralOrientationSemantics orientation = ProjectOrientation(
            preConversionImageOrientation,
            finalImageOrientation,
            imageConversionTruth,
            preservationReport,
            imageWasConverted,
            resolvedVideoFacts,
            videoConversionTruth,
            videoWasConverted,physicalImageMapping,finalImage.Sha256);

        bool finalImageInspected = finalFacts.PrimaryImage.IsPresent;
        if (finalImageObservation.HasIcc && !IsValidSha256(finalImageObservation.IccSha256))
            throw new InvalidDataException("Final ICC profile does not have a valid content SHA-256 identity.");

        double? hdrCapacityMin = null;
        double? hdrCapacityMax = null;
        if (finalGainMapMetadata is { Kind: 2 } isoGainMapMetadata)
        {
            if (!double.IsFinite(isoGainMapMetadata.HdrCapacityMin) ||
                !double.IsFinite(isoGainMapMetadata.HdrCapacityMax) ||
                isoGainMapMetadata.HdrCapacityMin < 0 ||
                isoGainMapMetadata.HdrCapacityMax <= isoGainMapMetadata.HdrCapacityMin)
                throw new InvalidDataException("Final ISO GainMap metadata has invalid HDR capacity bounds.");
            hdrCapacityMin = isoGainMapMetadata.HdrCapacityMin;
            hdrCapacityMax = isoGainMapMetadata.HdrCapacityMax;
        }

        bool hasNclx = finalHeicPrimary is { HasNclx: 1 };
        bool? isHdrRelevant = gainMap != null || finalGainMapMetadata.HasValue
            ? true
            : finalHeicPrimary is { } heicFacts ? heicFacts.IsHdrRelevant != 0 : null;
        NeutralColorHdrSemantics colorHdr = new()
        {
            HasGainMap = finalImageInspected ? gainMap != null : null,
            HdrState = !finalImageInspected
                ? NeutralHdrState.Unknown
                : gainMap != null
                    ? NeutralHdrState.GainMapPresent
                    : NeutralHdrState.NoGainMapObserved,
            GainMapEvidence = finalImageInspected
                ? NeutralEvidenceState.Verified
                : NeutralEvidenceState.Unknown,
            ColorSpaceState = finalImageObservation.HasIcc || hasNclx
                ? NeutralColorSpaceState.Verified
                : NeutralColorSpaceState.Unknown,
            IccProfileSha256 = finalImageObservation.HasIcc ? finalImageObservation.IccSha256 : null,
            IccProfileEvidence = NeutralEvidenceState.Verified,
            EncodedBitDepth = finalHeicPrimary?.SourceBitDepth,
            DecodedSignalBitDepth = finalHeicPrimary?.DecodedSignalBitDepth,
            DecodedStorageBitDepth = finalHeicPrimary?.DecodedStorageBitDepth,
            NclxPrimaries = hasNclx ? finalHeicPrimary!.Value.NclxPrimaries : null,
            NclxTransfer = hasNclx ? finalHeicPrimary!.Value.NclxTransfer : null,
            NclxMatrix = hasNclx ? finalHeicPrimary!.Value.NclxMatrix : null,
            IsHdrRelevant = isHdrRelevant,
            HdrEvidence = gainMap != null || finalHeicPrimary.HasValue || finalGainMapMetadata.HasValue
                ? NeutralEvidenceState.Verified
                : NeutralEvidenceState.Unknown,
            HdrCapacityMin = hdrCapacityMin,
            HdrCapacityMax = hdrCapacityMax,
            GainMapMetadataEvidence = gainMap == null
                ? NeutralEvidenceState.NotApplicable
                : finalGainMapMetadata.HasValue ? NeutralEvidenceState.Verified : NeutralEvidenceState.Unknown,
            ColorIccPreservation = ComponentOutcomeFromTruthOrReport(
                imageConversionTruth?.ColorIcc, preservationReport, "Icc"),
            GainMapPreservation = ComponentOutcomeFromTruthOrReport(
                imageConversionTruth?.HdrGainMap, preservationReport, "GainMap", "Hdr"),
            PreservationOutcome = imageOutcome,
            PreservationEvidence = preservationReport != null || imageConversionTruth != null
                ? PreservationFact(string.Empty, imageOutcome, evidenceAvailable: true).EvidenceState
                : NeutralEvidenceState.Unknown
        };

        string primaryIdentity = primary.ContentIdentity;
        NeutralArtifactPreservation primaryPreservation = PreservationFact(
            primaryIdentity,
            imageOutcome,
            preservationReport != null || imageConversionTruth != null);
        NeutralArtifactPreservation? motionPreservation = motion == null
            ? null
            : PreservationFact(
                motion.ContentIdentity,
                videoOutcome,
                HasVideoPreservationEvidence(preservationReport) || videoConversionTruth != null);
        NeutralArtifactPreservation? gainMapPreservation = gainMap == null
            ? null
            : PreservationFact(
                gainMap.StableIdentity,
                gainMap.PreservationOutcome,
                gainMap.EvidenceState != NeutralEvidenceState.Unknown && gainMap.PreservationOutcome.HasValue);
        var auxiliaryPreservation = auxiliarySemantics
            .Select(item => PreservationFact(
                item.StableIdentity,
                item.PreservationOutcome,
                item.EvidenceState != NeutralEvidenceState.Unknown && item.PreservationOutcome.HasValue))
            .ToArray();

        return new NeutralMediaSemantics
        {
            PrimaryImage = primary,
            MotionVideo = motion,
            GainMap = gainMap,
            AuxiliaryMedia = auxiliarySemantics,
            OrdinaryMetadata = ordinarySemantics,
            Timing = finalTiming,
            Orientation = orientation,
            ColorHdr = colorHdr,
            Preservation = new NeutralPreservationSemantics
            {
                PrimaryImage = primaryPreservation,
                MotionVideo = motionPreservation,
                GainMap = gainMapPreservation,
                AuxiliaryMedia = auxiliaryPreservation,
                OrdinaryMetadata=ordinarySemantics.Select(x=>new NeutralArtifactPreservation{SemanticIdentity=x.StableIdentity,
                    Outcome=x.PreservationOutcome,EvidenceState=x.EvidenceState}).ToArray()
            }
        };
    }

    private static NeutralAuxiliarySemantics? ProjectFinalGainMap(
        IReadOnlyList<NeutralArtifactManifest> manifest)
    {
        NeutralArtifactManifest? row = manifest.SingleOrDefault(item => item.Role == "GainMap");
        if (row == null)
            return null;
        if (row.Semantic != "GainMap" || row.SemanticRepresentation is not (
                NeutralAuxiliaryRepresentation.Embedded or
                NeutralAuxiliaryRepresentation.Detached or
                NeutralAuxiliaryRepresentation.Both))
        {
            throw new InvalidDataException("Final GainMap manifest row has an invalid semantic representation.");
        }

        return new NeutralAuxiliarySemantics
        {
            StableIdentity = row.StableIdentity,
            Semantic = row.Semantic,
            OwnerIdentity = row.OwnerIdentity,
            Relationship = row.Relationship,
            ImageContainer = row.ImageContainer,
            VideoContainer = row.VideoContainer,
            Codec = row.AuxiliaryCodec,
            Representation = row.SemanticRepresentation,
            Ownership = row.Ownership,
            PreservationOutcome = row.PreservationOutcome,
            EvidenceState = NeutralEvidenceState.Verified
        };
    }

    private static IReadOnlyList<NeutralAuxiliarySemantics> ProjectOtherAuxiliaryMedia(
        IReadOnlyList<NeutralArtifactManifest> manifest)
    {
        return manifest.Where(item => item.Role == "Auxiliary")
            .Select(item => new NeutralAuxiliarySemantics
            {
                StableIdentity = item.StableIdentity,
                Semantic = item.Semantic,
                OwnerIdentity = item.OwnerIdentity,
                Relationship = item.Relationship,
                ImageContainer = item.ImageContainer,
                VideoContainer = item.VideoContainer,
                Codec = item.AuxiliaryCodec,
                Representation = item.SemanticRepresentation,
                Ownership = item.Ownership,
                PreservationOutcome = item.PreservationOutcome,
                EvidenceState = NeutralEvidenceState.Verified
            })
            .ToArray();
    }

    private static AuxiliaryMediaDescriptor? FindHandoffDescriptor(
        AuxiliaryMediaFacts finalItem,
        IReadOnlyList<AuxiliaryMediaDescriptor> auxiliaryHandoff)
    {
        AuxiliaryMediaDescriptor[] matches = auxiliaryHandoff.Where(item =>
            string.Equals(item.Semantic, finalItem.Semantic, StringComparison.Ordinal) &&
            string.Equals(item.Relationship, finalItem.Relationship, StringComparison.Ordinal) &&
            item.SourceLength == finalItem.ByteLength &&
            string.Equals(item.SourceSha256, finalItem.Sha256, StringComparison.OrdinalIgnoreCase)).ToArray();
        AuxiliaryMediaDescriptor[] exact = matches.Where(item =>
            string.Equals(item.StableIdentity, finalItem.StableIdentity, StringComparison.Ordinal) &&
            string.Equals(item.OwnerIdentity, finalItem.OwnerIdentity, StringComparison.Ordinal)).ToArray();
        if (exact.Length == 1)
            return exact[0];
        if (exact.Length > 1 || matches.Length > 1)
            throw new InvalidDataException($"Final auxiliary '{finalItem.StableIdentity}' has ambiguous preservation handoff evidence.");
        return matches.SingleOrDefault();
    }

    internal static VerifiedImageOrientationMapping? GetVerifiedPhysicalMapping(ImageExecutionRecord execution)
    {
        if(execution.HdrConversionEvidence is { } hdr&&execution.OrdinaryConversionEvidence is not null)
            throw new InvalidDataException("Image direction cannot be certified by two different proof scopes.");
        if(execution.HdrConversionEvidence is { NativeVerifiedOrientation: { } bound } h)
        {
            if(h.SourceSha256!=bound.SourceSha256||h.OutputSha256!=bound.OutputSha256||
                h.SourceOrientation!=bound.SourceOrientation||h.OutputOrientation!=bound.OutputOrientation)
                throw new InvalidDataException("Public HDR image evidence differs from its Native-verified direction binding.");
            return bound;
        }
        if(execution.OrdinaryConversionEvidence is { NativeVerifiedOrientation: { } ordinary } o)
        {
            if(o.SourceSha256!=ordinary.SourceSha256||o.OutputSha256!=ordinary.OutputSha256||
                o.SourceOrientation!=ordinary.SourceOrientation||o.OutputOrientation!=ordinary.OutputOrientation)
                throw new InvalidDataException("Public ordinary image evidence differs from its Native-verified direction binding.");
            return ordinary;
        }
        return null;
    }

    private static NeutralOrientationSemantics ProjectOrientation(
        NativeImageOrientationObservationV1? preConversionImageOrientation,
        NativeImageOrientationObservationV1 finalImageOrientation,
        ConversionExecutionTruth? imageConversionTruth,
        PreservationReport? preservationReport,
        bool imageWasConverted,
        VideoFacts? resolvedVideoFacts,
        ConversionExecutionTruth? videoConversionTruth,
        bool videoWasConverted,
        VerifiedImageOrientationMapping? physicalImageMapping=null,string? finalImageHash=null)
    {
        if (imageWasConverted && !preConversionImageOrientation.HasValue)
            throw new InvalidDataException("Image orientation preservation cannot be evaluated without a verified pre-conversion observation.");

        ConversionComponentOutcome imageOrientationPreservation = imageWasConverted
            ? imageConversionTruth?.Orientation ?? ConversionComponentOutcome.NotEvaluated
            : ComponentOutcomeFromTruthOrReport(null, preservationReport, "Orientation");
        bool verifiedPhysicalNormalization=false;
        if(physicalImageMapping is { } mapped&&preConversionImageOrientation is { } before&&
            mapped.OutputOrientation==1&&string.Equals(mapped.OutputSha256,finalImageHash,StringComparison.OrdinalIgnoreCase)&&
            before.Status==NativeImageOrientationStatus.Verified&&finalImageOrientation.Status==NativeImageOrientationStatus.Verified&&
            finalImageOrientation.ClockwiseRotationDegrees==0&&finalImageOrientation.Reflection==NativeImageOrientationReflection.None)
        {
            var direction=mapped.SourceOrientation switch
            {
                1U=>(0,false),2U=>(0,true),3U=>(180,false),4U=>(180,true),
                5U=>(90,true),6U=>(90,false),7U=>(270,true),8U=>(270,false),_ =>(-1,false)
            };
            verifiedPhysicalNormalization=before.ClockwiseRotationDegrees==direction.Item1&&
                before.Reflection==(direction.Item2?NativeImageOrientationReflection.Horizontal:NativeImageOrientationReflection.None);
        }
        if (imageWasConverted && !verifiedPhysicalNormalization &&
            imageOrientationPreservation == ConversionComponentOutcome.Preserved &&
            (preConversionImageOrientation!.Value.ClockwiseRotationDegrees != finalImageOrientation.ClockwiseRotationDegrees ||
             preConversionImageOrientation.Value.Reflection != finalImageOrientation.Reflection))
            throw new InvalidDataException("Orientation preservation evidence disagrees with final Native orientation observation.");

        bool knownImageOrientation = finalImageOrientation.Status == NativeImageOrientationStatus.Verified;
        NeutralOrientationTransform imageTransform = new()
        {
            ClockwiseRotationDegrees = knownImageOrientation ? finalImageOrientation.ClockwiseRotationDegrees : null,
            Reflection = !knownImageOrientation ? NeutralReflection.Unknown : finalImageOrientation.Reflection switch
            {
                NativeImageOrientationReflection.None => NeutralReflection.None,
                NativeImageOrientationReflection.Horizontal => NeutralReflection.Horizontal,
                _ => NeutralReflection.Unknown
            },
            RotationEvidence = knownImageOrientation ? NeutralEvidenceState.Verified : NeutralEvidenceState.Unknown,
            ReflectionEvidence = knownImageOrientation ? NeutralEvidenceState.Verified : NeutralEvidenceState.Unknown,
            Preservation = knownImageOrientation ? imageOrientationPreservation : ConversionComponentOutcome.NotEvaluated
        };

        if (resolvedVideoFacts is not { IsPresent: true })
            return new NeutralOrientationSemantics { PrimaryImage = imageTransform };

        int? rotation = NormalizeRotation(resolvedVideoFacts.RotationDegrees);
        ConversionComponentOutcome videoOrientationPreservation = videoWasConverted
            ? videoConversionTruth?.Orientation ?? ConversionComponentOutcome.NotEvaluated
            : ConversionComponentOutcome.NotEvaluated;
        NeutralOrientationTransform videoTransform = rotation == null
            ? new NeutralOrientationTransform { Preservation = videoOrientationPreservation }
            : new NeutralOrientationTransform
            {
                ClockwiseRotationDegrees = rotation,
                RotationEvidence = NeutralEvidenceState.Verified,
                Reflection = resolvedVideoFacts.Reflection switch
                {
                    0 => NeutralReflection.None,
                    1 => NeutralReflection.Horizontal,
                    2 => NeutralReflection.Vertical,
                    _ => NeutralReflection.Unknown
                },
                ReflectionEvidence = resolvedVideoFacts.Reflection <= 2
                    ? NeutralEvidenceState.Verified : NeutralEvidenceState.Unknown,
                Preservation = videoOrientationPreservation
            };

        return new NeutralOrientationSemantics
        {
            PrimaryImage = imageTransform,
            MotionVideo = videoTransform
        };
    }

    private static int? NormalizeRotation(int degrees)
    {
        int normalized = ((degrees % 360) + 360) % 360;
        return normalized is 0 or 90 or 180 or 270 ? normalized : null;
    }

    private static string ContentIdentity(string sha256)
    {
        if (!IsValidSha256(sha256))
            throw new InvalidDataException("Final media artifact has no valid content SHA-256 identity.");
        return $"sha256:{sha256.ToLowerInvariant()}";
    }

    private static NeutralAuxiliaryRepresentation MapRepresentation(AuxiliaryRepresentation representation) => representation switch
    {
        AuxiliaryRepresentation.Embedded => NeutralAuxiliaryRepresentation.Embedded,
        AuxiliaryRepresentation.Detached => NeutralAuxiliaryRepresentation.Detached,
        AuxiliaryRepresentation.Materialized => NeutralAuxiliaryRepresentation.Materialized,
        _ => NeutralAuxiliaryRepresentation.Unknown
    };

    private static NeutralArtifactPreservation PreservationFact(
        string identity,
        PreservationOutcome? outcome,
        bool evidenceAvailable)
    {
        NeutralEvidenceState evidence = !evidenceAvailable || !outcome.HasValue
            ? NeutralEvidenceState.Unknown
            : outcome.Value switch
            {
                PreservationOutcome.Preserved => NeutralEvidenceState.VerifiedPreserved,
                PreservationOutcome.Reencoded or PreservationOutcome.TranscodedLossless => NeutralEvidenceState.VerifiedConverted,
                PreservationOutcome.DiscardedNotApplicable => NeutralEvidenceState.NotApplicable,
                PreservationOutcome.Unsupported => NeutralEvidenceState.Unknown,
                _ => NeutralEvidenceState.Verified
            };
        return new NeutralArtifactPreservation
        {
            SemanticIdentity = identity,
            Outcome = outcome,
            EvidenceState = evidence
        };
    }

    private static bool HasVideoPreservationEvidence(PreservationReport? report) =>
        FindPreservationStatus(report, "VideoStreams", "Timing") is
            PreservationCheckStatus.VerifiedPreserved or
            PreservationCheckStatus.SemanticallyPreserved or
            PreservationCheckStatus.NotApplicable;

    private static ConversionComponentOutcome ComponentOutcomeFromReport(
        PreservationReport? report,
        params string[] names)
    {
        PreservationCheckStatus? status = FindPreservationStatus(report, names);
        return status switch
        {
            PreservationCheckStatus.VerifiedPreserved or PreservationCheckStatus.SemanticallyPreserved =>
                ConversionComponentOutcome.Preserved,
            PreservationCheckStatus.NotApplicable => ConversionComponentOutcome.NotApplicable,
            PreservationCheckStatus.Failed or PreservationCheckStatus.IntentionallyRemovedProtocolData =>
                ConversionComponentOutcome.Lost,
            _ => ConversionComponentOutcome.NotEvaluated
        };
    }

    private static ConversionComponentOutcome ComponentOutcomeFromTruthOrReport(
        ConversionComponentOutcome? conversionOutcome,
        PreservationReport? report,
        params string[] names) =>
        conversionOutcome is { } outcome
            ? outcome
            : ComponentOutcomeFromReport(report, names);

    private static PreservationCheckStatus? FindPreservationStatus(
        PreservationReport? report,
        params string[] names)
    {
        if (report == null)
            return null;
        PreservationReportItem[] matches = report.Items.Where(item =>
            names.Contains(item.Name, StringComparer.Ordinal)).ToArray();
        if (matches.Length == 0)
            return null;
        if (matches.Length == 1)
            return matches[0].Status;
        return matches.Any(item => item.Status == PreservationCheckStatus.Failed)
            ? PreservationCheckStatus.Failed
            : matches.All(item => item.Status == PreservationCheckStatus.NotApplicable)
                ? PreservationCheckStatus.NotApplicable
                : matches.All(item => item.Status is PreservationCheckStatus.VerifiedPreserved or PreservationCheckStatus.SemanticallyPreserved)
                    ? PreservationCheckStatus.VerifiedPreserved
                    : PreservationCheckStatus.UnableToVerify;
    }
}
