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
    private sealed record NeutralManifestProjection(
        List<NeutralArtifactManifest> Manifest,
        GainMapRepresentation GainMapRepresentation,
        MediaArtifact? GainMapArtifact,
        Exception? Failure = null);

    private sealed record ArtifactByteIdentity(string Sha256, long ByteLength, WindowsFileIdentity? Identity = null, Exception? Failure = null);
    private sealed record AuxManifestAttempt(NeutralArtifactManifest? Manifest, Exception? Failure = null);
    private sealed record BindingAttempt(ImageHdrGainMapSourceBinding? Binding, Exception? Failure = null);
    private static NeutralManifestProjection ManifestFailure(Exception failure) => new([], GainMapRepresentation.None, null, failure);

    private static bool IsVerifiedNeutralPrimary(SourceMediaFacts facts) =>
        facts.PrimaryImage.IsPresent &&
        facts.Protocol == SourceProtocol.NonLive &&
        facts.MotionVideo == null &&
        facts.ProtocolTailLength == 0 &&
        facts.PairingIdentifier == null;

    private static async Task<NeutralManifestProjection> BuildArtifactManifestAsync(
        MediaArtifact finalImage,
        MediaArtifact? finalVideo,
        SourceMediaFacts finalFacts,
        IReadOnlyList<AuxiliaryMediaDescriptor> auxiliaryHandoff,
        ProtocolCleanResult cleanResult,
        PreservationOutcome imageOutcome,
        PreservationOutcome videoOutcome,
        bool gainMapSemanticallyReencoded,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken)
    {
        if (finalImage.Kind != MediaArtifactKind.PrimaryImage ||
            finalImage.ImageContainer == ImageContainer.Unknown || finalImage.ImageCodec == ImageCodec.Unknown ||
            !finalFacts.PrimaryImage.IsPresent || !IsValidSha256(finalFacts.PrimarySha256))
        {
            throw new InvalidDataException("Final primary image identity, container, codec, or inspection evidence is incomplete.");
        }

        ArtifactByteIdentity primaryBytes = await VerifyArtifactByteIdentityAsync(
            finalImage, workspace, cancellationToken, "final primary image").ConfigureAwait(false);
        if (primaryBytes.Failure is { } primaryFailure) return ManifestFailure(primaryFailure);
        if (!string.Equals(primaryBytes.Sha256, finalFacts.PrimarySha256, StringComparison.OrdinalIgnoreCase))
            return ManifestFailure(new InvalidDataException("Final Inspector primary hash does not identify the returned primary artifact bytes."));
        string primaryIdentity = ContentIdentity(primaryBytes.Sha256);
        var manifest = new List<NeutralArtifactManifest>
        {
            new()
            {
                Role = "PrimaryImage",
                Path = finalImage.Path,
                Sha256 = primaryBytes.Sha256,
                StableIdentity = primaryIdentity,
                Semantic = "Primary",
                Relationship = "root",
                Representation = AuxiliaryRepresentation.Materialized,
                Ownership = AuxiliaryOwnership.Primary,
                SourceLength = primaryBytes.ByteLength,
                SourceSha256 = primaryBytes.Sha256,
                ByteLength = primaryBytes.ByteLength,
                ImageContainer = finalImage.ImageContainer,
                ImageCodec = finalImage.ImageCodec,
                SemanticRepresentation = NeutralAuxiliaryRepresentation.Materialized,
                PreservationOutcome = imageOutcome
            }
        };

        if (finalVideo != null)
        {
            if (finalVideo.Kind != MediaArtifactKind.MotionVideo ||
                finalVideo.VideoContainer == VideoContainer.Unknown || finalVideo.VideoCodec == VideoCodec.Unknown)
            {
                throw new InvalidDataException("Final motion video container or codec is unknown.");
            }

            ArtifactByteIdentity videoBytes = await VerifyArtifactByteIdentityAsync(
                finalVideo, workspace, cancellationToken, "final motion video").ConfigureAwait(false);
            if (videoBytes.Failure is { } videoFailure) return ManifestFailure(videoFailure);
            string videoIdentity = ContentIdentity(videoBytes.Sha256);
            manifest.Add(new NeutralArtifactManifest
            {
                Role = "MotionVideo",
                Path = finalVideo.Path,
                Sha256 = videoBytes.Sha256,
                StableIdentity = videoIdentity,
                Semantic = "MotionVideo",
                OwnerIdentity = primaryIdentity,
                Relationship = "motion-companion",
                Representation = AuxiliaryRepresentation.Materialized,
                Ownership = AuxiliaryOwnership.Auxiliary,
                SourceLength = videoBytes.ByteLength,
                SourceSha256 = videoBytes.Sha256,
                ByteLength = videoBytes.ByteLength,
                VideoContainer = finalVideo.VideoContainer,
                VideoCodec = finalVideo.VideoCodec,
                SemanticRepresentation = NeutralAuxiliaryRepresentation.Materialized,
                PreservationOutcome = videoOutcome
            });
        }

        AuxiliaryMediaFacts[] finalItems = finalFacts.AuxiliaryItems.Where(item => item.IsPresent).ToArray();
        foreach (AuxiliaryMediaFacts item in finalItems)
            ValidateFinalAuxiliaryFacts(item, primaryBytes.ByteLength);

        AuxiliaryMediaFacts? finalGainMap = ResolveFinalGainMap(finalFacts, finalItems);
        AuxiliaryMediaFacts[] gainMapFactsItems = finalItems
            .Where(item => string.Equals(item.Semantic, "GainMap", StringComparison.Ordinal))
            .ToArray();
        if ((finalGainMap == null && gainMapFactsItems.Length != 0) ||
            (finalGainMap != null && (gainMapFactsItems.Length != 1 || !ReferenceEquals(gainMapFactsItems[0], finalGainMap))))
        {
            throw new InvalidDataException("Final Inspector auxiliary graph contains an unbound or ambiguous GainMap item.");
        }

        AuxiliaryMediaDescriptor[] gainMapDescriptors = auxiliaryHandoff.Where(IsGainMapDescriptor).ToArray();
        AuxiliaryMediaDescriptor[] materializedGainMaps = gainMapDescriptors
            .Where(item => item.MaterializedArtifact != null)
            .ToArray();
        AuxiliaryMediaDescriptor? inspectedGainMapDescriptor = finalGainMap == null
            ? null
            : FindHandoffDescriptor(finalGainMap, auxiliaryHandoff);

        GainMapRepresentation gainMapRepresentation;
        MediaArtifact? gainMapArtifact = null;
        AuxiliaryMediaDescriptor? finalGainMapDescriptor = null;
        if (finalGainMap != null)
        {
            if (materializedGainMaps.Length > 1)
                throw new InvalidDataException("Final GainMap has multiple materialized handoff artifacts.");

            if (materializedGainMaps.Length == 1)
            {
                finalGainMapDescriptor = materializedGainMaps[0];
                if (!ReferenceEquals(finalGainMapDescriptor, inspectedGainMapDescriptor))
                    throw new InvalidDataException("Materialized GainMap does not identify the final Inspector GainMap.");
                ValidateDescriptorAgainstFinalFacts(finalGainMapDescriptor, finalGainMap);
                gainMapArtifact = finalGainMapDescriptor.MaterializedArtifact;
                ArtifactByteIdentity detachedBytes = await VerifyDescriptorArtifactAsync(
                    finalGainMapDescriptor, workspace, cancellationToken).ConfigureAwait(false);
                if (detachedBytes.Failure is { } detachedFailure) return ManifestFailure(detachedFailure);
                if (detachedBytes.ByteLength != finalGainMap.ByteLength ||
                    !string.Equals(detachedBytes.Sha256, finalGainMap.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return ManifestFailure(new InvalidDataException("Embedded and materialized GainMap bytes do not have one exact semantic identity."));
                }
                gainMapRepresentation = GainMapRepresentation.Both;
            }
            else
            {
                finalGainMapDescriptor = inspectedGainMapDescriptor;
                if (finalGainMapDescriptor != null)
                    ValidateDescriptorAgainstFinalFacts(finalGainMapDescriptor, finalGainMap);
                gainMapRepresentation = GainMapRepresentation.Embedded;
            }
        }
        else if (materializedGainMaps.Length == 1)
        {
            finalGainMapDescriptor = materializedGainMaps[0];
            ValidateCompleteDescriptor(finalGainMapDescriptor, requireMaterializedArtifact: true);
            gainMapArtifact = finalGainMapDescriptor.MaterializedArtifact;
            var detachedAttempt = await VerifyDescriptorArtifactAsync(finalGainMapDescriptor, workspace, cancellationToken)
                .ConfigureAwait(false);
            if (detachedAttempt.Failure is { } detachedFailure) return ManifestFailure(detachedFailure);
            gainMapRepresentation = GainMapRepresentation.Detached;
        }
        else
        {
            if (materializedGainMaps.Length > 1)
                throw new InvalidDataException("Detached GainMap handoff is ambiguous.");
            gainMapRepresentation = GainMapRepresentation.None;
        }

        if (cleanResult.CleanedGainMap != null && materializedGainMaps.Length == 0 && !gainMapSemanticallyReencoded)
        {
            throw new InvalidDataException("Cleaner returned a GainMap artifact without a verified final semantic descriptor.");
        }

        var auxiliaryIdentities = new HashSet<string>(StringComparer.Ordinal);
        if (finalGainMap != null)
        {
            MediaArtifact? materialized = gainMapRepresentation == GainMapRepresentation.Both ? gainMapArtifact : null;
            NeutralAuxiliaryRepresentation semanticRepresentation = gainMapRepresentation switch
            {
                GainMapRepresentation.Both => NeutralAuxiliaryRepresentation.Both,
                GainMapRepresentation.Embedded => NeutralAuxiliaryRepresentation.Embedded,
                _ => throw new InvalidDataException("Inspected GainMap has an invalid final representation.")
            };
            var auxiliaryAttempt = await CreateInspectedAuxiliaryManifestAsync(
                finalGainMap,
                finalGainMapDescriptor,
                materialized,
                semanticRepresentation,
                "GainMap",
                gainMapRepresentation,
                imageOutcome,
                finalImage,
                workspace,
                cancellationToken).ConfigureAwait(false);
            if (auxiliaryAttempt.Failure is { } auxiliaryFailure) return ManifestFailure(auxiliaryFailure);
            manifest.Add(auxiliaryAttempt.Manifest!);
            auxiliaryIdentities.Add(finalGainMap.StableIdentity);
        }
        else if (gainMapRepresentation == GainMapRepresentation.Detached)
        {
            AuxiliaryMediaDescriptor descriptor = finalGainMapDescriptor
                ?? throw new InvalidDataException("Detached GainMap has no verified descriptor.");
            var auxiliaryAttempt = await CreateMaterializedAuxiliaryManifestAsync(
                descriptor,
                descriptor.MaterializedArtifact!,
                "GainMap",
                GainMapRepresentation.Detached,
                workspace,
                cancellationToken).ConfigureAwait(false);
            if (auxiliaryAttempt.Failure is { } auxiliaryFailure) return ManifestFailure(auxiliaryFailure);
            manifest.Add(auxiliaryAttempt.Manifest!);
            auxiliaryIdentities.Add(descriptor.StableIdentity);
        }

        var representedDescriptors = new HashSet<AuxiliaryMediaDescriptor>();
        foreach (AuxiliaryMediaFacts item in finalItems.Where(item => !IsGainMapFacts(item)))
        {
            AuxiliaryMediaDescriptor? descriptor = FindHandoffDescriptor(item, auxiliaryHandoff);
            if (descriptor != null)
            {
                ValidateDescriptorAgainstFinalFacts(descriptor, item);
                representedDescriptors.Add(descriptor);
            }

            NeutralAuxiliaryRepresentation representation = descriptor?.MaterializedArtifact != null
                ? NeutralAuxiliaryRepresentation.Both
                : MapRepresentation(item.Representation);
            if (representation == NeutralAuxiliaryRepresentation.Unknown)
                throw new InvalidDataException($"Final auxiliary '{item.StableIdentity}' has an unknown representation.");

            var auxiliaryAttempt = await CreateInspectedAuxiliaryManifestAsync(
                item,
                descriptor,
                descriptor?.MaterializedArtifact,
                representation,
                "Auxiliary",
                GainMapRepresentation.None,
                imageOutcome,
                finalImage,
                workspace,
                cancellationToken).ConfigureAwait(false);
            if (auxiliaryAttempt.Failure is { } auxiliaryFailure) return ManifestFailure(auxiliaryFailure);
            manifest.Add(auxiliaryAttempt.Manifest!);
            if (!auxiliaryIdentities.Add(item.StableIdentity))
                throw new InvalidDataException($"Neutral manifest has duplicate auxiliary identity '{item.StableIdentity}'.");
        }

        foreach (AuxiliaryMediaDescriptor descriptor in auxiliaryHandoff)
        {
            if (IsGainMapDescriptor(descriptor) || descriptor.MaterializedArtifact == null || representedDescriptors.Contains(descriptor))
                continue;
            if (auxiliaryIdentities.Contains(descriptor.StableIdentity))
            {
                throw new InvalidDataException(
                    $"Materialized auxiliary '{descriptor.StableIdentity}' conflicts with a final Inspector identity.");
            }

            var auxiliaryAttempt = await CreateMaterializedAuxiliaryManifestAsync(
                descriptor,
                descriptor.MaterializedArtifact,
                "Auxiliary",
                GainMapRepresentation.None,
                workspace,
                cancellationToken).ConfigureAwait(false);
            if (auxiliaryAttempt.Failure is { } auxiliaryFailure) return ManifestFailure(auxiliaryFailure);
            manifest.Add(auxiliaryAttempt.Manifest!);
            if (!auxiliaryIdentities.Add(descriptor.StableIdentity))
                throw new InvalidDataException($"Neutral manifest has duplicate auxiliary identity '{descriptor.StableIdentity}'.");
        }

        // The primary row carries the bundle's single semantic GainMap state
        // for callers that still consume this compatibility enum.
        manifest[0] = manifest[0] with { GainMapRepresentation = gainMapRepresentation };

        ValidateFinalManifest(manifest, primaryBytes.ByteLength);
        return new NeutralManifestProjection(manifest, gainMapRepresentation, gainMapArtifact);
    }

    private static async Task<AuxManifestAttempt> CreateInspectedAuxiliaryManifestAsync(
        AuxiliaryMediaFacts item,
        AuxiliaryMediaDescriptor? descriptor,
        MediaArtifact? materializedArtifact,
        NeutralAuxiliaryRepresentation semanticRepresentation,
        string role,
        GainMapRepresentation gainMapRepresentation,
        PreservationOutcome fallbackOutcome,
        MediaArtifact ownerArtifact,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken)
    {
        string sha256 = item.Sha256;
        long byteLength = item.ByteLength;
        string path = ownerArtifact.Path;
        if (materializedArtifact != null)
        {
            ArtifactByteIdentity actual = await VerifyDescriptorArtifactAsync(
                descriptor ?? throw new InvalidDataException("Materialized auxiliary has no verified descriptor."),
                workspace,
                cancellationToken).ConfigureAwait(false);
            if (actual.Failure is { } failure) return new(null, failure);
            if (actual.ByteLength != item.ByteLength ||
                !string.Equals(actual.Sha256, item.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return new(null, new InvalidDataException($"Materialized auxiliary '{item.StableIdentity}' differs from final Inspector bytes."));
            }
            sha256 = actual.Sha256;
            byteLength = actual.ByteLength;
            path = materializedArtifact.Path;
        }

        return new(new NeutralArtifactManifest
        {
            Role = role,
            Path = path,
            Sha256 = sha256,
            // The final Inspector's stable identity is the identity of the
            // final semantic graph, not the source handoff descriptor.
            StableIdentity = item.StableIdentity,
            Semantic = item.Semantic,
            OwnerIdentity = item.OwnerIdentity,
            Relationship = item.Relationship,
            Representation = descriptor?.Representation ?? item.Representation,
            Ownership = item.Ownership,
            SourceOffset = descriptor?.SourceOffset ?? item.ByteOffset,
            SourceLength = descriptor?.SourceLength ?? item.ByteLength,
            SourceSha256 = descriptor?.SourceSha256 ?? item.Sha256,
            ByteLength = byteLength,
            ImageContainer = item.Container,
            ImageCodec = ImageCodecFromAuxiliaryCodec(item.Codec),
            AuxiliaryCodec = item.Codec,
            SemanticRepresentation = semanticRepresentation,
            OwnerByteOffset = item.Representation == AuxiliaryRepresentation.Embedded &&
                item.Ownership == AuxiliaryOwnership.Primary ? item.ByteOffset : null,
            PreservationOutcome = descriptor?.PreservationOutcome ?? fallbackOutcome,
            GainMapRepresentation = gainMapRepresentation
        });
    }

    private static async Task<AuxManifestAttempt> CreateMaterializedAuxiliaryManifestAsync(
        AuxiliaryMediaDescriptor descriptor,
        MediaArtifact artifact,
        string role,
        GainMapRepresentation gainMapRepresentation,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken)
    {
        ValidateCompleteDescriptor(descriptor, requireMaterializedArtifact: true);
        ArtifactByteIdentity actual = await VerifyDescriptorArtifactAsync(descriptor, workspace, cancellationToken)
            .ConfigureAwait(false);
        if (actual.Failure is { } failure) return new(null, failure);
        NeutralAuxiliaryRepresentation representation = role == "GainMap"
            ? NeutralAuxiliaryRepresentation.Detached
            : descriptor.Representation switch
            {
                AuxiliaryRepresentation.Materialized => NeutralAuxiliaryRepresentation.Materialized,
                AuxiliaryRepresentation.Detached => NeutralAuxiliaryRepresentation.Detached,
                _ => NeutralAuxiliaryRepresentation.Detached
            };
        ImageContainer container = descriptor.ImageContainer != ImageContainer.Unknown
            ? descriptor.ImageContainer
            : artifact.ImageContainer;
        if (container == ImageContainer.Unknown || descriptor.Codec == AuxiliaryCodec.Unknown)
            throw new InvalidDataException($"Materialized auxiliary '{descriptor.StableIdentity}' has unknown format facts.");

        return new(new NeutralArtifactManifest
        {
            Role = role,
            Path = artifact.Path,
            Sha256 = actual.Sha256,
            StableIdentity = AuxiliaryStableIdentity(descriptor.Semantic, actual.Sha256),
            Semantic = descriptor.Semantic,
            OwnerIdentity = descriptor.OwnerIdentity,
            Relationship = descriptor.Relationship,
            Representation = descriptor.Representation,
            Ownership = descriptor.Ownership,
            SourceOffset = descriptor.SourceOffset,
            SourceLength = descriptor.SourceLength,
            SourceSha256 = descriptor.SourceSha256,
            ByteLength = actual.ByteLength,
            ImageContainer = container,
            ImageCodec = ImageCodecFromAuxiliaryCodec(descriptor.Codec),
            AuxiliaryCodec = descriptor.Codec,
            SemanticRepresentation = representation,
            PreservationOutcome = descriptor.PreservationOutcome,
            GainMapRepresentation = gainMapRepresentation
        });
    }

    private static async Task<ArtifactByteIdentity> VerifyArtifactByteIdentityAsync(
        MediaArtifact artifact, IMediaWorkspace workspace, CancellationToken cancellationToken, string label)
    {
        if (workspace is not MediaWorkspace)
        {
            // Custom workspaces retain their existing injectable behavior.
            if (string.IsNullOrWhiteSpace(artifact.Path) || !File.Exists(artifact.Path))
                throw new InvalidDataException($"The {label} artifact is missing.");
            long length = new FileInfo(artifact.Path).Length;
            string hash = await workspace.ComputeFileSha256Async(artifact.Path, cancellationToken).ConfigureAwait(false);
            if (length <= 0 || !IsValidSha256(hash) || (artifact.ByteLength > 0 && artifact.ByteLength != length) ||
                (!string.IsNullOrWhiteSpace(artifact.Sha256) && !string.Equals(artifact.Sha256, hash, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"The {label} artifact bytes disagree with their recorded identity.");
            return new(hash, length);
        }
        if (cancellationToken.IsCancellationRequested) return new("", 0, Failure: new OperationCanceledException(cancellationToken));
        if (string.IsNullOrWhiteSpace(artifact.Path)) return new("", 0, Failure: new InvalidDataException($"The {label} artifact is missing."));
        using var source = SourceReadAttempt.Open(artifact.Path, 7);
        if (!source.Succeeded) return new("", 0, Failure: new IOException($"Cannot open {label} (system error {source.Error})."));
        if (!WindowsFileIdentity.TryCapture(source.Handle, out var identity, out int error) || identity!.IsReparsePoint || (identity.FileAttributes & 16) != 0)
            return new("", 0, Failure: new IOException($"Cannot verify {label} identity (system error {error})."));
        if (!source.TryGetLength(out long actualLength, out error))
            return new("", 0, Failure: new IOException($"Cannot read {label} length (system error {error})."));
        var hashAttempt = MediaFileHashAttempt.ComputeHeld(source.Handle, actualLength, cancellationToken);
        if (hashAttempt.Failure is { } hashFailure) return new("", 0, Failure: hashFailure);
        if (!source.TryGetLength(out long afterLength, out error) || afterLength != actualLength ||
            !WindowsFileIdentity.TryCapture(source.Handle, out var afterIdentity, out error) || !identity.Matches(afterIdentity!))
            return new("", 0, Failure: new IOException($"The {label} artifact changed during verification (system error {error})."));
        string actualSha256 = hashAttempt.Sha256!;
        if (actualLength <= 0 || !IsValidSha256(actualSha256) ||
            (artifact.ByteLength > 0 && artifact.ByteLength != actualLength) ||
            (!string.IsNullOrWhiteSpace(artifact.Sha256) && !string.Equals(artifact.Sha256, actualSha256, StringComparison.OrdinalIgnoreCase)))
            return new("", 0, Failure: new InvalidDataException($"The {label} artifact bytes disagree with their recorded identity."));
        return new(actualSha256, actualLength, identity);
    }

    private static async Task<ArtifactByteIdentity> VerifyDescriptorArtifactAsync(
        AuxiliaryMediaDescriptor descriptor,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken)
    {
        ValidateCompleteDescriptor(descriptor, requireMaterializedArtifact: true);
        MediaArtifact artifact = descriptor.MaterializedArtifact!;
        ArtifactByteIdentity actual = await VerifyArtifactByteIdentityAsync(
            artifact, workspace, cancellationToken, $"auxiliary '{descriptor.StableIdentity}'").ConfigureAwait(false);
        if (actual.Failure is not null) return actual;
        if (actual.ByteLength != descriptor.SourceLength ||
            !string.Equals(actual.Sha256, descriptor.SourceSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new("", 0, Failure: new InvalidDataException($"Materialized auxiliary '{descriptor.StableIdentity}' disagrees with its verified Inspector identity."));
        }
        return actual;
    }

    private static void ValidateCompleteDescriptor(
        AuxiliaryMediaDescriptor descriptor,
        bool requireMaterializedArtifact)
    {
        if (string.IsNullOrWhiteSpace(descriptor.StableIdentity) ||
            string.IsNullOrWhiteSpace(descriptor.Semantic) ||
            string.IsNullOrWhiteSpace(descriptor.OwnerIdentity) ||
            string.IsNullOrWhiteSpace(descriptor.Relationship) ||
            descriptor.SourceLength <= 0 || !IsValidSha256(descriptor.SourceSha256) ||
            descriptor.ImageContainer == ImageContainer.Unknown || descriptor.Codec == AuxiliaryCodec.Unknown ||
            (requireMaterializedArtifact && descriptor.MaterializedArtifact == null))
        {
            throw new InvalidDataException($"Auxiliary descriptor '{descriptor.StableIdentity}' is incomplete.");
        }
    }

    private static void ValidateFinalAuxiliaryFacts(AuxiliaryMediaFacts item, long ownerLength)
    {
        if (string.IsNullOrWhiteSpace(item.StableIdentity) || string.IsNullOrWhiteSpace(item.Semantic) ||
            string.IsNullOrWhiteSpace(item.OwnerIdentity) || string.IsNullOrWhiteSpace(item.Relationship) ||
            item.ByteLength <= 0 || !IsValidSha256(item.Sha256) ||
            item.Container == ImageContainer.Unknown || item.Codec == AuxiliaryCodec.Unknown ||
            item.Representation == AuxiliaryRepresentation.Materialized && item.ByteOffset < 0)
        {
            throw new InvalidDataException("Final Inspector auxiliary facts are incomplete.");
        }

        if (item.Representation == AuxiliaryRepresentation.Embedded && item.Ownership == AuxiliaryOwnership.Primary)
        {
            long end;
            try { end = checked(item.ByteOffset + item.ByteLength); }
            catch (OverflowException ex) { throw new InvalidDataException("Final Inspector auxiliary range overflows.", ex); }
            if (item.ByteOffset < 0 || end > ownerLength)
                throw new InvalidDataException("Final Inspector auxiliary range is outside its authoritative owner artifact.");
        }
    }

    private static AuxiliaryMediaFacts? ResolveFinalGainMap(
        SourceMediaFacts finalFacts,
        IReadOnlyList<AuxiliaryMediaFacts> finalItems)
    {
        if (finalFacts.GainMap is not { IsPresent: true } facts)
            return null;
        if (facts.AuxiliaryIndex >= finalFacts.AuxiliaryItems.Count)
            throw new InvalidDataException("Final GainMap does not identify an in-range Inspector auxiliary item.");
        AuxiliaryMediaFacts item = finalFacts.AuxiliaryItems[checked((int)facts.AuxiliaryIndex)];
        if (!item.IsPresent || item.ItemId != facts.ItemId || item.ByteOffset != facts.ByteOffset ||
            item.ByteLength != facts.ByteLength || item.Container != facts.Container ||
            item.Representation != facts.Representation || item.Ownership != facts.Ownership ||
            !string.Equals(item.Relationship, facts.Relationship, StringComparison.Ordinal) ||
            !string.Equals(item.Semantic, "GainMap", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Final GainMap item does not match its authoritative Inspector binding.");
        }
        if (!finalItems.Contains(item))
            throw new InvalidDataException("Final GainMap binding is not present in the inspected auxiliary graph.");
        return item;
    }

    private static void ValidateDescriptorAgainstFinalFacts(
        AuxiliaryMediaDescriptor descriptor,
        AuxiliaryMediaFacts item)
    {
        ValidateCompleteDescriptor(descriptor, requireMaterializedArtifact: false);
        if (!string.Equals(descriptor.Semantic, item.Semantic, StringComparison.Ordinal) ||
            !string.Equals(descriptor.Relationship, item.Relationship, StringComparison.Ordinal) ||
            descriptor.SourceLength != item.ByteLength ||
            !string.Equals(descriptor.SourceSha256, item.Sha256, StringComparison.OrdinalIgnoreCase) ||
            descriptor.ImageContainer != item.Container || descriptor.Codec != item.Codec ||
            descriptor.Ownership != item.Ownership)
        {
            throw new InvalidDataException(
                $"Handoff descriptor '{descriptor.StableIdentity}' disagrees with final Inspector semantic, relationship, or byte facts.");
        }
    }

    private static bool IsGainMapDescriptor(AuxiliaryMediaDescriptor descriptor) =>
        descriptor.ArtifactRole == MediaArtifactKind.GainMap ||
        string.Equals(descriptor.Semantic, "GainMap", StringComparison.Ordinal);

    private static bool IsGainMapFacts(AuxiliaryMediaFacts item) =>
        string.Equals(item.Semantic, "GainMap", StringComparison.Ordinal);

    private static ImageCodec ImageCodecFromAuxiliaryCodec(AuxiliaryCodec codec) => codec switch
    {
        AuxiliaryCodec.Jpeg => ImageCodec.Jpeg,
        AuxiliaryCodec.Hevc => ImageCodec.Hevc,
        _ => ImageCodec.Unknown
    };

    internal static string AuxiliaryStableIdentity(string semantic, string sha256)
    {
        if (string.IsNullOrWhiteSpace(semantic) || !IsValidSha256(sha256))
            throw new InvalidDataException("Auxiliary semantic identity requires a semantic name and content SHA-256.");
        return $"aux:{semantic}:sha256:{sha256.ToLowerInvariant()}";
    }

    private static void ValidateFinalManifest(IReadOnlyList<NeutralArtifactManifest> manifest, long primaryLength)
    {
        var stableIdentities = new HashSet<(string Role, string StableIdentity)>();
        foreach (NeutralArtifactManifest item in manifest)
        {
            if (string.IsNullOrWhiteSpace(item.Role) || string.IsNullOrWhiteSpace(item.StableIdentity) ||
                string.IsNullOrWhiteSpace(item.Semantic) || string.IsNullOrWhiteSpace(item.Relationship) ||
                item.ByteLength <= 0 || !IsValidSha256(item.Sha256) ||
                item.PreservationOutcome == PreservationOutcome.Unsupported ||
                item.SemanticRepresentation == NeutralAuxiliaryRepresentation.Unknown ||
                !stableIdentities.Add((item.Role, item.StableIdentity)))
            {
                throw new InvalidDataException("Neutral artifact manifest contains an incomplete, unsupported, or duplicate semantic row.");
            }
            if (item.Role is "PrimaryImage" or "MotionVideo")
            {
                if (item.Role == "PrimaryImage" &&
                    (item.ImageContainer == ImageContainer.Unknown || item.ImageCodec == ImageCodec.Unknown))
                    throw new InvalidDataException("Primary image manifest row is missing applicable format facts.");
                if (item.Role == "MotionVideo" &&
                    (item.VideoContainer == VideoContainer.Unknown || item.VideoCodec == VideoCodec.Unknown ||
                     string.IsNullOrWhiteSpace(item.OwnerIdentity)))
                    throw new InvalidDataException("Motion video manifest row is missing applicable format or owner facts.");
            }
            else if(item.Role=="OrdinaryMetadata")
            {
                if(item.Semantic!=OrdinaryMetadataPreservation.Semantic||item.Relationship!=OrdinaryMetadataPreservation.Relationship||
                    item.OwnerIdentity!="primary:0"||item.SemanticRepresentation!=NeutralAuxiliaryRepresentation.Materialized||
                    item.Ownership!=AuxiliaryOwnership.Primary||item.AuxiliaryCodec!=AuxiliaryCodec.Copy||
                    item.ImageContainer!=ImageContainer.Unknown||item.VideoContainer!=VideoContainer.Unknown||item.OwnerByteOffset is not null)
                    throw new InvalidDataException("Ordinary metadata manifest row has incompatible ownership, representation or byte semantics.");
            }
            else
            {
                if (item.ImageContainer == ImageContainer.Unknown || item.AuxiliaryCodec == AuxiliaryCodec.Unknown ||
                    string.IsNullOrWhiteSpace(item.OwnerIdentity))
                    throw new InvalidDataException($"Auxiliary manifest row '{item.StableIdentity}' is missing applicable format or owner facts.");
                if (item.OwnerByteOffset is long offset &&
                    (offset < 0 || item.ByteLength > primaryLength || offset > primaryLength - item.ByteLength))
                    throw new InvalidDataException($"Auxiliary manifest row '{item.StableIdentity}' has an out-of-range owner offset.");
            }
        }
    }
}
