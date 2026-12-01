using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
namespace LivePhotoBox.Protocols.Cleaning;

public sealed partial class SourceProtocolCleaner
{
    /// <summary>
    /// After a staging invoker throws (exception or cancellation), the Native
    /// side may have partially written staged outputs.  Ownership comes ONLY
    /// from the Native staged-output registry (identities captured from the
    /// creating handle at publish time).  This failure path reads that
    /// registry and records exactly the objects the Native side proved it
    /// created.  An expected staging pathname (stagedImgPath / stagedVidPath)
    /// or any file that merely appears inside the staging directory never
    /// constitutes ownership by itself: rollback can never delete an object
    /// this transaction did not prove it created.
    /// </summary>
    private static void CaptureNativeStagedOutputs(
        nint contextHandle,
        ICleanupNativeBackend backend,
        CleanerTransactionJournal journal,
        string stagingDir,
        string stagedImgPath,
        string? stagedVidPath,
        Func<CleanerFailureStage, string?, Task>? faultHook,
        SourceProtocol protocol)
    {
        if (contextHandle == nint.Zero)
        {
            return;
        }

        IReadOnlyList<NativeCleanService.CleanStagedOutputRecord> native;
        try
        {
            native = NativeCleanService.QueryStagedOutputs(contextHandle, backend);
        }
        catch (Exception ex)
        {
            // A failure-path registry query is itself part of the ownership
            // proof.  Without it we cannot know whether Native created an
            // object that was subsequently renamed away, so never allow the
            // transaction to claim RolledBack on pathname absence alone.
            journal.AddRollbackFailure(
                $"Unable to recover Native staged-output ownership registry after a staging failure; rollback ownership is unproven: {ex.Message}");
            return;
        }

        try
        {
            ValidateNativeStagedRegistry(
                native,
                stagingDir,
                stagedImgPath,
                stagedVidPath,
                protocol,
                requireExpectedOutputs: false);
        }
        catch (CleanerException ex)
        {
            // A malformed or ambiguous failure-path registry is itself a
            // proof gap.  Never let the subsequent directory cleanup observe
            // an empty namespace and declare the transaction RolledBack.
            journal.AddRollbackFailure(
                $"Native staged-output ownership registry could not be reconciled after the staging failure; rollback ownership is unproven: {ex.Message}");
            return;
        }

        foreach (var rec in native)
        {
            // Recovery can observe the same Native registry entry that was
            // already admitted before the staging invoker cancelled.  That
            // exact replay is reconciliation, not a second ownership claim;
            // only the failure path may reconcile it, and only when the
            // path/role/FileId identity is byte-for-byte the same.  Normal
            // admission below keeps duplicate records fail-closed.
            AddNativeStagedRecord(journal, rec, allowExactReconcile: true);
        }

        // Convert every registry identity to a retained, identity-verified
        // Managed handle before the failure escapes the staging boundary.  A
        // failure-path query may observe a pathname that was already renamed or
        // replaced; retain the record as unproven and let rollback fail closed
        // rather than treating a missing pathname as proof of cleanup.
        journal.AcquireRetainedHandles(faultHook, protocol, failOnAcquisitionError: false);

        // The staging-directory handle was already retained at atomic
        // creation; nothing further to acquire on the failure path.
    }

    /// <summary>
    /// The Native cleaner must report ownership of every staged output it was
    /// asked to produce.  A staged file that is not on the Native registry is
    /// fail-closed: this transaction refuses to claim a filesystem object the
    /// Native side did not prove it created.
    /// </summary>
    private static void ApplyNativeStagedOwnership(
        CleanupPlanAttempt planAttempt,
        CleanerTransactionJournal journal,
        string stagingDir,
        string stagedImgPath,
        string? stagedVidPath,
        Func<CleanerFailureStage, string?, Task>? faultHook,
        SourceProtocol protocol)
    {
        ArgumentNullException.ThrowIfNull(planAttempt);
        IReadOnlyList<NativeCleanService.CleanStagedOutputRecord> native;
        try
        {
            native = NativeCleanService.QueryStagedOutputs(planAttempt);
        }
        catch (Exception ex)
        {
            // A registry read failure leaves Native ownership unknown.  Keep
            // this evidence permanently attached to the transaction so a
            // later empty staging directory cannot turn an untracked,
            // renamed-away Native object into a false RolledBack result.
            journal.AddRollbackFailure(
                $"Unable to read Native staged-output ownership registry after a successful staging operation; rollback ownership is unproven: {ex.Message}");
            throw;
        }

        // The registry is a security boundary, not a best-effort list.  It
        // must contain exactly the output role/path pairs this invocation
        // requested.  In particular, duplicate records, shadow paths,
        // unexpected roles, and records outside this transaction's staging
        // directory are rejected before any record is turned into cleanup or
        // publication authority.
        try
        {
            ValidateNativeStagedRegistry(
                native,
                stagingDir,
                stagedImgPath,
                stagedVidPath,
                protocol,
                requireExpectedOutputs: true);
        }
        catch (CleanerException ex)
        {
            // Missing, malformed, shadowed, or otherwise ambiguous registry
            // data cannot be treated as proof that no owned output exists.
            // Preserve the failure across Rollback()'s transient exception
            // reset, even if a foreign actor has already moved the output
            // away and left the staging directory empty.
            journal.AddRollbackFailure(
                $"Native staged-output ownership registry was not admissible; rollback ownership is unproven: {ex.Message}");
            throw;
        }

        foreach (var rec in native)
        {
            AddNativeStagedRecord(journal, rec);
        }

        // This is intentionally part of the immediate post-Native capture
        // boundary.  Preservation, validation, post-clean inspection and final
        // commit must all use these same retained exact handles.
        journal.AcquireRetainedHandles(faultHook, protocol, failOnAcquisitionError: true);

        // The staging directory handle was already retained at atomic
        // creation (identity captured from the creating handle); it stays
        // retained until the directory object is exact-cleaned before commit.
    }

    private static CleanerTransactionJournal.TransactionOwnedObject AddNativeStagedRecord(
        CleanerTransactionJournal journal,
        NativeCleanService.CleanStagedOutputRecord rec,
        bool allowExactReconcile = false)
    {
        if (string.IsNullOrEmpty(rec.FinalPath))
        {
            throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.Staging,
                SourceProtocol.Unknown,
                "Native cleaner reported an owned staged output without a path.");
        }

        if (rec.ArtifactRole is not (MediaArtifactKind.PrimaryImage or MediaArtifactKind.MotionVideo) ||
            rec.AuxiliaryIndex != uint.MaxValue ||
            rec.VolumeSerial == 0 ||
            rec.FileIndex == 0 ||
            rec.LinkCount == 0)
        {
            throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.Staging,
                SourceProtocol.Unknown,
                $"Native cleaner reported malformed staged-output ownership for '{rec.FinalPath}'; refusing to claim it.");
        }

        CleanerTransactionJournal.TransactionOwnedObject? existing =
            journal.StagedPaths.FirstOrDefault(r => PathEquals(r.StagedPath, rec.FinalPath));
        if (existing != null)
        {
            if (allowExactReconcile &&
                existing.ArtifactRole == rec.ArtifactRole &&
                existing.Identity.VolumeSerialNumber == rec.VolumeSerial &&
                existing.Identity.FileIndex == rec.FileIndex &&
                existing.Identity.LinkCount == rec.LinkCount)
            {
                // A failure-path registry query is allowed to replay the
                // exact record admitted immediately before cancellation.  Do
                // not create a second journal object: rollback must retain a
                // single cleanup authority and a single acquisition state.
                return existing;
            }

            throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.Staging,
                SourceProtocol.Unknown,
                $"Native cleaner reported duplicate staged-output ownership for '{rec.FinalPath}'; refusing ambiguous cleanup authority.");
        }
        var identity = new WindowsFileIdentity
        {
            VolumeSerialNumber = rec.VolumeSerial,
            FileIndex = rec.FileIndex,
            LinkCount = rec.LinkCount,
            FileAttributes = 0
        };
        return journal.AddStagedRecord(rec.FinalPath, (MediaArtifactKind)rec.ArtifactRole, identity);
    }

    /// <summary>
    /// Validates the Native staged-output registry before any record can enter
    /// the transaction journal.  The registry is expected to contain only the
    /// primary-image and optional motion-video outputs of this invocation;
    /// auxiliary/shadow records have no corresponding publication authority in
    /// this cleaner call and therefore fail closed.  Paths are normalized and
    /// required to be exact children of the atomically-created staging
    /// namespace, not merely strings that happen to share a prefix.
    /// </summary>
    internal static void ValidateNativeStagedRegistry(
        IReadOnlyList<NativeCleanService.CleanStagedOutputRecord> native,
        string stagingDir,
        string stagedImgPath,
        string? stagedVidPath,
        SourceProtocol protocol,
        bool requireExpectedOutputs)
    {
        ArgumentNullException.ThrowIfNull(native);

        string normalizedStagingDir;
        var expected = new Dictionary<string, MediaArtifactKind>(StringComparer.OrdinalIgnoreCase);
        try
        {
            normalizedStagingDir = Path.GetFullPath(stagingDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            expected.Add(Path.GetFullPath(stagedImgPath), MediaArtifactKind.PrimaryImage);
            if (stagedVidPath != null)
            {
                expected.Add(Path.GetFullPath(stagedVidPath), MediaArtifactKind.MotionVideo);
            }
        }
        catch (Exception ex)
        {
            throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.Staging,
                protocol,
                "Unable to normalize the Native staged-output namespace; refusing to trust registry paths.",
                innerException: ex);
        }

        string namespacePrefix = normalizedStagingDir + Path.DirectorySeparatorChar;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenRoles = new HashSet<MediaArtifactKind>();

        foreach (NativeCleanService.CleanStagedOutputRecord rec in native)
        {
            if (string.IsNullOrWhiteSpace(rec.FinalPath))
            {
                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    "Native cleaner reported a staged-output registry record without a path.");
            }

            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(rec.FinalPath);
            }
            catch (Exception ex)
            {
                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    $"Native cleaner reported an invalid staged-output path '{rec.FinalPath}'; refusing registry authority.",
                    innerException: ex);
            }

            if (!normalizedPath.StartsWith(namespacePrefix, StringComparison.OrdinalIgnoreCase) ||
                !seenPaths.Add(normalizedPath))
            {
                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    $"Native cleaner reported a staged-output path outside the exact staging namespace or a duplicate path: '{rec.FinalPath}'.");
            }

            if (rec.ArtifactRole is not (MediaArtifactKind.PrimaryImage or MediaArtifactKind.MotionVideo) ||
                rec.AuxiliaryIndex != uint.MaxValue ||
                rec.VolumeSerial == 0 ||
                rec.FileIndex == 0 ||
                rec.LinkCount == 0)
            {
                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    $"Native cleaner reported malformed staged-output identity/role metadata for '{rec.FinalPath}'; refusing registry authority.");
            }

            if (!expected.TryGetValue(normalizedPath, out MediaArtifactKind expectedRole) ||
                expectedRole != rec.ArtifactRole ||
                !seenRoles.Add(rec.ArtifactRole))
            {
                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    $"Native cleaner staged-output registry does not match the expected role/path binding for '{rec.FinalPath}'; refusing shadow or ambiguous authority.");
            }
        }

        if (requireExpectedOutputs)
        {
            foreach (KeyValuePair<string, MediaArtifactKind> pair in expected)
            {
                if (!seenPaths.Contains(pair.Key))
                {
                    throw new CleanerException(
                        CleanerFailureCategory.OutputCreateFailed,
                        CleanerFailureStage.Staging,
                        protocol,
                        $"Native cleaner did not report ownership of expected staged {pair.Value} '{pair.Key}'; refusing pathname-only ownership.");
                }
            }
        }
    }

    private static bool PathEquals(string? a, string? b)
        => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static CleanerTransactionJournal.TransactionOwnedObject RequireRegisteredStagedObject(
        CleanerTransactionJournal journal,
        string path)
    {
        CleanerTransactionJournal.TransactionOwnedObject? rec =
            journal.StagedPaths.FirstOrDefault(r => PathEquals(r.StagedPath, path));
        if (rec is null)
        {
            throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"No native-registered ownership for staged '{path}'; refusing to publish an object this transaction did not prove it created.");
        }
        if (rec.RetainedHandle is null || rec.RetainedHandle.IsInvalid)
        {
            throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.Commit,
                SourceProtocol.Unknown,
                $"Native-registered staged object '{path}' has no retained exact ownership handle; refusing pathname-only publish.");
        }
        return rec;
    }

    private static bool IsValidSha256(string? sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || sha.Length != 64) return false;
        bool nonZero = false;
        for (int i = 0; i < 64; i++)
        {
            char c = sha[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
            if (c != '0') nonZero = true;
        }
        return nonZero;
    }

    private static async Task VerifyArtifactIntegrityAsync(
        MediaArtifact artifact,
        string roleName,
        SourceProtocol protocol,
        CancellationToken cancellationToken,
        bool requireFileIdentity = false)
    {
        if (!File.Exists(artifact.Path))
        {
            throw new CleanerException(
                CleanerFailureCategory.ArtifactFactMismatch,
                CleanerFailureStage.ArtifactVerification,
                protocol,
                $"{roleName} artifact file does not exist at '{artifact.Path}'.");
        }

        var fi = new FileInfo(artifact.Path);
        if (artifact.ByteLength > 0 && fi.Length != artifact.ByteLength)
        {
            throw new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.ArtifactVerification,
                protocol,
                $"{roleName} artifact length changed since extraction: declared {artifact.ByteLength} bytes, found {fi.Length} bytes.");
        }

        if (!IsValidSha256(artifact.Sha256))
        {
            throw new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.ArtifactVerification,
                protocol,
                $"{roleName} artifact SHA-256 is missing, malformed, or all-zeroes: '{artifact.Sha256}'.");
        }

        if (requireFileIdentity && artifact.FileIdentity == null)
        {
            throw new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.ArtifactVerification,
                protocol,
                $"{roleName} artifact is missing the Windows file identity captured at extraction.",
                artifact.Kind);
        }

        if (artifact.FileIdentity != null)
        {
            WindowsFileIdentity currentIdentity;
            try
            {
                currentIdentity = WindowsFileIdentity.Capture(artifact.Path);
            }
            catch (Exception ex)
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.ArtifactVerification,
                    protocol,
                    $"Unable to revalidate the Windows file identity for {roleName} artifact '{artifact.Path}'.",
                    artifact.Kind,
                    ex);
            }

            if (currentIdentity.IsReparsePoint ||
                !currentIdentity.Matches(artifact.FileIdentity) ||
                currentIdentity.LinkCount != 1)
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.ArtifactVerification,
                    protocol,
                    $"{roleName} artifact is not the same Windows file object captured at extraction.",
                    artifact.Kind);
            }
        }

        using var fs = new FileStream(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sha = SHA256.Create();
        byte[] hash = await sha.ComputeHashAsync(fs, cancellationToken).ConfigureAwait(false);
        string actualSha = Convert.ToHexString(hash);

        if (!string.Equals(actualSha, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.ArtifactVerification,
                protocol,
                $"{roleName} artifact SHA-256 changed since extraction: declared '{artifact.Sha256}', found '{actualSha}'.");
        }
    }

    private static async Task VerifyAuxiliaryArtifactIntegrityAsync(
        ExtractedMediaBundle bundle,
        SourceProtocol protocol,
        CancellationToken cancellationToken)
    {
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (AuxiliaryMediaDescriptor descriptor in bundle.AuxiliaryMedia)
        {
            if (string.IsNullOrWhiteSpace(descriptor.StableIdentity) ||
                !identities.Add(descriptor.StableIdentity))
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.ArtifactVerification,
                    protocol,
                    $"Auxiliary descriptor identity is missing or duplicated: '{descriptor.StableIdentity}'.",
                    MediaArtifactKind.AuxiliaryItem);
            }

            if (descriptor.Representation == AuxiliaryRepresentation.Materialized &&
                descriptor.MaterializedArtifact == null)
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.ArtifactVerification,
                    protocol,
                    $"Materialized auxiliary '{descriptor.StableIdentity}' has no materialized artifact.",
                    descriptor.ArtifactRole);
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
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.ArtifactVerification,
                    protocol,
                    $"Auxiliary '{descriptor.StableIdentity}' has mismatched artifact role {artifact.Kind}; expected {expectedKind}.",
                    descriptor.ArtifactRole);
            }

            await VerifyArtifactIntegrityAsync(
                artifact,
                $"Auxiliary:{descriptor.StableIdentity}",
                protocol,
                cancellationToken).ConfigureAwait(false);

            if (!IsValidSha256(descriptor.SourceSha256) ||
                !string.Equals(artifact.Sha256, descriptor.SourceSha256, StringComparison.OrdinalIgnoreCase) ||
                (descriptor.SourceLength > 0 && artifact.ByteLength != descriptor.SourceLength))
            {
                throw new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.ArtifactVerification,
                    protocol,
                    $"Auxiliary '{descriptor.StableIdentity}' no longer matches its Inspector-confirmed source identity.",
                    descriptor.ArtifactRole);
            }
        }
    }
}
