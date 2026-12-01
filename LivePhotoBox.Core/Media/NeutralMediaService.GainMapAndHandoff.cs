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
    private static async Task<Exception?> VerifyAuxiliaryHandoffAsync(
        IReadOnlyList<AuxiliaryMediaDescriptor> descriptors,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken)
    {
        var stableIdentities = new HashSet<string>(StringComparer.Ordinal);
        var sourceRelationships = new HashSet<(int SourceIndex, long Offset, long Length, string Semantic)>();

        foreach (AuxiliaryMediaDescriptor descriptor in descriptors)
        {
            if (string.IsNullOrWhiteSpace(descriptor.StableIdentity) ||
                !stableIdentities.Add(descriptor.StableIdentity))
            {
                throw new InvalidDataException(
                    $"Auxiliary handoff contains a missing or duplicate stable identity '{descriptor.StableIdentity}'.");
            }

            if (!sourceRelationships.Add((
                    descriptor.SourceIndex,
                    descriptor.SourceOffset,
                    descriptor.SourceLength,
                    descriptor.Semantic)))
            {
                throw new InvalidDataException(
                    $"Auxiliary handoff contains a duplicate source relationship for '{descriptor.StableIdentity}'.");
            }

            if (!IsValidSha256(descriptor.SourceSha256))
            {
                throw new InvalidDataException(
                    $"Auxiliary '{descriptor.StableIdentity}' is missing a valid Inspector source SHA-256.");
            }

            if (descriptor.Representation == AuxiliaryRepresentation.Materialized &&
                descriptor.MaterializedArtifact == null)
            {
                throw new InvalidDataException(
                    $"Materialized auxiliary '{descriptor.StableIdentity}' has no artifact in the neutral handoff.");
            }

            MediaArtifact? artifact = descriptor.MaterializedArtifact;
            if (artifact == null)
            {
                continue;
            }

            MediaArtifactKind expectedKind = descriptor.ArtifactRole == MediaArtifactKind.GainMap
                ? MediaArtifactKind.GainMap
                : MediaArtifactKind.AuxiliaryItem;
            if (artifact.Kind != expectedKind)
                throw new InvalidDataException($"Auxiliary '{descriptor.StableIdentity}' has no valid materialized artifact.");
            var actual = await VerifyArtifactByteIdentityAsync(artifact, workspace, cancellationToken,
                $"auxiliary '{descriptor.StableIdentity}'").ConfigureAwait(false);
            if (actual.Failure is { } failure) return failure;
            if (!IsValidSha256(artifact.Sha256) ||
                !string.Equals(actual.Sha256, artifact.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(actual.Sha256, descriptor.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                (descriptor.SourceLength > 0 && actual.ByteLength != descriptor.SourceLength))
                return new InvalidDataException($"Materialized auxiliary '{descriptor.StableIdentity}' changed before neutral handoff.");
        }
        return null;
    }

    private static async Task<BindingAttempt> CreateHdrGainMapBindingAsync(
        MediaArtifact sourceArtifact,
        SourceMediaFacts sourceFacts,
        IReadOnlyList<AuxiliaryMediaDescriptor> descriptors,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken,
        bool wasReassembledIntoPrimary,
        MediaArtifact? reassembledGainMapArtifact)
    {
        GainMapFacts gainMap = sourceFacts.GainMap
            ?? throw new InvalidDataException("GainMap binding was requested without inspected GainMap facts.");
        if (!gainMap.IsPresent || gainMap.AuxiliaryIndex >= sourceFacts.AuxiliaryItems.Count)
            throw new InvalidDataException("Inspected GainMap does not identify an in-range auxiliary graph entry.");

        AuxiliaryMediaFacts observed = sourceFacts.AuxiliaryItems[checked((int)gainMap.AuxiliaryIndex)];
        if (!observed.IsPresent || observed.ItemId == 0 || observed.ItemId != gainMap.ItemId ||
            observed.Container != gainMap.Container || observed.Representation != gainMap.Representation ||
            observed.Ownership != gainMap.Ownership ||
            !string.Equals(observed.Relationship, gainMap.Relationship, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(observed.StableIdentity) ||
            !string.Equals(observed.Semantic, "GainMap", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(observed.OwnerIdentity) ||
            observed.ByteLength <= 0 || observed.Sha256.Length != 64)
        {
            throw new InvalidDataException("Inspected GainMap identity, owner, relationship, representation, range, or content hash is incomplete or inconsistent.");
        }

        AuxiliaryMediaDescriptor[] matches = descriptors.Where(item =>
            item.ArtifactRole == MediaArtifactKind.GainMap &&
            string.Equals(item.StableIdentity, observed.StableIdentity, StringComparison.Ordinal) &&
            string.Equals(item.Semantic, observed.Semantic, StringComparison.Ordinal) &&
            string.Equals(item.OwnerIdentity, observed.OwnerIdentity, StringComparison.Ordinal) &&
            string.Equals(item.Relationship, observed.Relationship, StringComparison.Ordinal) &&
            item.ImageContainer == observed.Container &&
            item.Representation == observed.Representation &&
            item.Ownership == observed.Ownership &&
            item.SourceLength == observed.ByteLength &&
            string.Equals(item.SourceSha256, observed.Sha256, StringComparison.OrdinalIgnoreCase)).ToArray();
        // JPEG GainMaps can be extracted for cleaning and then reassembled as
        // one neutral JPEG. That creates a new primary owner identity while
        // preserving the exact separately verified GainMap bytes and stable
        // item identity. Permit only this explicit owner transition.
        AuxiliaryMediaDescriptor[] ownerTransitionCandidates = wasReassembledIntoPrimary
            ? descriptors.Where(item =>
                item.ArtifactRole == MediaArtifactKind.GainMap &&
                string.Equals(item.Semantic, observed.Semantic, StringComparison.Ordinal) &&
                string.Equals(item.Relationship, observed.Relationship, StringComparison.Ordinal) &&
                item.ImageContainer == observed.Container &&
                item.Representation == observed.Representation &&
                item.Ownership == observed.Ownership &&
                item.SourceLength == observed.ByteLength &&
                string.Equals(item.SourceSha256, observed.Sha256, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [];
        if (matches.Length != 1 && ownerTransitionCandidates.Length != 1)
        {
            if (observed.Representation == AuxiliaryRepresentation.Embedded &&
                observed.Ownership == AuxiliaryOwnership.Primary &&
                descriptors.Count == 0)
            {
                var directLineage = new AuxiliaryMediaDescriptor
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
                };
                matches = [directLineage];
            }
            else
            {
                string candidates = string.Join(" | ", descriptors
                .Where(item => item.ArtifactRole == MediaArtifactKind.GainMap ||
                    string.Equals(item.Semantic, "GainMap", StringComparison.Ordinal))
                .Select(item => $"id={item.StableIdentity},semantic={item.Semantic},owner={item.OwnerIdentity}," +
                    $"relationship={item.Relationship},length={item.SourceLength}," +
                    $"container={item.ImageContainer},representation={item.Representation},ownership={item.Ownership}"));
            throw new InvalidDataException(
                $"Neutral GainMap descriptor does not uniquely bind the inspected item identity and bytes " +
                $"(observed id={observed.StableIdentity},semantic={observed.Semantic},owner={observed.OwnerIdentity}," +
                $"relationship={observed.Relationship},length={observed.ByteLength}," +
                $"container={observed.Container},representation={observed.Representation},ownership={observed.Ownership}; " +
                $"candidates: {candidates}).");
            }
        }

        AuxiliaryMediaDescriptor lineage = matches.Length == 1 ? matches[0] : ownerTransitionCandidates[0];

        if (matches.Length != 1)
        {
            if (reassembledGainMapArtifact == null)
                throw new InvalidDataException("Neutral GainMap owner changed without a verified reassembly artifact.");
            var reassembled = await VerifyArtifactByteIdentityAsync(reassembledGainMapArtifact, workspace, cancellationToken, "reassembled GainMap").ConfigureAwait(false);
            if (reassembled.Failure is { } reassembledFailure) return new(null, reassembledFailure);
            if (!string.Equals(reassembled.Sha256, observed.Sha256, StringComparison.OrdinalIgnoreCase))
                return new(null, new InvalidDataException("Reassembled GainMap bytes do not match the freshly inspected owner graph."));
        }

        var source = await VerifyArtifactByteIdentityAsync(sourceArtifact, workspace, cancellationToken, "GainMap source").ConfigureAwait(false);
        if (source.Failure is { } sourceFailure) return new(null, sourceFailure);
        string sourceSha256 = source.Sha256;
        WindowsFileIdentity sourceIdentity;
        if (workspace is MediaWorkspace)
            sourceIdentity = source.Identity!;
        else
            sourceIdentity = WindowsFileIdentity.Capture(sourceArtifact.Path);

        return new(new ImageHdrGainMapSourceBinding(
            sourceArtifact.Path,
            sourceSha256,
            sourceFacts.PrimarySha256,
            sourceIdentity,
            sourceFacts.PrimaryImage.Container,
            lineage.StableIdentity,
            observed.StableIdentity,
            observed.Semantic,
            lineage.OwnerIdentity,
            observed.OwnerIdentity,
            observed.Relationship,
            observed.Sha256,
            observed.ItemId,
            gainMap.AuxiliaryIndex,
            observed.ByteOffset,
            observed.ByteLength,
            lineage.SourceOffset,
            lineage.SourceLength,
            observed.Representation,
            observed.Ownership,
            gainMap.OwnerArtifactRole));
    }

    private static bool IsValidSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length != 64) return false;
        bool nonZero = false;
        foreach (char c in value)
        {
            bool hex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!hex) return false;
            if (c != '0') nonZero = true;
        }
        return nonZero;
    }

    private static AuxiliaryMediaDescriptor CreateInspectedGainMapDescriptor(
        SourceMediaFacts facts,
        PreservationOutcome preservationOutcome)
    {
        GainMapFacts gainMap = facts.GainMap
            ?? throw new InvalidDataException("Converted artifact inspection did not find its GainMap.");
        if (!gainMap.IsPresent || gainMap.AuxiliaryIndex >= facts.AuxiliaryItems.Count)
            throw new InvalidDataException("Converted artifact GainMap does not identify an in-range auxiliary entry.");

        AuxiliaryMediaFacts auxiliary = facts.AuxiliaryItems[checked((int)gainMap.AuxiliaryIndex)];
        if (!auxiliary.IsPresent || auxiliary.ItemId != gainMap.ItemId ||
            auxiliary.Container != gainMap.Container || auxiliary.Representation != gainMap.Representation ||
            auxiliary.Ownership != gainMap.Ownership || auxiliary.ByteOffset != gainMap.ByteOffset ||
            auxiliary.ByteLength != gainMap.ByteLength ||
            !string.Equals(auxiliary.Semantic, "GainMap", StringComparison.Ordinal) ||
            !string.Equals(auxiliary.Relationship, gainMap.Relationship, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(auxiliary.StableIdentity) ||
            string.IsNullOrWhiteSpace(auxiliary.OwnerIdentity) || !IsValidSha256(auxiliary.Sha256))
        {
            throw new InvalidDataException("Converted artifact GainMap identity, graph, range, or hash is incomplete or inconsistent.");
        }

        return new AuxiliaryMediaDescriptor
        {
            ArtifactRole = MediaArtifactKind.GainMap,
            StableIdentity = auxiliary.StableIdentity,
            Semantic = auxiliary.Semantic,
            OwnerIdentity = auxiliary.OwnerIdentity,
            Relationship = auxiliary.Relationship,
            SourceIndex = auxiliary.SourceIndex,
            SourceOffset = auxiliary.ByteOffset,
            SourceLength = auxiliary.ByteLength,
            SourceSha256 = auxiliary.Sha256,
            ImageContainer = auxiliary.Container,
            Codec = auxiliary.Codec,
            Representation = auxiliary.Representation,
            Ownership = auxiliary.Ownership,
            ItemType = auxiliary.ItemType,
            GraphComplete = auxiliary.GraphComplete,
            Dependencies = auxiliary.Dependencies,
            PreservationOutcome = preservationOutcome
        };
    }

    private static void VerifyPreservationCarrierHandoff(IReadOnlyList<PreservationCarrier> carriers)
    {
        var stableIdentities = new HashSet<string>(StringComparer.Ordinal);
        foreach (PreservationCarrier carrier in carriers)
        {
            if (string.IsNullOrWhiteSpace(carrier.StableIdentity) ||
                !stableIdentities.Add(carrier.StableIdentity) ||
                carrier.Kind == PreservationCarrierKind.Unknown ||
                carrier.SourceIndex is < 0 or > 1 ||
                carrier.SourceOffset < 0 || carrier.SourceLength <= 0 ||
                !IsValidSha256(carrier.SourceSha256))
            {
                throw new InvalidDataException(
                    $"Preservation carrier '{carrier.StableIdentity}' is missing identity, range, or source SHA evidence.");
            }
        }
    }

    private static PreservationOutcome CombineOutcome(PreservationOutcome a, PreservationOutcome b)
    {
        if (a == PreservationOutcome.DegradedToSdr || b == PreservationOutcome.DegradedToSdr) return PreservationOutcome.DegradedToSdr;
        if (a == PreservationOutcome.PartiallyPreserved || b == PreservationOutcome.PartiallyPreserved) return PreservationOutcome.PartiallyPreserved;
        if (a == PreservationOutcome.DiscardedNotApplicable || b == PreservationOutcome.DiscardedNotApplicable) return PreservationOutcome.DiscardedNotApplicable;
        if (a == PreservationOutcome.Reencoded || b == PreservationOutcome.Reencoded) return PreservationOutcome.Reencoded;
        if (a == PreservationOutcome.TranscodedLossless || b == PreservationOutcome.TranscodedLossless) return PreservationOutcome.TranscodedLossless;
        return PreservationOutcome.Preserved;
    }

    private sealed record PrimaryInspectionAttempt(SourceMediaFacts? Facts, Exception? Failure);

    private static async Task<Exception?> VerifyProductSourceAsync(IMediaWorkspace workspace, string path, string expectedHash, CancellationToken token)
    {
        if (workspace is not MediaWorkspace)
        {
            await workspace.AssertSourceUnmodifiedAsync(path, expectedHash, token).ConfigureAwait(false);
            return null;
        }
        var hash = await MediaFileHashAttempt.ComputeAsync(path, token).ConfigureAwait(false);
        return hash.Failure ?? (string.Equals(hash.Sha256, expectedHash, StringComparison.OrdinalIgnoreCase)
            ? null : new InvalidDataException("Source identity differs from the inspected companion; refusing conversion."));
    }

    private async Task<PrimaryInspectionAttempt> TryInspectPrimaryAsync(MediaArtifact image, CancellationToken token)
    {
        if (image.CompoundPrimary is { } compound)
        {
            var attempt = compound.TryInspect(image.Path, token);
            return new(attempt.Facts, attempt.Failure);
        }
        if (_inspector is SourceInspector)
        {
            var attempt = await NativeMediaService.TryInspectMediaWithPlanAsync(image.Path, cancellationToken: token).ConfigureAwait(false);
            if (attempt.Failure is { } failure) return new(null, failure);
            using var inspected = attempt.Source!;
            return new(inspected.Facts, null);
        }
        // Preserve injected inspector behavior; production uses the result API above.
        return new(await _inspector.InspectAsync(image.Path, cancellationToken: token).ConfigureAwait(false), null);
    }

    private sealed record PrimaryReassemblyAttempt(MediaArtifact? Artifact, Exception? Failure);

    private static async Task<PrimaryReassemblyAttempt> TryReassembleJpegGainMapAsync(
        MediaArtifact primaryImage,
        MediaArtifact gainMap,
        string? expectedGainMapSha256,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(primaryImage.Path))
            return new(null, new FileNotFoundException("Cleaned primary image was not found.", primaryImage.Path));
        if (!File.Exists(gainMap.Path))
            return new(null, new FileNotFoundException("Cleaned GainMap was not found.", gainMap.Path));
        if (string.IsNullOrWhiteSpace(expectedGainMapSha256))
            return new(null, new InvalidDataException("Verified GainMap identity is required for final JPEG consumption."));

        string outputPath = workspace.AllocateFilePath("neutral-img-gainmap", ".jpg");
        
        var attempt =
            await Interop.NativeMediaService.TryReassembleJpegGainMapAsync(
            primaryImage.Path,
            gainMap.Path,
            outputPath,
            expectedGainMapSha256,
            cancellationToken).ConfigureAwait(false);
        if (attempt.Failure is { } failure) return new(null, failure);
        var outputEvidence = attempt.Evidence!;

        return new(primaryImage with
        {
            Path = outputPath,
            ByteLength = outputEvidence.ByteLength,
            Sha256 = outputEvidence.Sha256,
            FileIdentity = outputEvidence.FileIdentity
        }, null);
    }
}
