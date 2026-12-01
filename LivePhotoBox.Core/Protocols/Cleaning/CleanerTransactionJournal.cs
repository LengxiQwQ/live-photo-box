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
    private sealed class CleanerTransactionJournal
    {
        // A pathname on the SAME VOLUME as every transaction-owned object
        // (workspace root; staging lives under it).  Used to resolve the
        // volume for the kernel-backed by-FileId gone-proof.  It must stay
        // resolvable for the whole transaction; the workspace root does.
        private readonly string _volumeProbePath;

        public CleanerTransactionJournal(string volumeProbePath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(volumeProbePath);
            _volumeProbePath = volumeProbePath;
        }

        public CleanerTransactionState State { get; private set; } = CleanerTransactionState.Initial;
        public StagingDirectoryOwnership? StagingDirectory { get; set; }
        public List<TransactionOwnedObject> PublishedPaths { get; } = [];
        public List<TransactionOwnedObject> StagedPaths { get; } = [];
        public List<Exception> RollbackExceptions { get; } = [];

        /// <summary>
        /// One identity-owned filesystem object tracked by this transaction.
        /// The proof state is intentionally explicit: only exact deletion or
        /// an observed zero link count can complete cleanup.
        /// </summary>
        public sealed class TransactionOwnedObject
        {
            public enum CleanupProofState
            {
                Active,
                ExactDeleted,
                ProvenUnlinked,
                CleanupUnproven
            }

            public TransactionOwnedObject(
                string stagedPath,
                MediaArtifactKind artifactRole,
                WindowsFileIdentity identity,
                bool published)
            {
                StagedPath = stagedPath;
                ArtifactRole = artifactRole;
                Identity = identity;
                IsPublished = published;
                PublishedPath = published ? stagedPath : null;
            }

            public MediaArtifactKind ArtifactRole { get; }
            public string StagedPath { get; }
            public string? PublishedPath { get; private set; }
            public bool IsPublished { get; private set; }
            public WindowsFileIdentity Identity { get; }
            public SafeFileHandle? RetainedHandle { get; private set; }
            public bool HandleAcquisitionAttempted { get; private set; }
            public CleanupProofState ProofState { get; set; } = CleanupProofState.Active;
            public string CurrentPath => IsPublished && PublishedPath != null ? PublishedPath : StagedPath;

            public void SetPublishedPath(string path) => PublishedPath = path;
            public void MarkPublished() => IsPublished = true;
            public void MarkHandleAcquisitionAttempted() => HandleAcquisitionAttempted = true;
            public void RetainHandle(SafeFileHandle handle) => RetainedHandle = handle;
            public void ReleaseHandle()
            {
                RetainedHandle?.Dispose();
                RetainedHandle = null;
            }
        }

        /// <summary>
        /// Ownership lease of the staging DIRECTORY itself.  The directory is a
        /// transaction-owned filesystem object like any staged file: a pathname
        /// that goes missing is NOT proof the directory object is gone (a
        /// foreign actor can rename it away while the object survives), and a
        /// foreign empty directory that later occupies the recorded pathname
        /// must never be deleted by pathname + emptiness alone.  The retained
        /// creator/ownership handle (BACKUP_SEMANTICS, identity captured from
        /// the creating handle, no reparse point) is the exact authority that
        /// survives rename-away.  It deliberately shares WRITE for Native
        /// staging; ValidationNamespaceLease is a second handle acquired
        /// after staging with the strict no-WRITE-share guarantee.
        /// </summary>
        public sealed class StagingDirectoryOwnership
        {
            public StagingDirectoryOwnership(string path)
            {
                Path = path;
            }

            public string Path { get; }
            public WindowsFileIdentity? Identity { get; private set; }
            public SafeFileHandle? RetainedHandle { get; private set; }
            public SafeFileHandle? ValidationNamespaceLease { get; private set; }
            public bool HandleAcquisitionAttempted { get; private set; }
            public TransactionOwnedObject.CleanupProofState ProofState { get; set; } = TransactionOwnedObject.CleanupProofState.Active;

            public void MarkHandleAcquisitionAttempted() => HandleAcquisitionAttempted = true;
            public void SetIdentity(WindowsFileIdentity identity) => Identity = identity;
            public void RetainHandle(SafeFileHandle handle) => RetainedHandle = handle;
            public void RetainValidationNamespaceLease(SafeFileHandle handle) => ValidationNamespaceLease = handle;
            public void ReleaseHandle()
            {
                RetainedHandle?.Dispose();
                RetainedHandle = null;
            }
            public void ReleaseValidationNamespaceLease()
            {
                ValidationNamespaceLease?.Dispose();
                ValidationNamespaceLease = null;
            }
        }

        // Failures recorded BEFORE Rollback() runs (e.g. a retained
        // exact-handle cleanup that could not prove deletion).  They are
        // permanent evidence: Rollback() clears its own transient working
        // list but seeds it with these entries first, so they can never be
        // wiped and always force RollbackFailed.
        private readonly List<Exception> _preRollbackFailures = [];

        public void SetState(CleanerTransactionState state) => State = state;

        public TransactionOwnedObject AddStagedRecord(
            string path,
            MediaArtifactKind artifactRole,
            WindowsFileIdentity identity)
        {
            TransactionOwnedObject record = new(path, artifactRole, identity, published: false);
            StagedPaths.Add(record);
            return record;
        }

        public TransactionOwnedObject AddPublishedRecord(
            string path,
            MediaArtifactKind artifactRole,
            WindowsFileIdentity identity)
        {
            TransactionOwnedObject record = new(path, artifactRole, identity, published: true);
            PublishedPaths.Add(record);
            return record;
        }

        public void RegisterPublishedRecord(TransactionOwnedObject record, string finalPath)
        {
            ArgumentNullException.ThrowIfNull(record);
            record.SetPublishedPath(finalPath);
            if (!PublishedPaths.Contains(record))
            {
                PublishedPaths.Add(record);
            }
        }

        public void MarkPublished(TransactionOwnedObject record)
        {
            ArgumentNullException.ThrowIfNull(record);
            record.MarkPublished();
            StagedPaths.Remove(record);
        }

        /// <summary>
        /// Acquires retained exact handles immediately after Native registry
        /// capture.  The normal path fails when acquisition is impossible; a
        /// failure-path capture records the proof gap and lets rollback surface
        /// it as CleanupUnproven instead of claiming a missing pathname is gone.
        /// </summary>
        public void AcquireRetainedHandles(
            Func<CleanerFailureStage, string?, Task>? faultHook,
            SourceProtocol protocol,
            bool failOnAcquisitionError)
        {
            foreach (TransactionOwnedObject record in StagedPaths.ToArray())
            {
                AcquireRetainedHandle(record, faultHook, protocol, failOnAcquisitionError);
            }
        }

        public void AcquireRetainedHandle(
            TransactionOwnedObject record,
            Func<CleanerFailureStage, string?, Task>? faultHook,
            SourceProtocol protocol,
            bool failOnAcquisitionError)
        {
            ArgumentNullException.ThrowIfNull(record);
            if (record.RetainedHandle is not null && !record.RetainedHandle.IsInvalid)
            {
                return;
            }

            // This seam runs before the path is converted to a retained handle,
            // allowing deterministic rename-away / injected-failure proofs.
            // Recovery after a failed first acquisition must not invoke the
            // seam a second time; the record carries that attempt state while
            // the original path/identity remains the only cleanup authority.
            bool firstAcquisitionAttempt = !record.HandleAcquisitionAttempted;
            record.MarkHandleAcquisitionAttempted();
            if (firstAcquisitionAttempt)
            {
                faultHook?.Invoke(
                    CleanerFailureStage.Staging,
                    HandleAcquisitionDetail(record, after: false)).GetAwaiter().GetResult();
            }

            SafeFileHandle handle;
            try
            {
                handle = WindowsOwnedFilePublisher.OpenOwnedStagedFile(record.StagedPath, record.Identity);
            }
            catch (Exception ex)
            {
                record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                if (!failOnAcquisitionError)
                {
                    return;
                }

                if (ex is CleanerException)
                {
                    throw;
                }

                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    $"Unable to retain exact ownership of staged {record.ArtifactRole} '{record.StagedPath}': {ex.Message}",
                    record.ArtifactRole,
                    ex);
            }

            // Assign before the after-acquisition seam.  If the seam renames
            // this object away and injects a failure, rollback still has exact
            // handle authority and never falls back to the pathname.
            record.RetainHandle(handle);
            faultHook?.Invoke(
                CleanerFailureStage.Staging,
                HandleAcquisitionDetail(record, after: true)).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Acquires the second directory handle that freezes the staging
        /// namespace for the validation-to-publish window.  The creator handle
        /// remains retained for directory ownership and continues to share
        /// WRITE for Native staging; this lease intentionally does not share
        /// WRITE.  Failure is fail-closed: validators must never run against a
        /// mutable namespace when publication is tied to retained handles.
        /// </summary>
        public void AcquireValidationNamespaceLease(SourceProtocol protocol)
        {
            StagingDirectoryOwnership ownership = StagingDirectory
                ?? throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    "Cannot establish the validation namespace lease because the transaction has no owned staging directory.");

            if (ownership.ValidationNamespaceLease is not null &&
                !ownership.ValidationNamespaceLease.IsInvalid)
            {
                return;
            }

            if (ownership.Identity is not { } expected)
            {
                throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    protocol,
                    "Cannot establish the validation namespace lease without an exact staging-directory identity.");
            }

            try
            {
                SafeFileHandle lease = WindowsOwnedFilePublisher.OpenValidationNamespaceLease(
                    ownership.Path,
                    expected);
                ownership.RetainValidationNamespaceLease(lease);
                VerifyRetainedStagedNamespace(ownership, protocol);
            }
            catch (CleanerException)
            {
                ownership.ReleaseValidationNamespaceLease();
                throw;
            }
            catch (Exception ex)
            {
                ownership.ReleaseValidationNamespaceLease();
                throw new CleanerException(
                    CleanerFailureCategory.LockedFile,
                    CleanerFailureStage.Staging,
                    protocol,
                    $"Unable to establish the strict validation namespace lease for '{ownership.Path}'; refusing best-effort validation: {ex.Message}",
                    innerException: ex);
            }
        }

        /// <summary>
        /// Closes the small acquisition-to-lease boundary before any
        /// path-based validator is allowed to run.  The retained handles are
        /// already the publication authority; this check only verifies that
        /// each staged pathname still resolves to that same object.  It is
        /// performed while the strict directory lease is held, so a foreign
        /// replacement cannot enter between the check and validation.  A
        /// mismatch or missing pathname is never treated as harmless.
        /// </summary>
        private void VerifyRetainedStagedNamespace(
            StagingDirectoryOwnership ownership,
            SourceProtocol protocol)
        {
            foreach (TransactionOwnedObject record in StagedPaths)
            {
                WindowsFileIdentity actual;
                try
                {
                    actual = WindowsFileIdentity.Capture(record.StagedPath);
                }
                catch (Exception ex)
                {
                    throw new CleanerException(
                        CleanerFailureCategory.ArtifactChangedSinceExtraction,
                        CleanerFailureStage.Staging,
                        protocol,
                        $"Retained staged {record.ArtifactRole} '{record.StagedPath}' no longer resolves during validation-namespace binding; refusing pathname validation.",
                        record.ArtifactRole,
                        ex);
                }

                if (actual.IsReparsePoint ||
                    actual.VolumeSerialNumber != record.Identity.VolumeSerialNumber ||
                    actual.FileIndex != record.Identity.FileIndex ||
                    actual.LinkCount != record.Identity.LinkCount)
                {
                    throw new CleanerException(
                        CleanerFailureCategory.ArtifactChangedSinceExtraction,
                        CleanerFailureStage.Staging,
                        protocol,
                        $"Retained staged {record.ArtifactRole} '{record.StagedPath}' is not the exact object held by this transaction; refusing pathname validation.",
                        record.ArtifactRole);
                }
            }
        }

        /// <summary>
        /// Releases only the strict validation lease.  The exact directory
        /// ownership handle remains until directory cleanup proof completes.
        /// </summary>
        public void ReleaseValidationNamespaceLease()
            => StagingDirectory?.ReleaseValidationNamespaceLease();

        /// <summary>
        /// Deletes the staging directory object with the strongest available
        /// authority.  File and directory cleanup share the same proof
        /// primitive: a successful FileDispositionInfo request is only an
        /// armed delete, never ObjectGone.  The directory is considered
        /// cleaned only after a retained exact handle is disposed and a
        /// definite-not-found exact-FileId probe succeeds.  Foreign children
        /// are never recursively deleted; a non-empty directory fails closed.
        /// </summary>
        public bool TryDeleteOwnedDirectory(out Exception? failure)
        {
            failure = null;
            StagingDirectoryOwnership? ownership = StagingDirectory;
            if (ownership is null)
            {
                return true;
            }
            if (ownership.ProofState is TransactionOwnedObject.CleanupProofState.ExactDeleted or
                TransactionOwnedObject.CleanupProofState.ProvenUnlinked)
            {
                return true;
            }

            SafeFileHandle? handle = ownership.RetainedHandle;
            if (handle is not null && !handle.IsInvalid)
            {
                try
                {
                    OwnedObjectCleanupProof proof =
                        WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                            handle,
                            ownership.Identity ?? throw new IOException(
                                $"Staging directory '{ownership.Path}' has no exact identity."),
                            _volumeProbePath,
                            out _);
                    ownership.ReleaseHandle();
                    if (proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked)
                    {
                        ownership.ProofState = proof == OwnedObjectCleanupProof.Gone
                            ? TransactionOwnedObject.CleanupProofState.ExactDeleted
                            : TransactionOwnedObject.CleanupProofState.ProvenUnlinked;
                        return true;
                    }

                    // Non-empty (foreign child present), ambiguous identity
                    // probe, or access denied: disposition success is not a
                    // gone-proof and the directory is left in place.
                    ownership.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    failure = new IOException(
                        $"Staging directory '{ownership.Path}' cleanup proof was {proof}; the exact directory may still exist and foreign children are left in place.");
                    return false;
                }
                catch (Exception ex)
                {
                    ownership.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    failure = new IOException($"Unable to delete staging directory '{ownership.Path}' through its retained handle: {ex.Message}", ex);
                    ownership.ReleaseHandle();
                    return false;
                }
            }

            // No retained directory handle: identity-verified pathname fallback.
            if (!Directory.Exists(ownership.Path))
            {
                failure = new IOException(
                    $"Staging directory '{ownership.Path}' is missing at its recorded pathname; without an exact directory authority its cleanup cannot be proven (PathMissing != DirectoryGone).");
                return false;
            }

            try
            {
                using SafeFileHandle fallbackHandle = WindowsOwnedFilePublisher.OpenOwnedDirectory(ownership.Path);
                WindowsFileIdentity current = WindowsFileIdentity.Capture(fallbackHandle);
                if (ownership.Identity is not { } expected ||
                    current.IsReparsePoint ||
                    (current.FileAttributes & 0x00000010u) == 0 ||
                    current.VolumeSerialNumber != expected.VolumeSerialNumber ||
                    current.FileIndex != expected.FileIndex ||
                    current.LinkCount != expected.LinkCount)
                {
                    failure = new IOException(
                        $"Refusing to delete '{ownership.Path}': the directory at this pathname is not the exact directory this transaction created (foreign-object protection).");
                    return false;
                }
                if (Directory.EnumerateFileSystemEntries(ownership.Path).Any())
                {
                    failure = new IOException(
                        $"Staging directory '{ownership.Path}' still contains entries not owned by this transaction; leaving them in place.");
                    return false;
                }
                OwnedObjectCleanupProof proof =
                    WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                        fallbackHandle,
                        expected,
                        _volumeProbePath,
                        out _);
                if (proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked)
                {
                    ownership.ProofState = proof == OwnedObjectCleanupProof.Gone
                        ? TransactionOwnedObject.CleanupProofState.ExactDeleted
                        : TransactionOwnedObject.CleanupProofState.ProvenUnlinked;
                    return true;
                }
                ownership.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                failure = new IOException(
                    $"Staging directory '{ownership.Path}' cleanup proof was {proof}; disposition success is not ObjectGone proof.");
                return false;
            }
            catch (Exception ex)
            {
                failure = new IOException($"Refusing to delete '{ownership.Path}': {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// Cleans a published object through its retained exact handle.  A
        /// failed disposition is successful only when that handle proves zero
        /// links; otherwise CleanupUnproven is permanent rollback evidence.
        /// </summary>
        public void CleanupRetainedObjectOrRecordFailure(TransactionOwnedObject record)
        {
            if (record.ProofState is TransactionOwnedObject.CleanupProofState.ExactDeleted or
                TransactionOwnedObject.CleanupProofState.ProvenUnlinked)
            {
                return;
            }

            SafeFileHandle? handle = record.RetainedHandle;
            if (handle is null || handle.IsInvalid)
            {
                record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                AddRollbackFailure(
                    $"Unable to delete transaction-owned {record.ArtifactRole} '{record.CurrentPath}' through its retained handle because no valid handle remains.");
                return;
            }

            try
            {
                // Delete through the retained exact handle and obtain an
                // OBJECT-based cleanup proof.  Gone (single-link + armed + no
                // resolvable FileId) or Unlinked (LinkCount == 0) are the only
                // proofs that allow the object to be considered cleaned;
                // AliasAlive and Unknown must fail closed (RollbackFailed) —
                // never report RolledBack while the owned object may still
                // exist under a foreign alias.
                OwnedObjectCleanupProof proof =
                    WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                        handle, record.Identity, _volumeProbePath, out _);
                record.ReleaseHandle();
                if (proof == OwnedObjectCleanupProof.Gone)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.ExactDeleted;
                }
                else if (proof == OwnedObjectCleanupProof.Unlinked)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.ProvenUnlinked;
                }
                else if (proof == OwnedObjectCleanupProof.AliasAlive)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    AddRollbackFailure(
                        $"Disposition was armed on transaction-owned {record.ArtifactRole} but the exact object (FileId {record.Identity.FileIndex:X}) still exists under an external hard-link alias; cleanup is unproven.");
                }
                else
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    AddRollbackFailure(
                        $"Unable to prove cleanup of transaction-owned {record.ArtifactRole} '{record.CurrentPath}' through its retained handle; the object may still exist after a pathname takeover.");
                }
            }
            catch (Exception ex)
            {
                record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                AddRollbackFailure(
                    $"Unable to delete transaction-owned {record.ArtifactRole} '{record.CurrentPath}' through its retained handle: {ex.Message}");
            }
        }

        /// <summary>
        /// Records a rollback failure from outside the <see cref="Rollback"/>
        /// loop (e.g. an exact-handle cleanup that could not prove deletion of
        /// a transaction-owned object).  These entries are PERMANENT evidence:
        /// <see cref="Rollback"/> clears its own transient working list but
        /// seeds it with these pre-rollback failures first, so a retained
        /// exact-handle cleanup failure can never be wiped and always forces
        /// RollbackFailed — a false "RolledBack" can never be reported while
        /// a transaction-owned object may still exist.
        /// </summary>
        public void AddRollbackFailure(string message)
        {
            _preRollbackFailures.Add(new IOException(message));
        }

        public void Rollback(Func<CleanerFailureStage, string?, Task>? faultHook, SourceProtocol protocol)
        {
            State = CleanerTransactionState.RollingBack;
            RollbackExceptions.Clear();
            // Seed with permanent pre-rollback failures FIRST: entries added
            // by AddRollbackFailure (e.g. a retained exact-handle cleanup
            // that could not prove deletion of a transaction-owned object)
            // must survive this reset.  Otherwise the pathname fallback below
            // could observe NOT_FOUND at every recorded path and falsely
            // report RolledBack while the transaction-owned object is still
            // alive under another pathname.
            RollbackExceptions.AddRange(_preRollbackFailures);

            // A pre-rename publication record and its staged record may refer
            // to the same object. Process each object once, so a cleanup seam
            // has one observable hit and disposition is never duplicated.
            var records = new List<TransactionOwnedObject>();
            foreach (TransactionOwnedObject record in PublishedPaths.Concat(StagedPaths))
            {
                if (!records.Contains(record))
                {
                    records.Add(record);
                }
            }

            foreach (TransactionOwnedObject record in records)
            {
                if (record.ProofState is TransactionOwnedObject.CleanupProofState.ExactDeleted or
                    TransactionOwnedObject.CleanupProofState.ProvenUnlinked)
                {
                    continue;
                }

                try
                {
                    faultHook?.Invoke(CleanerFailureStage.Rollback, record.CurrentPath).GetAwaiter().GetResult();
                    DeleteExactObjectOrRecordFailure(record, RollbackExceptions);
                }
                catch (Exception ex)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    RollbackExceptions.Add(new IOException(
                        $"Failed to rollback transaction-owned {record.ArtifactRole} '{record.CurrentPath}': {ex.Message}", ex));
                }
            }

            // 3. Remove the staging directory only when it holds nothing but
            //    our own leftovers; foreign children are never deleted.  The
            //    directory is an owned object: a missing pathname is NOT proof
            //    it is gone, and a foreign directory occupying the pathname is
            //    never deleted (identity is verified from an exact handle).
            if (StagingDirectory is not null)
            {
                try
                {
                    faultHook?.Invoke(CleanerFailureStage.Rollback, StagingDirectory.Path).GetAwaiter().GetResult();
                    RemoveStagingDirectoryIfOwned(RollbackExceptions);
                }
                catch (Exception ex)
                {
                    RollbackExceptions.Add(new IOException($"Failed to rollback staging directory '{StagingDirectory.Path}': {ex.Message}", ex));
                }
            }

            if (RollbackExceptions.Count > 0)
            {
                State = CleanerTransactionState.RollbackFailed;
                throw new CleanerException(
                    CleanerFailureCategory.RollbackFailed,
                    CleanerFailureStage.Rollback,
                    protocol,
                    $"Rollback failed to clean up transient artifacts: {string.Join("; ", RollbackExceptions.Select(e => e.Message))}",
                    innerException: new AggregateException(RollbackExceptions));
            }

            State = CleanerTransactionState.RolledBack;
        }

        /// <summary>
        /// Deletes one owned object. A retained handle is always preferred.
        /// For a path-only record, NOT_FOUND is CleanupUnproven — there is no
        /// prior proof that the object was unlinked, so it must force
        /// RollbackFailed. Identity mismatch and all open/disposition errors
        /// are fail-closed and leave foreign objects untouched.
        ///
        /// A disposition SUCCESS is not by itself "object gone": after the
        /// final lease closes, the exact FileId is queried through the kernel
        /// (FILE_OPEN_BY_FILE_ID).  If the object is still resolvable it is
        /// alive under a foreign hard-link alias and cleanup is unproven —
        /// the transaction must report RollbackFailed instead of a false
        /// RolledBack while the owned object still exists.
        /// </summary>
        private void DeleteExactObjectOrRecordFailure(
            TransactionOwnedObject record,
            List<Exception> exceptions)
        {
            if (record.ProofState is TransactionOwnedObject.CleanupProofState.ExactDeleted or
                TransactionOwnedObject.CleanupProofState.ProvenUnlinked)
            {
                return;
            }

            SafeFileHandle? retainedHandle = record.RetainedHandle;
            if (retainedHandle is not null && !retainedHandle.IsInvalid)
            {
                try
                {
                    OwnedObjectCleanupProof proof =
                        WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                            retainedHandle, record.Identity, _volumeProbePath, out _);
                    // Make the proven delete visible to the staging-dir
                    // emptiness check.  Until this final lease closes,
                    // Windows may still enumerate the delete-pending name.
                    record.ReleaseHandle();
                    if (proof == OwnedObjectCleanupProof.Gone)
                    {
                        record.ProofState = TransactionOwnedObject.CleanupProofState.ExactDeleted;
                    }
                    else if (proof == OwnedObjectCleanupProof.Unlinked)
                    {
                        record.ProofState = TransactionOwnedObject.CleanupProofState.ProvenUnlinked;
                    }
                    else if (proof == OwnedObjectCleanupProof.AliasAlive)
                    {
                        record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                        exceptions.Add(new IOException(
                            $"Disposition was armed on transaction-owned {record.ArtifactRole} but the exact object (FileId {record.Identity.FileIndex:X}) still exists under an external hard-link alias; cleanup is unproven."));
                    }
                    else
                    {
                        record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                        exceptions.Add(new IOException(
                            $"Unable to prove cleanup of exact transaction-owned {record.ArtifactRole} '{record.CurrentPath}' through its retained handle; the object may still exist after a pathname takeover."));
                    }
                }
                catch (Exception ex)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    exceptions.Add(new IOException(
                        $"Unable to delete exact transaction-owned {record.ArtifactRole} '{record.CurrentPath}' through its retained handle: {ex.Message}", ex));
                }
                return;
            }

            string path = record.CurrentPath;
            try
            {
                using SafeFileHandle handle = OpenForExactDelete(path);
                if (handle.IsInvalid)
                {
                    int win32Error = Marshal.GetLastWin32Error();
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    exceptions.Add(new IOException(
                        $"Unable to prove cleanup of transaction-owned {record.ArtifactRole} '{path}' (Win32 error {win32Error}; including NOT_FOUND/PATH_NOT_FOUND). A missing pathname without prior proof is CleanupUnproven."));
                    return;
                }

                WindowsFileIdentity current = WindowsFileIdentity.Capture(handle);
                if (current.IsReparsePoint ||
                    current.VolumeSerialNumber != record.Identity.VolumeSerialNumber ||
                    current.FileIndex != record.Identity.FileIndex ||
                    current.LinkCount != 1)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    exceptions.Add(new IOException(
                        $"Refusing to delete '{path}': the filesystem object no longer matches the identity this transaction captured (foreign-object protection)."));
                    return;
                }

                // The pathname re-opened the EXACT owned object; delete it and
                // obtain the same object-based proof.  The pathname only helped
                // re-discover the object — it never becomes the ownership
                // authority, and a pathname that no longer resolves stays
                // CleanupUnproven (handled above by the IsInvalid branch).
                OwnedObjectCleanupProof proof =
                    WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                        handle, record.Identity, _volumeProbePath, out _);
                handle.Dispose();
                if (proof == OwnedObjectCleanupProof.Gone)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.ExactDeleted;
                }
                else if (proof == OwnedObjectCleanupProof.Unlinked)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.ProvenUnlinked;
                }
                else if (proof == OwnedObjectCleanupProof.AliasAlive)
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    exceptions.Add(new IOException(
                        $"Disposition was armed on transaction-owned {record.ArtifactRole} '{path}' but the exact object (FileId {record.Identity.FileIndex:X}) still exists under an external hard-link alias; cleanup is unproven."));
                }
                else
                {
                    record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                    exceptions.Add(new IOException(
                        $"Unable to prove cleanup of exact transaction-owned {record.ArtifactRole} '{path}': the object may still exist under a foreign alias or could not be deleted."));
                }
            }
            catch (Exception ex)
            {
                record.ProofState = TransactionOwnedObject.CleanupProofState.CleanupUnproven;
                exceptions.Add(new IOException($"Refusing to delete '{path}': {ex.Message}", ex));
            }
        }

        public void DisposeOwnedHandles()
        {
            var records = new List<TransactionOwnedObject>();
            foreach (TransactionOwnedObject record in PublishedPaths.Concat(StagedPaths))
            {
                if (!records.Contains(record))
                {
                    records.Add(record);
                }
            }

            foreach (TransactionOwnedObject record in records)
            {
                record.ReleaseHandle();
            }

            StagingDirectory?.ReleaseValidationNamespaceLease();
            StagingDirectory?.ReleaseHandle();
        }

        private static string HandleAcquisitionDetail(TransactionOwnedObject record, bool after)
        {
            if (record.ArtifactRole == MediaArtifactKind.PrimaryImage)
            {
                return after ? "ImageHandleAcquired" : "BeforeImageHandleAcquisition";
            }

            if (record.ArtifactRole == MediaArtifactKind.MotionVideo)
            {
                return after ? "VideoHandleAcquired" : "BeforeVideoHandleAcquisition";
            }

            return after ? "AuxiliaryHandleAcquired" : "BeforeAuxiliaryHandleAcquisition";
        }

        private static SafeFileHandle OpenForExactDelete(string path)
        {
            return CreateFileForDelete(
                path,
                DeleteAccess,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                OpenReparsePoint,
                IntPtr.Zero);
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileForDelete(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        private const uint DeleteAccess = 0x00010000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint FileShareDelete = 0x00000004;
        private const uint OpenExisting = 3;
        private const uint OpenReparsePoint = 0x00200000;

        /// <summary>
        /// Removes the staging directory during rollback.  A missing pathname
        /// is NOT proof the directory object is gone (rename-away keeps the
        /// object alive), and a foreign directory occupying the recorded
        /// pathname is never deleted (identity is verified from an exact
        /// handle).  The directory is deleted only when it is empty; any
        /// remaining entry is foreign and left in place (recorded).  Failure
        /// is recorded so the transaction ends RollbackFailed, never a false
        /// RolledBack while a transaction-created directory may still exist.
        /// </summary>
        private void RemoveStagingDirectoryIfOwned(List<Exception> exceptions)
        {
            if (TryDeleteOwnedDirectory(out Exception? failure))
            {
                return;
            }
            if (failure is not null)
            {
                exceptions.Add(failure);
            }
        }
    }
}
