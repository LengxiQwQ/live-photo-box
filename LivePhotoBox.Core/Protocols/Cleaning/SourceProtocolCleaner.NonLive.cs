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
    private static async Task<ProtocolCleanResult> ExecuteNonLiveNoOpAsync(
        ExtractedMediaBundle bundle,
        IMediaWorkspace workspace,
        CleanerTransactionJournal journal,
        Stopwatch sw,
        Func<CleanerFailureStage, string?, Task>? faultHook,
        CancellationToken cancellationToken)
    {
        journal.SetState(CleanerTransactionState.Staging);

        string imgExt = bundle.PrimaryImage.ImageContainer == ImageContainer.Heic ? ".heic" : ".jpg";
        string stagingDir = Path.Combine(workspace.RootDirectory, "staging_" + Guid.NewGuid().ToString("N"));
        var stagingOwnership = new CleanerTransactionJournal.StagingDirectoryOwnership(stagingDir);

        // NonLive is still a transaction, not an untracked copy shortcut.  The
        // staging directory is atomically created and claimed from its creating
        // handle, exactly like the destructive Native path.  This gives the
        // no-op path the same directory ownership and cleanup proof contract.
        try
        {
            SafeFileHandle creationDirectoryHandle = WindowsOwnedFilePublisher.CreateOwnedDirectory(stagingDir);
            stagingOwnership.SetIdentity(WindowsFileIdentity.Capture(creationDirectoryHandle));
            stagingOwnership.RetainHandle(creationDirectoryHandle);
        }
        catch (Exception ex)
        {
            throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.Staging,
                SourceProtocol.NonLive,
                $"NonLive staging directory '{stagingDir}' could not be atomically created and claimed: {ex.Message}",
                innerException: ex);
        }
        journal.StagingDirectory = stagingOwnership;

        string stagedImgPath = Path.Combine(stagingDir, "stage-img" + imgExt);

        // A no-op copy is still a transaction-owned output.  Record and retain
        // an exact handle before any later validation/cancellation/failure
        // point, so a pathname that goes missing cannot be mistaken for proof
        // of cleanup.
        CleanerTransactionJournal.TransactionOwnedObject imgRecord =
            CopyNonLiveArtifact(
                bundle.PrimaryImage,
                stagedImgPath,
                journal,
                MediaArtifactKind.PrimaryImage,
                faultHook,
                cancellationToken);

        string? stagedVidPath = null;
        CleanerTransactionJournal.TransactionOwnedObject? vidRecord = null;
        if (bundle.MotionVideo != null)
        {
            string vidExt = bundle.MotionVideo.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
            stagedVidPath = Path.Combine(stagingDir, "stage-vid" + vidExt);
            vidRecord = CopyNonLiveArtifact(
                bundle.MotionVideo,
                stagedVidPath,
                journal,
                MediaArtifactKind.MotionVideo,
                faultHook,
                cancellationToken);
        }

        // The copy phase has finished and both exact file handles are held.
        // Acquire the second directory handle only now.  It denies
        // FILE_SHARE_WRITE, freezing the namespace for the validation-to-
        // publication window.  Any path-based test seam or future validator
        // in this NonLive path is therefore tied to the same namespace whose
        // exact objects the retained handles represent.
        journal.AcquireValidationNamespaceLease(SourceProtocol.NonLive);
        if (faultHook != null)
        {
            await faultHook(
                CleanerFailureStage.Staging,
                "ValidationNamespaceLeaseAcquired").ConfigureAwait(false);
        }

        // This path has no protocol mutation to inspect, but it still needs a
        // real validation/evidence boundary.  The evidence below is captured
        // from the retained exact handles, never from a pathname re-open.
        if (faultHook != null) await faultHook(CleanerFailureStage.PreservationDiff, null).ConfigureAwait(false);
        if (faultHook != null) await faultHook(CleanerFailureStage.MediaValidation, null).ConfigureAwait(false);
        if (faultHook != null) await faultHook(CleanerFailureStage.PostCleanInspection, "BeforeInspect").ConfigureAwait(false);

        SafeFileHandle imgHandle = imgRecord.RetainedHandle
            ?? throw new CleanerException(
                CleanerFailureCategory.OutputCreateFailed,
                CleanerFailureStage.PostCleanInspection,
                SourceProtocol.NonLive,
                "NonLive staged image has no retained exact ownership handle; refusing pathname-only validation/publish.",
                MediaArtifactKind.PrimaryImage);
        PublishedOwnedFile imgEvidence = WindowsOwnedFilePublisher.CaptureOwnedHandleEvidence(
            imgHandle,
            stagedImgPath,
            imgRecord.Identity,
            cancellationToken);

        PublishedOwnedFile? vidEvidence = null;
        if (vidRecord != null && stagedVidPath != null)
        {
            SafeFileHandle vidHandle = vidRecord.RetainedHandle
                ?? throw new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.PostCleanInspection,
                    SourceProtocol.NonLive,
                    "NonLive staged video has no retained exact ownership handle; refusing pathname-only validation/publish.",
                    MediaArtifactKind.MotionVideo);
            vidEvidence = WindowsOwnedFilePublisher.CaptureOwnedHandleEvidence(
                vidHandle,
                stagedVidPath,
                vidRecord.Identity,
                cancellationToken);
        }

        bool imgLengthMatch = bundle.PrimaryImage.ByteLength <= 0 ||
            imgEvidence.ByteLength == bundle.PrimaryImage.ByteLength;
        bool imgMatch = imgLengthMatch &&
            string.Equals(bundle.PrimaryImage.Sha256, imgEvidence.Sha256, StringComparison.OrdinalIgnoreCase);
        bool vidLengthMatch = bundle.MotionVideo == null ||
            bundle.MotionVideo.ByteLength <= 0 ||
            (vidEvidence != null && vidEvidence.ByteLength == bundle.MotionVideo.ByteLength);
        bool vidMatch = bundle.MotionVideo == null ||
            (vidEvidence != null &&
             vidLengthMatch &&
             string.Equals(bundle.MotionVideo.Sha256, vidEvidence.Sha256, StringComparison.OrdinalIgnoreCase));

        if (!imgMatch || !vidMatch)
        {
            throw new CleanerException(
                CleanerFailureCategory.ArtifactChangedSinceExtraction,
                CleanerFailureStage.PostCleanInspection,
                SourceProtocol.NonLive,
                $"NonLive verbatim copy failed same-handle evidence verification (image match: {imgMatch}, video match: {vidMatch}).");
        }

        journal.SetState(CleanerTransactionState.Validated);
        if (faultHook != null)
        {
            await faultHook(CleanerFailureStage.Commit, "BeforePublish").ConfigureAwait(false);
        }

        string cleanImgPath = workspace.AllocateFilePath("clean-img", imgExt);
        string? cleanVidPath = null;
        if (stagedVidPath != null)
        {
            cleanVidPath = workspace.AllocateFilePath("clean-vid", Path.GetExtension(stagedVidPath));
        }

        PublishedOwnedFile? imgPublished = null;
        PublishedOwnedFile? vidPublished = null;
        journal.SetState(CleanerTransactionState.Committing);
        try
        {
            // Publication is the same retained object that supplied the
            // validation evidence.  The rename is kernel-atomic and refuses
            // to overwrite a destination that a foreign actor created.
            journal.RegisterPublishedRecord(imgRecord, cleanImgPath);
            imgPublished = WindowsOwnedFilePublisher.PublishOwnedHandle(
                imgHandle,
                cleanImgPath,
                imgRecord.Identity,
                cancellationToken);
            journal.MarkPublished(imgRecord);
            if (faultHook != null) await faultHook(CleanerFailureStage.Commit, "ImagePublished").ConfigureAwait(false);

            if (vidRecord != null && vidEvidence != null && cleanVidPath != null)
            {
                SafeFileHandle vidHandle = vidRecord.RetainedHandle
                    ?? throw new CleanerException(
                        CleanerFailureCategory.OutputCreateFailed,
                        CleanerFailureStage.Commit,
                        SourceProtocol.NonLive,
                        "NonLive staged video lost its retained exact ownership handle before publish.",
                        MediaArtifactKind.MotionVideo);
                journal.RegisterPublishedRecord(vidRecord, cleanVidPath);
                vidPublished = WindowsOwnedFilePublisher.PublishOwnedHandle(
                    vidHandle,
                    cleanVidPath,
                    vidRecord.Identity,
                    cancellationToken);
                journal.MarkPublished(vidRecord);
                if (faultHook != null) await faultHook(CleanerFailureStage.Commit, "VideoPublished").ConfigureAwait(false);
            }

            // Release the strict validation lease only after both exact
            // handles have published.  Directory cleanup then uses the same
            // object-based proof primitive as file cleanup and must be proven
            // before the terminal Committed state.
            journal.ReleaseValidationNamespaceLease();
            if (!journal.TryDeleteOwnedDirectory(out Exception? directoryFailure))
            {
                throw new CleanerException(
                    CleanerFailureCategory.PublishFailed,
                    CleanerFailureStage.Commit,
                    SourceProtocol.NonLive,
                    $"NonLive staging directory cleanup could not be proven before commit: {directoryFailure?.Message}",
                    innerException: directoryFailure);
            }
            journal.StagingDirectory = null;

            if (faultHook != null) await faultHook(CleanerFailureStage.Commit, "BeforeBundleCommit").ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            journal.SetState(CleanerTransactionState.Committed);
        }
        catch (OperationCanceledException)
        {
            journal.ReleaseValidationNamespaceLease();
            if (imgPublished != null) journal.CleanupRetainedObjectOrRecordFailure(imgRecord);
            if (vidPublished != null && vidRecord != null) journal.CleanupRetainedObjectOrRecordFailure(vidRecord);
            throw;
        }
        catch (Exception ex)
        {
            journal.ReleaseValidationNamespaceLease();
            if (imgPublished != null) journal.CleanupRetainedObjectOrRecordFailure(imgRecord);
            if (vidPublished != null && vidRecord != null) journal.CleanupRetainedObjectOrRecordFailure(vidRecord);
            throw new CleanerException(
                CleanerFailureCategory.PublishFailed,
                CleanerFailureStage.Commit,
                SourceProtocol.NonLive,
                $"Failed to publish NonLive verbatim bundle: {ex.Message}",
                innerException: ex);
        }

        var cleanImgArtifact = bundle.PrimaryImage with
        {
            Path = imgPublished!.FinalPath,
            ByteLength = imgPublished.ByteLength,
            Sha256 = imgPublished.Sha256,
            FileIdentity = imgPublished.FileIdentity
        };

        MediaArtifact? cleanVidArtifact = null;
        if (vidPublished != null && bundle.MotionVideo != null)
        {
            cleanVidArtifact = bundle.MotionVideo with
            {
                Path = vidPublished.FinalPath,
                ByteLength = vidPublished.ByteLength,
                Sha256 = vidPublished.Sha256,
                FileIdentity = vidPublished.FileIdentity
            };
        }

        sw.Stop();

        var nonLivePreservationItems = new List<PreservationReportItem>
        {
            new PreservationReportItem
            {
                Name = "NonLiveNoOp",
                Status = PreservationCheckStatus.VerifiedPreserved,
                Details = $"NonLive source verified 0 modification (Primary image SHA-256 match: {bundle.PrimaryImage.Sha256})."
            }
        };
        foreach (PreservationCarrier carrier in bundle.PreservationCarriers)
        {
            nonLivePreservationItems.Add(new PreservationReportItem
            {
                Name = $"Carrier:{carrier.StableIdentity}",
                Status = PreservationCheckStatus.VerifiedPreserved,
                Details = $"Carrier range [{carrier.SourceOffset},{carrier.SourceOffset + carrier.SourceLength}) is covered by the verified verbatim primary artifact copy."
            });
        }

        var report = new PreservationReport
        {
            OverallOutcome = PreservationOutcome.Preserved,
            Items = nonLivePreservationItems,
            Summary = "Source is NonLive; artifacts carried through verbatim with verified identical SHA-256."
        };

        return new ProtocolCleanResult
        {
            Success = true,
            CleanedImage = cleanImgArtifact,
            CleanedVideo = cleanVidArtifact,
            CleanedGainMap = bundle.GainMap,
            AuxiliaryMedia = bundle.AuxiliaryMedia,
            PreservationCarriers = bundle.PreservationCarriers,
            RemovedFacts = [],
            PreservationOutcome = PreservationOutcome.Preserved,
            PreservationReport = report,
            GainMapExpectedSha256 = bundle.GainMap?.Sha256,
            CleanupPlan = new ProtocolCleanupPlan
            {
                Protocol = SourceProtocol.NonLive,
                Actions = [],
                ArtifactTargets = []
            },
            TransactionState = CleanerTransactionState.Committed,
            Duration = sw.Elapsed
        };
    }

    private static CleanerTransactionJournal.TransactionOwnedObject CopyNonLiveArtifact(
        MediaArtifact source,
        string destinationPath,
        CleanerTransactionJournal journal,
        MediaArtifactKind artifactRole,
        Func<CleanerFailureStage, string?, Task>? faultHook,
        CancellationToken cancellationToken)
    {
        FileStream? output = null;
        CleanerTransactionJournal.TransactionOwnedObject? record = null;
        try
        {
            // The creator is deliberately closed before we acquire the P3
            // retained handle.  The retained handle shares READ|DELETE but
            // never WRITE; keeping a FileAccess.Write creator open would make
            // that authoritative no-WRITE lease incompatible on Windows.
            // Register its identity before closing it, so even a rename in the
            // tiny close-to-acquire interval is tracked and fails closed.
            output = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.Read | FileShare.Delete);
            using (FileStream input = File.OpenRead(source.Path))
            {
                input.CopyTo(output);
            }
            cancellationToken.ThrowIfCancellationRequested();
            output.Flush(flushToDisk: true);
            WindowsFileIdentity identity = WindowsFileIdentity.Capture(output.SafeFileHandle);
            record = journal.AddStagedRecord(destinationPath, artifactRole, identity);
            output.Dispose();
            output = null;
            journal.AcquireRetainedHandle(record, faultHook, SourceProtocol.NonLive, failOnAcquisitionError: true);
            return record;
        }
        catch
        {
            // A copy can fail after CREATE_NEW has produced a partial output.
            // Capture ownership from the still-open creator handle and retain
            // it whenever possible; otherwise the journal keeps the path-only
            // identity record and rollback fails closed on NOT_FOUND/mismatch.
            if (record == null && output != null && !output.SafeFileHandle.IsInvalid)
            {
                try
                {
                    WindowsFileIdentity identity = WindowsFileIdentity.Capture(output.SafeFileHandle);
                    record = journal.AddStagedRecord(destinationPath, artifactRole, identity);
                    output.Dispose();
                    output = null;
                    journal.AcquireRetainedHandle(record, faultHook, SourceProtocol.NonLive, failOnAcquisitionError: false);
                }
                catch
                {
                    // The original copy/cancellation error remains primary;
                    // the identity record, if already added, is still handled
                    // by the outer transaction rollback.
                }
            }
            throw;
        }
        finally
        {
            output?.Dispose();
        }
    }
}
