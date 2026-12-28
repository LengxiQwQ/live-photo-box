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

/// <summary>
/// Control plane service that orchestrates the 10-step state machine for Source Protocol Cleaner Reliability:
/// Preflight -> Verify P2 Artifacts -> Load Authorization -> Build Plan -> Stage Clean ->
/// Preservation Diff -> Media Validation -> Source Inspector Post-clean -> Commit -> Emit Evidence.
/// </summary>
public sealed partial class SourceProtocolCleaner : ISourceProtocolCleaner
{
    private readonly ISourceInspector _inspector;
    private readonly ITargetedPostCleanVerifier _postCleanVerifier;
    private readonly Func<
        SourceMediaFacts,
        IReadOnlyList<PlannedCleanupAction>,
        IReadOnlyList<PlannedArtifactTarget>?,
        string,
        string?,
        string?,
        PlannedArtifactTarget?,
        string,
        string?,
        CancellationToken,
        Task<IReadOnlyList<RemovedProtocolFact>>>? _cleanInvoker;

    /// <summary>
    /// Production clean invoker (P3): takes the claimed Native cleanup-plan
    /// attempt and input/output paths; Native derives all facts, actions and
    /// targets from the plan record itself.  Null when a fake clean invoker
    /// is injected (tests), in which case <see cref="_cleanInvoker"/> is used.
    /// </summary>
    private readonly Func<
        CleanupPlanAttempt,
        string,
        string?,
        string?,
        string,
        string?,
        CancellationToken,
        Task<IReadOnlyList<RemovedProtocolFact>>>? _cleanPlanInvoker;

    /// <summary>
    /// Test seam for deterministic fault injection and mid-operation cancellation in tests.
    /// Only active when set by test fixtures; in production this is null.
    /// </summary>
    internal Func<CleanerFailureStage, string?, Task>? FaultInjectionHook { get; set; }

    /// <summary>
    /// Event fired right as staging clean starts, allowing deterministic in-flight cancellation testing.
    /// </summary>
    internal event Action? OnStagingStarted;

    public SourceProtocolCleaner(ISourceInspector? inspector = null)
        : this(inspector, (ITargetedPostCleanVerifier?)null)
    {
    }

    internal SourceProtocolCleaner(ISourceInspector? inspector, ITargetedPostCleanVerifier? postCleanVerifier)
    {
        _inspector = inspector ?? new SourceInspector();
        _postCleanVerifier = postCleanVerifier ?? new TargetedPostCleanVerifier(_inspector);
        _cleanPlanInvoker = NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync;
    }

    internal SourceProtocolCleaner(
        Func<SourceMediaFacts, IReadOnlyList<PlannedCleanupAction>, string, string?, string?, string?, CancellationToken, Task<IReadOnlyList<RemovedProtocolFact>>> cleanInvoker,
        ISourceInspector? inspector = null,
        ITargetedPostCleanVerifier? postCleanVerifier = null)
    {
        _inspector = inspector ?? new SourceInspector();
        _postCleanVerifier = postCleanVerifier ?? new TargetedPostCleanVerifier(_inspector);
        _cleanInvoker = (facts, actions, targets, inImg, inVid, cleanupSource, cleanupSourceTarget, outImg, outVid, ct) =>
            cleanInvoker(facts, actions, inImg, inVid, outImg, outVid, ct);
    }

    internal SourceProtocolCleaner(
        ISourceInspector inspector,
        Func<SourceMediaFacts, IReadOnlyList<PlannedCleanupAction>, IReadOnlyList<PlannedArtifactTarget>?, string, string?, string?, string?, CancellationToken, Task<IReadOnlyList<RemovedProtocolFact>>> cleanInvoker,
        ITargetedPostCleanVerifier? postCleanVerifier = null)
    {
        _inspector = inspector ?? new SourceInspector();
        _postCleanVerifier = postCleanVerifier ?? new TargetedPostCleanVerifier(_inspector);
        if (cleanInvoker == null)
        {
            _cleanPlanInvoker = NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync;
        }
        else
        {
            _cleanInvoker = (facts, actions, targets, inImg, inVid, cleanupSource, cleanupSourceTarget, outImg, outVid, ct) =>
                cleanInvoker(facts, actions, targets, inImg, inVid, outImg, outVid, ct);
        }
    }

    /// <summary>
    /// Test seam that replaces the plan-authorized Native invoker.  The
    /// replacement receives the <see cref="CleanupPlanAttempt"/> the cleaner
    /// already claimed and must hand it to the Native call — it must never
    /// claim the same plan a second time.
    /// </summary>
    internal SourceProtocolCleaner(
        Func<CleanupPlanAttempt, string, string?, string?, string, string?, CancellationToken, Task<IReadOnlyList<RemovedProtocolFact>>> cleanPlanInvoker,
        ISourceInspector? inspector = null,
        ITargetedPostCleanVerifier? postCleanVerifier = null)
    {
        _inspector = inspector ?? new SourceInspector();
        _postCleanVerifier = postCleanVerifier ?? new TargetedPostCleanVerifier(_inspector);
        _cleanPlanInvoker = cleanPlanInvoker;
    }

    public async Task<ProtocolCleanResult> CleanAsync(
        ProtocolCleanRequest request,
        IMediaWorkspace workspace,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(workspace);

        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        var journal = new CleanerTransactionJournal(workspace.RootDirectory);
        var currentProtocol = SourceProtocol.Unknown;
        CleanupPlan? cleanupAuthority = null;
        bool disposeAuthorityAfterClean = false;

        ProtocolCleanResult Refused(CleanerException ex)
        {
            sw.Stop();
            journal.ReleaseValidationNamespaceLease();
            try
            {
                journal.Rollback(FaultInjectionHook, currentProtocol);
            }
            catch (CleanerException rbEx)
            {
                return new ProtocolCleanResult
                {
                    Success = false,
                    ErrorMessage = $"Original error ({ex.Category}): {ex.Message}. Critical rollback failure: {rbEx.Message}",
                    FailureCategory = CleanerFailureCategory.RollbackFailed,
                    FailureStage = CleanerFailureStage.Rollback,
                    TransactionState = CleanerTransactionState.RollbackFailed,
                    PreservationOutcome = PreservationOutcome.PartiallyPreserved,
                    Duration = sw.Elapsed
                };
            }
            return new ProtocolCleanResult
            {
                Success = false,
                ErrorMessage = ex.Message,
                FailureCategory = ex.Category,
                FailureStage = ex.Stage,
                TransactionState = journal.State,
                PreservationOutcome = PreservationOutcome.PartiallyPreserved,
                Duration = sw.Elapsed
            };
        }

        try
        {
            // -------------------------------------------------------------
            // Step 1: Preflight & Bundle Provenance
            // -------------------------------------------------------------
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Preflight, null).ConfigureAwait(false);

            var bundle = request.ExtractedBundle
                ?? throw new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.Preflight,
                    SourceProtocol.Unknown,
                    "ExtractedMediaBundle is required.");

            var facts = bundle.SourceFacts
                ?? throw new CleanerException(
                    CleanerFailureCategory.FactsNotConfirmed,
                    CleanerFailureStage.Preflight,
                    SourceProtocol.Unknown,
                    "SourceMediaFacts is missing from ExtractedMediaBundle.");

            currentProtocol = facts.Protocol;

            if (facts.Protocol == SourceProtocol.Unknown)
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.UnsupportedProtocol,
                    CleanerFailureStage.Preflight,
                    SourceProtocol.Unknown,
                    "Cannot clean source with Unknown protocol."));
            }

            if (bundle.PrimaryImage == null || !File.Exists(bundle.PrimaryImage.Path))
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.Preflight,
                    facts.Protocol,
                    $"Primary image artifact is missing: '{bundle.PrimaryImage?.Path}'.",
                    MediaArtifactKind.PrimaryImage));
            }

            if (bundle.MotionVideo != null && !File.Exists(bundle.MotionVideo.Path))
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.Preflight,
                    facts.Protocol,
                    $"Declared motion video artifact is missing: '{bundle.MotionVideo.Path}'.",
                    MediaArtifactKind.MotionVideo));
            }

            if (bundle.GainMap != null && !File.Exists(bundle.GainMap.Path))
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.Preflight,
                    facts.Protocol,
                    $"Declared GainMap artifact is missing: '{bundle.GainMap.Path}'.",
                    MediaArtifactKind.GainMap));
            }

            bool requiresCleanupSource = facts.Protocol == SourceProtocol.SamsungMotionPhotoJpeg &&
                facts.PreservationCarriers.Any(carrier =>
                    carrier.Kind == PreservationCarrierKind.SamsungSef && carrier.SourceIndex == 0);
            if (requiresCleanupSource && bundle.CleanupSource == null)
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.ArtifactFactMismatch,
                    CleanerFailureStage.Preflight,
                    facts.Protocol,
                    "Samsung SEF preservation requires a separate full source-container cleanup artifact.",
                    MediaArtifactKind.SourceContainer));
            }

            if (bundle.CleanupSource != null)
            {
                if (!requiresCleanupSource || bundle.CleanupSource.Kind != MediaArtifactKind.SourceContainer ||
                    bundle.CleanupSource.SourceOffset != 0 ||
                    string.Equals(bundle.CleanupSource.Path, bundle.PrimaryImage.Path, StringComparison.OrdinalIgnoreCase) ||
                    (bundle.MotionVideo != null &&
                     string.Equals(bundle.CleanupSource.Path, bundle.MotionVideo.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.ArtifactFactMismatch,
                        CleanerFailureStage.Preflight,
                        facts.Protocol,
                        "CleanupSource is not a distinct, supported source-container artifact.",
                        MediaArtifactKind.SourceContainer));
                }

                if (!IsValidSha256(facts.PrimarySha256) ||
                    !string.Equals(bundle.CleanupSource.Sha256, facts.PrimarySha256, StringComparison.OrdinalIgnoreCase))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.ArtifactChangedSinceExtraction,
                        CleanerFailureStage.Preflight,
                        facts.Protocol,
                        "CleanupSource does not match the Inspector-confirmed primary source identity.",
                        MediaArtifactKind.SourceContainer));
                }
            }

            // -------------------------------------------------------------
            // Step 2: Verify P2 Artifact Identity
            // -------------------------------------------------------------
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.ArtifactVerification, null).ConfigureAwait(false);

            await VerifyArtifactIntegrityAsync(bundle.PrimaryImage, "PrimaryImage", facts.Protocol, cancellationToken).ConfigureAwait(false);
            if (bundle.MotionVideo != null)
            {
                await VerifyArtifactIntegrityAsync(bundle.MotionVideo, "MotionVideo", facts.Protocol, cancellationToken).ConfigureAwait(false);
            }
            if (bundle.GainMap != null)
            {
                await VerifyArtifactIntegrityAsync(bundle.GainMap, "GainMap", facts.Protocol, cancellationToken).ConfigureAwait(false);
            }
            if (bundle.CleanupSource != null)
            {
                await VerifyArtifactIntegrityAsync(bundle.CleanupSource, "CleanupSource", facts.Protocol, cancellationToken, requireFileIdentity: true).ConfigureAwait(false);
            }
            await VerifyAuxiliaryArtifactIntegrityAsync(bundle, facts.Protocol, cancellationToken).ConfigureAwait(false);

            // -------------------------------------------------------------
            // Step 3: Resolve Native Cleanup Authority (P3) & Handle NonLive
            // -------------------------------------------------------------
            // Destructive authority can only come from a Native cleanup plan:
            // either carried by the request (issued from the P2 extraction
            // record, or harness-issued in tests) or issued here from a
            // trusted Inspector-created extraction plan.  A Managed DTO alone
            // can never authorize cleaning.
            if (request.CleanupPlan != null)
            {
                cleanupAuthority = request.CleanupPlan;
            }
            else if (request.ExtractedBundle.CleanupPlan != null)
            {
                // Bundle produced by the Native extractor: the plan was issued
                // from the P2 extraction record before commit.
                cleanupAuthority = request.ExtractedBundle.CleanupPlan;
            }
            else if (request.ExtractionPlan != null)
            {
                cleanupAuthority = CleanupPlan.IssueFrom(request.ExtractionPlan, cancellationToken);
                disposeAuthorityAfterClean = true;
            }
            else
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.CleanupAuthorizationMissing,
                    CleanerFailureStage.Authorization,
                    facts.Protocol,
                    "No Native cleanup-plan authority was provided. Destructive cleaning requires a CleanupPlan, or an ExtractionPlan from which one can be issued."));
            }

            bool extractedVivoStill = facts.Protocol == SourceProtocol.VivoLegacyDualFile &&
                facts.MotionVideo is null && facts.ConfirmedResidues.Count == 0 &&
                facts.ProtocolTailLength > 0 && facts.ProtocolTailOffset == facts.PrimaryImage.ByteLength &&
                bundle.PrimaryImage.SourceOffset == 0 && bundle.PrimaryImage.ByteLength == facts.PrimaryImage.ByteLength;
            if(extractedVivoStill)
            {
                // The Native extraction range already excluded the signed
                // vivo trailer. Re-observe the actual extracted bytes before
                // accepting an empty cleanup action set.
                var observed=await NativeMediaService.TryInspectMediaWithPlanAsync(bundle.PrimaryImage.Path,null,cancellationToken).ConfigureAwait(false);
                using var observedPlan=observed.Source;
                if(!observed.Succeeded || observed.Source!.Facts.Protocol != SourceProtocol.NonLive ||
                    !string.IsNullOrEmpty(observed.Source.Facts.PairingIdentifier))
                    return Refused(new CleanerException(CleanerFailureCategory.CleanupAuthorizationMissing,
                        CleanerFailureStage.Authorization,facts.Protocol,"The extracted vivo still is not independently neutral."));
            }
            if (facts.Protocol == SourceProtocol.NonLive || extractedVivoStill)
            {
                return await ExecuteNonLiveNoOpAsync(
                    bundle,
                    workspace,
                    journal,
                    sw,
                    FaultInjectionHook,
                    cancellationToken).ConfigureAwait(false);
            }

            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Authorization, null).ConfigureAwait(false);

            var authorizations = facts.ConfirmedResidues;
            if (authorizations == null || authorizations.Count == 0)
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.CleanupAuthorizationMissing,
                    CleanerFailureStage.Authorization,
                    facts.Protocol,
                    $"No cleanup authorizations available for declared protocol {facts.Protocol}."));
            }

            // -------------------------------------------------------------
            // Step 4: Build Immutable Cleanup Plan
            // -------------------------------------------------------------
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Planning, null).ConfigureAwait(false);

            var planActions = new List<PlannedCleanupAction>();
            var plannedResidueIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var residue in authorizations)
            {
                if (residue.OwnerProtocol != facts.Protocol)
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.CleanupAuthorizationMissing,
                        CleanerFailureStage.Planning,
                        facts.Protocol,
                        $"Residue '{residue.Id}' has mismatched OwnerProtocol: expected '{facts.Protocol}', actual '{residue.OwnerProtocol}'."));
                }

                if (residue.RequiredAfterExtraction && string.IsNullOrEmpty(residue.ExpectedFingerprint))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.StructureChanged,
                        CleanerFailureStage.Planning,
                        facts.Protocol,
                        $"Mandatory destructive residue '{residue.Id}' is missing ExpectedFingerprint."));
                }

                if (!plannedResidueIds.Add(residue.Id))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.AuthorizedResidueAmbiguous,
                        CleanerFailureStage.Planning,
                        facts.Protocol,
                        $"Duplicate authorization for ResidueId='{residue.Id}'. Each authorized mutation must be unique."));
                }

                planActions.Add(new PlannedCleanupAction
                {
                    ResidueId = residue.Id,
                    OwnerProtocol = residue.OwnerProtocol,
                    ArtifactRole = residue.ArtifactRole,
                    StructureKind = residue.StructureKind,
                    Selector = residue.Selector,
                    ExpectedSemantic = residue.ExpectedSemantic,
                    CoordinateSpace = residue.CoordinateSpace,
                    RemovalMode = residue.RemovalMode,
                    ExpectedFingerprint = residue.ExpectedFingerprint,
                    IsMandatory = residue.RequiredAfterExtraction
                });
            }

            if (!IsValidSha256(bundle.PrimaryImage.Sha256))
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.ArtifactChangedSinceExtraction,
                    CleanerFailureStage.Planning,
                    facts.Protocol,
                    $"Primary image artifact must have a valid non-zero SHA-256 (was '{bundle.PrimaryImage.Sha256}')."));
            }

            var targets = new List<PlannedArtifactTarget>
            {
                new PlannedArtifactTarget
                {
                    Role = MediaArtifactKind.PrimaryImage,
                    ExpectedByteLength = bundle.PrimaryImage.ByteLength,
                    ExpectedSha256 = bundle.PrimaryImage.Sha256!
                }
            };
            if (bundle.MotionVideo != null)
            {
                if (!IsValidSha256(bundle.MotionVideo.Sha256))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.ArtifactChangedSinceExtraction,
                        CleanerFailureStage.Planning,
                        facts.Protocol,
                        $"Motion video artifact must have a valid non-zero SHA-256 (was '{bundle.MotionVideo.Sha256}')."));
                }
                targets.Add(new PlannedArtifactTarget
                {
                    Role = MediaArtifactKind.MotionVideo,
                    ExpectedByteLength = bundle.MotionVideo.ByteLength,
                    ExpectedSha256 = bundle.MotionVideo.Sha256!
                });
            }

            PlannedArtifactTarget? cleanupSourceTarget = null;
            if (bundle.CleanupSource != null)
            {
                cleanupSourceTarget = new PlannedArtifactTarget
                {
                    Role = MediaArtifactKind.SourceContainer,
                    ExpectedByteLength = bundle.CleanupSource.ByteLength,
                    ExpectedSha256 = bundle.CleanupSource.Sha256!
                };
            }

            var cleanupPlan = new ProtocolCleanupPlan
            {
                Protocol = facts.Protocol,
                Actions = planActions,
                ArtifactTargets = targets,
                CleanupSourceTarget = cleanupSourceTarget
            };

            // Capture frozen preservation baseline before destructive execution
            var baselineAttempt=await MetadataPreservationVerifier.TryCaptureBaselineAsync(bundle,cancellationToken).ConfigureAwait(false);
            if(baselineAttempt.Failure is { } baselineFailure)
            {
                if(baselineFailure is OperationCanceledException)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(baselineFailure).Throw();
                return Refused(new CleanerException(CleanerFailureCategory.StructureChanged,
                    CleanerFailureStage.ArtifactVerification,facts.Protocol,baselineFailure.Message,innerException:baselineFailure));
            }
            var preservationBaseline=baselineAttempt.Baseline!;

            // -------------------------------------------------------------
            // Step 5: Stage Clean (Isolated Workspace)
            // -------------------------------------------------------------
            cancellationToken.ThrowIfCancellationRequested();
            journal.SetState(CleanerTransactionState.Staging);
            OnStagingStarted?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();

            string stagingDir = Path.Combine(workspace.RootDirectory, "staging_" + Guid.NewGuid().ToString("N"));
            var stagingOwnership = new CleanerTransactionJournal.StagingDirectoryOwnership(stagingDir);
            // The staging directory is a transaction-owned object.  It is
            // created and claimed in ONE atomic kernel transition
            // (NtCreateFile + FILE_CREATE + FILE_DIRECTORY_FILE): the exact
            // identity is captured from the CREATING handle, so there is no
            // create -> reopen(pathname) window in which a foreign directory
            // could take over the pathname and be claimed by identity capture
            // (same pathname != same object).  The same handle is then
            // retained until the directory object is exact-cleaned, so the
            // transaction always holds object authority, never pathname
            // authority, over its staging directory.
            try
            {
                SafeFileHandle creationDirectoryHandle = WindowsOwnedFilePublisher.CreateOwnedDirectory(stagingDir);
                stagingOwnership.SetIdentity(WindowsFileIdentity.Capture(creationDirectoryHandle));
                stagingOwnership.RetainHandle(creationDirectoryHandle);
            }
            catch (Exception ex)
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    facts.Protocol,
                    $"Staging directory '{stagingDir}' could not be atomically created and claimed as a transaction-owned object: {ex.Message}",
                    innerException: ex));
            }
            journal.StagingDirectory = stagingOwnership;

            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Staging, "BeforeNative").ConfigureAwait(false);

            string imgExt = bundle.PrimaryImage.ImageContainer == ImageContainer.Heic ? ".heic" : ".jpg";
            string stagedImgPath = Path.Combine(stagingDir, "stage-img" + imgExt);

            string? stagedVidPath = null;
            if (bundle.MotionVideo != null)
            {
                string vidExt = bundle.MotionVideo.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
                stagedVidPath = Path.Combine(stagingDir, "stage-vid" + vidExt);
            }

            IReadOnlyList<RemovedProtocolFact> removedFacts;
            nint cleanContextHandle = nint.Zero;
            ICleanupNativeBackend cleanBackend = ProductionCleanupNativeBackend.Instance;
            try
            {
                using CleanupPlanAttempt planAttempt = cleanupAuthority.BeginCleanupAttempt(cancellationToken);
                cleanContextHandle = planAttempt.ContextLease.Handle;
                cleanBackend = planAttempt.Backend;
                if (_cleanPlanInvoker != null)
                {
                    if (_cleanPlanInvoker == NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync)
                    {
                        var native = await NativeCleanService.TryCleanSourceProtocolWithCleanupPlanAsync(planAttempt,
                            bundle.PrimaryImage.Path,bundle.MotionVideo?.Path,bundle.CleanupSource?.Path,
                            stagedImgPath,stagedVidPath,cancellationToken).ConfigureAwait(false);
                        if (native.ResultCode == NativeResult.Cancelled)
                        {
                            CaptureNativeStagedOutputs(cleanContextHandle,cleanBackend,journal,stagingDir,
                                stagedImgPath,stagedVidPath,FaultInjectionHook,facts.Protocol);
                            throw new OperationCanceledException(cancellationToken);
                        }
                        if (native.Failure is { } failure)
                        {
                            CaptureNativeStagedOutputs(cleanContextHandle,cleanBackend,journal,stagingDir,
                                stagedImgPath,stagedVidPath,FaultInjectionHook,facts.Protocol);
                            return Refused(failure);
                        }
                        removedFacts = native.Facts!;
                    }
                    else
                        removedFacts = await _cleanPlanInvoker(planAttempt,bundle.PrimaryImage.Path,
                            bundle.MotionVideo?.Path,bundle.CleanupSource?.Path,stagedImgPath,stagedVidPath,cancellationToken).ConfigureAwait(false);

                    // The Native cleaner registered every staged output it
                    // created from the creating handle.  Only objects on that
                    // registry are owned by this transaction; a file that
                    // merely exists at the path is foreign until Native proves
                    // it created it.  A missing registry entry is fail-closed.
                    ApplyNativeStagedOwnership(
                        planAttempt,
                        journal,
                        stagingDir,
                        stagedImgPath,
                        stagedVidPath,
                        FaultInjectionHook,
                        facts.Protocol);

                    // Native staging is complete and every required staged
                    // artifact now has an exact retained handle.  Establish
                    // the second, strict directory lease before ANY
                    // preservation/media/post-clean validator opens a staged
                    // pathname.  The creator/ownership handle must keep
                    // sharing WRITE for Native staging; this lease does not,
                    // so a foreign writer cannot replace the namespace entry
                    // that the pathname-based validators will resolve.
                    journal.AcquireValidationNamespaceLease(facts.Protocol);
                    if (facts.PreservationCarriers.Any(carrier => carrier.Kind == PreservationCarrierKind.OpaqueFragment &&
                        carrier.Semantic == "OpaqueSourcePrefix"))
                    {
                        var handoff = NativeCompoundPrimary.TryFromCleanup(planAttempt, stagedImgPath);
                        if (handoff.Failure is { } handoffFailure)
                            return Refused(new CleanerException(CleanerFailureCategory.StructureChanged,
                                CleanerFailureStage.Staging, facts.Protocol, handoffFailure.Message, innerException: handoffFailure));
                        cleanupPlan = cleanupPlan with { CompoundPrimary = handoff.Primary };
                    }
                    if (FaultInjectionHook != null)
                    {
                        await FaultInjectionHook(
                            CleanerFailureStage.Staging,
                            "ValidationNamespaceLeaseAcquired").ConfigureAwait(false);
                    }
                }
                else
                {
                    removedFacts = await _cleanInvoker!(
                        facts,
                        cleanupPlan.Actions,
                        cleanupPlan.ArtifactTargets,
                        bundle.PrimaryImage.Path,
                        bundle.MotionVideo?.Path,
                        bundle.CleanupSource?.Path,
                        cleanupPlan.CleanupSourceTarget,
                        stagedImgPath,
                        stagedVidPath,
                        cancellationToken).ConfigureAwait(false);

                    // Legacy raw-DTO invoker has NO Native ownership registry:
                    // there is no creating-handle proof for any file it wrote.
                    // Such files are therefore never claimed as transaction
                    // owned; rollback/commit will not touch them (fail closed).
                }
            }
            catch (CleanerException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // The invoker may have partially written staged outputs before
                // cancelling.  Ownership comes ONLY from the Native ownership
                // registry (identities recorded from the creating handles).  A
                // file that merely exists at a path this transaction allocated
                // is foreign until Native proves it created it: it is never
                // claimed, so rollback can never delete an object this
                // transaction did not prove it created (fail closed).
                CaptureNativeStagedOutputs(
                    cleanContextHandle,
                    cleanBackend,
                    journal,
                    stagingDir,
                    stagedImgPath,
                    stagedVidPath,
                    FaultInjectionHook,
                    facts.Protocol);
                throw;
            }
            catch (Exception ex)
            {
                CaptureNativeStagedOutputs(
                    cleanContextHandle,
                    cleanBackend,
                    journal,
                    stagingDir,
                    stagedImgPath,
                    stagedVidPath,
                    FaultInjectionHook,
                    facts.Protocol);
                return Refused(new CleanerException(
                    CleanerFailureCategory.StructureChanged,
                    CleanerFailureStage.Staging,
                    facts.Protocol,
                    $"Native media operation failed: {ex.Message}",
                    innerException: ex));
            }

            if (!File.Exists(stagedImgPath))
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    facts.Protocol,
                    "Cleaned staged image was not generated."));
            }
            if (stagedVidPath != null && !File.Exists(stagedVidPath))
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.OutputCreateFailed,
                    CleanerFailureStage.Staging,
                    facts.Protocol,
                    "Cleaned staged video was not generated."));
            }
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Staging, "ImageStaged").ConfigureAwait(false);
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Staging, "VideoStaged").ConfigureAwait(false);

            // -------------------------------------------------------------
            // Step 5.5: Destructive Authority Reconciliation Gate
            // -------------------------------------------------------------
            var authorizedActionsMap = cleanupPlan.Actions.ToDictionary(a => a.ResidueId, StringComparer.Ordinal);
            var seenResidueIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fact in removedFacts)
            {
                if (string.IsNullOrEmpty(fact.ResidueId) || !authorizedActionsMap.TryGetValue(fact.ResidueId, out var action))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.RemovalWouldTouchUnknownData,
                        CleanerFailureStage.Staging,
                        facts.Protocol,
                        $"Native cleaner performed unauthorized removal: ResidueId='{fact.ResidueId}', Component='{fact.Component}', Desc='{fact.Description}'. All mutations must be authorized by CleanupPlan."));
                }

                if (fact.ArtifactRole != action.ArtifactRole || fact.StructureKind != action.StructureKind)
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.RemovalWouldTouchUnknownData,
                        CleanerFailureStage.Staging,
                        facts.Protocol,
                        $"Native cleaner reported fact with mismatched identity for ResidueId='{fact.ResidueId}': expected (Role={action.ArtifactRole}, Kind={action.StructureKind}), actual (Role={fact.ArtifactRole}, Kind={fact.StructureKind})."));
                }

                if (!seenResidueIds.Add(fact.ResidueId))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.AuthorizedResidueAmbiguous,
                        CleanerFailureStage.Staging,
                        facts.Protocol,
                        $"Duplicate removal fact reported for ResidueId='{fact.ResidueId}'. Each authorized mutation must be unique."));
                }

                // Enforcement of ExpectedFingerprint: fail closed if expected is non-empty
                if (!string.IsNullOrEmpty(action.ExpectedFingerprint))
                {
                    if (string.IsNullOrEmpty(fact.BeforeFingerprint))
                    {
                        return Refused(new CleanerException(
                            CleanerFailureCategory.StructureChanged,
                            CleanerFailureStage.Staging,
                            facts.Protocol,
                            $"Fingerprint missing from removal fact for ResidueId='{fact.ResidueId}': expected='{action.ExpectedFingerprint}', actual BeforeFingerprint was not provided."));
                    }

                    if (!string.Equals(action.ExpectedFingerprint, fact.BeforeFingerprint, StringComparison.Ordinal))
                    {
                        return Refused(new CleanerException(
                            CleanerFailureCategory.StructureChanged,
                            CleanerFailureStage.Staging,
                            facts.Protocol,
                            $"Fingerprint mismatch for ResidueId='{fact.ResidueId}': expected='{action.ExpectedFingerprint}', actual='{fact.BeforeFingerprint}'."));
                    }
                }
            }

            foreach (var action in cleanupPlan.Actions)
            {
                if (action.IsMandatory && !seenResidueIds.Contains(action.ResidueId))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.AuthorizedResidueNotFound,
                        CleanerFailureStage.Staging,
                        facts.Protocol,
                        $"Mandatory authorized residue was not removed by native cleaner: ResidueId='{action.ResidueId}'."));
                }
            }

            // -------------------------------------------------------------
            // Step 6: Preservation Diff
            // -------------------------------------------------------------
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.PreservationDiff, null).ConfigureAwait(false);

            var preservationReport = await MetadataPreservationVerifier.VerifyAgainstBaselineAsync(
                preservationBaseline, stagedImgPath, stagedVidPath,
                stagedGainMapPath: bundle.GainMap?.Path,
                cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            // Independent video cleanup can carry an unrelated, already-neutral
            // image. Unknown private MakerNote semantics do not make unchanged
            // image bytes unpreserved. Require actual whole-file equality and
            // zero image mutations; retain all other preservation verdicts and
            // every authority/post-clean/publication gate below.
            if (_cleanPlanInvoker != null &&
                !cleanupPlan.Actions.Any(action => action.ArtifactRole == MediaArtifactKind.PrimaryImage) &&
                preservationReport.Items.Any(item => item.Name == "MakerNote" && item.Status == PreservationCheckStatus.UnableToVerify) &&
                !preservationReport.Items.Any(item => item.Status is PreservationCheckStatus.Failed ||
                    item.Status == PreservationCheckStatus.UnableToVerify && item.Name != "MakerNote"))
            {
                // Cooperate with the transaction's retained Native creating handle;
                // the existing journal/namespace gates still own publication.
                using var unchangedSource = File.Open(bundle.PrimaryImage.Path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete);
                using var unchangedOutput = File.Open(stagedImgPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite | FileShare.Delete);
                string sourceHash = await workspace.ComputeFileSha256Async(bundle.PrimaryImage.Path,cancellationToken).ConfigureAwait(false);
                string outputHash = await workspace.ComputeFileSha256Async(stagedImgPath,cancellationToken).ConfigureAwait(false);
                if (unchangedSource.Length == unchangedOutput.Length && unchangedSource.Length == bundle.PrimaryImage.ByteLength &&
                    string.Equals(sourceHash,bundle.PrimaryImage.Sha256,StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(sourceHash,outputHash,StringComparison.OrdinalIgnoreCase))
                    preservationReport = preservationReport with
                    {
                        OverallOutcome = PreservationOutcome.Preserved,
                        Items = preservationReport.Items.Select(item => item.Name == "MakerNote" && item.Status == PreservationCheckStatus.UnableToVerify
                            ? item with { Status = PreservationCheckStatus.VerifiedPreserved,
                                Details = "No primary-image cleanup action; independently hashed source/staged image bytes and lengths are identical: " + sourceHash }
                            : item).ToArray(),
                        Summary = "Preservation verified; unchanged private image metadata proved by complete byte identity."
                    };
            }

            if (preservationReport.OverallOutcome != PreservationOutcome.Preserved)
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.UnexpectedMetadataChange,
                    CleanerFailureStage.PreservationDiff,
                    facts.Protocol,
                    $"Preservation verification failed ({preservationReport.OverallOutcome}): {preservationReport.Summary}"));
            }

            // -------------------------------------------------------------
            // Step 7: Structural & Media Validation
            // -------------------------------------------------------------
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.MediaValidation, null).ConfigureAwait(false);

            long stagedImgLen = new FileInfo(stagedImgPath).Length;
            if (stagedImgLen == 0)
            {
                return Refused(new CleanerException(
                    CleanerFailureCategory.MediaInvalid,
                    CleanerFailureStage.MediaValidation,
                    facts.Protocol,
                    "Cleaned staged image is empty."));
            }

            if (stagedVidPath != null)
            {
                long stagedVidLen = new FileInfo(stagedVidPath).Length;
                if (stagedVidLen == 0)
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.MediaInvalid,
                        CleanerFailureStage.MediaValidation,
                        facts.Protocol,
                        "Cleaned staged video is empty."));
                }
            }

            // -------------------------------------------------------------
            // Step 8: Targeted Post-clean Gate
            // -------------------------------------------------------------
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.PostCleanInspection, "BeforeInspect").ConfigureAwait(false);

            await _postCleanVerifier.VerifyPostCleanAsync(
                facts, cleanupPlan, stagedImgPath, stagedVidPath, cancellationToken).ConfigureAwait(false);

            // -------------------------------------------------------------
            // Step 9: Bundle Transaction Commit
            // -------------------------------------------------------------
            journal.SetState(CleanerTransactionState.Validated);
            if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Commit, "BeforePublish").ConfigureAwait(false);

            string cleanImgPath = workspace.AllocateFilePath("clean-img", imgExt);
            string? cleanVidPath = null;
            if (stagedVidPath != null)
            {
                string vidExt = Path.GetExtension(stagedVidPath);
                cleanVidPath = workspace.AllocateFilePath("clean-vid", vidExt);
            }

            // The final commit is handle-bound.  Ownership comes from the
            // Native staged-output registry captured at staging time and was
            // immediately converted to a retained, identity-verified handle
            // before preservation/validation/post-clean inspection.  That same
            // handle now supplies the final re-verification, evidence and
            // no-overwrite rename.  There is no verify -> close handle ->
            // pathname re-select window: a foreign object that takes over the
            // staged pathname can never be selected as the publish source, and
            // a foreign object at the destination can never be overwritten (the
            // kernel rename decides atomically).
            PublishedOwnedFile? imgPublished = null;
            PublishedOwnedFile? vidPublished = null;
            CleanerTransactionJournal.TransactionOwnedObject? imgRecord = null;
            CleanerTransactionJournal.TransactionOwnedObject? vidRecord = null;

            // The staging-directory handle is retained from atomic creation
            // through this whole commit and is NOT released mid-transaction:
            // the transaction never drops its strongest ownership authority
            // over the directory object, so a commit-window adversarial seam
            // stays observable for the same reasons a real external actor's
            // file-level operations do (the directory lease allows files to
            // move OUT, which is exactly what publish does).
            journal.SetState(CleanerTransactionState.Committing);
            SafeFileHandle? stagedImgHandle = null;
            SafeFileHandle? stagedVidHandle = null;
            try
            {
                imgRecord = RequireRegisteredStagedObject(journal, stagedImgPath);
                stagedImgHandle = imgRecord.RetainedHandle;
                if (stagedImgHandle is null || stagedImgHandle.IsInvalid)
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.OutputCreateFailed,
                        CleanerFailureStage.Commit,
                        facts.Protocol,
                        $"Staged image '{stagedImgPath}' has no retained exact ownership handle; refusing pathname-only publish.",
                        MediaArtifactKind.PrimaryImage));
                }

                // Deterministic adversarial seam: the staging object has been
                // verified from the retained handle, the handle is still open,
                // and the handle rename has NOT yet executed.
                if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Commit, "AfterImageIdentityVerifiedBeforeRename").ConfigureAwait(false);

                // Register the destination before the handle-based rename.  If
                // the rename throws, the record still points at the staged path;
                // if it succeeds, MarkPublished transitions the same object to
                // the destination without duplicating ownership records.
                journal.RegisterPublishedRecord(imgRecord, cleanImgPath);
                imgPublished = WindowsOwnedFilePublisher.PublishOwnedHandle(
                    stagedImgHandle, cleanImgPath, imgRecord.Identity, cancellationToken);
                journal.MarkPublished(imgRecord);

                // The published object's exact handle is deliberately KEPT
                // OPEN until the whole bundle transaction commits
                // (SetState(Committed) below).  While the transaction is still
                // active, the retained handle is the strongest ownership
                // authority: if a foreign actor renames the published object
                // away from cleanImgPath mid-transaction, the handle still
                // refers to it, so a later failure can delete it exactly
                // (FileDispositionInfo through the handle) no matter what
                // pathname it now occupies.  Closing it here would let
                // rollback's pathname lookup miss a renamed-away object and
                // falsely report RolledBack.

                if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Commit, "ImagePublished").ConfigureAwait(false);

                if (stagedVidPath != null && cleanVidPath != null)
                {
                    vidRecord = RequireRegisteredStagedObject(journal, stagedVidPath);
                    stagedVidHandle = vidRecord.RetainedHandle;
                    if (stagedVidHandle is null || stagedVidHandle.IsInvalid)
                    {
                        return Refused(new CleanerException(
                            CleanerFailureCategory.OutputCreateFailed,
                            CleanerFailureStage.Commit,
                            facts.Protocol,
                            $"Staged video '{stagedVidPath}' has no retained exact ownership handle; refusing pathname-only publish.",
                            MediaArtifactKind.MotionVideo));
                    }

                    // Deterministic adversarial seam (video counterpart).
                    if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Commit, "AfterVideoIdentityVerifiedBeforeRename").ConfigureAwait(false);

                    journal.RegisterPublishedRecord(vidRecord, cleanVidPath);
                    vidPublished = WindowsOwnedFilePublisher.PublishOwnedHandle(
                        stagedVidHandle, cleanVidPath, vidRecord.Identity, cancellationToken);
                    journal.MarkPublished(vidRecord);
                    // stagedVidHandle stays open too, for the same reason.

                    // Deterministic adversarial seam (video counterpart): the
                    // published video object's handle is still open and the
                    // bundle is not yet committed.
                    if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Commit, "VideoPublished").ConfigureAwait(false);
                }

                // The staging directory is a transaction-owned object, so its
                // cleanup must be PROVEN before the transaction may report
                // Committed.  While the directory object still exists anywhere
                // (including renamed-away), SetState(Committed) would be a
                // false success: PathMissing != DirectoryGone.  The directory
                // handle retained since atomic creation deletes the exact
                // directory object and fails closed when the directory is
                // non-empty (foreign children are never deleted) or the
                // disposition cannot be armed.  If the cleanup cannot be
                // proven, the commit fails and rollback still holds the
                // exact image/video handles, so it can safely roll back.
                // The namespace must be mutable again before the exact
                // directory-delete proof is attempted. Publishing moved the
                // owned files out; retaining this no-WRITE lease would make
                // directory cleanup itself sharing-sensitive.
                journal.ReleaseValidationNamespaceLease();
                if (!journal.TryDeleteOwnedDirectory(out Exception? directoryFailure))
                {
                    return Refused(new CleanerException(
                        CleanerFailureCategory.PublishFailed,
                        CleanerFailureStage.Commit,
                        facts.Protocol,
                        $"Staging directory cleanup could not be proven before commit: {directoryFailure?.Message}",
                        innerException: directoryFailure));
                }
                journal.StagingDirectory = null;

                if (FaultInjectionHook != null) await FaultInjectionHook(CleanerFailureStage.Commit, "BeforeBundleCommit").ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                journal.SetState(CleanerTransactionState.Committed);
            }
            catch (OperationCanceledException)
            {
                // Fail closed on cancellation: every artifact whose publish
                // already succeeded is deleted through its retained exact
                // handle before the cancellation propagates, so a foreign
                // pathname rename can never hide a transaction-owned object
                // from rollback.
                journal.ReleaseValidationNamespaceLease();
                if (imgPublished != null && imgRecord != null)
                {
                    journal.CleanupRetainedObjectOrRecordFailure(imgRecord);
                }
                if (vidPublished != null && vidRecord != null)
                {
                    journal.CleanupRetainedObjectOrRecordFailure(vidRecord);
                }
                throw;
            }
            catch (Exception ex)
            {
                // Fail closed on any post-publish failure: delete every
                // published artifact through its retained exact handle (the
                // strongest authority) and drop the journal record only when
                // the deletion is proven; otherwise keep the record and force
                // a rollback failure so a false "RolledBack" can never be
                // reported while a transaction-owned object may still exist.
                journal.ReleaseValidationNamespaceLease();
                if (imgPublished != null && imgRecord != null)
                {
                    journal.CleanupRetainedObjectOrRecordFailure(imgRecord);
                }
                if (vidPublished != null && vidRecord != null)
                {
                    journal.CleanupRetainedObjectOrRecordFailure(vidRecord);
                }
                return Refused(new CleanerException(
                    CleanerFailureCategory.PublishFailed,
                    CleanerFailureStage.Commit,
                    facts.Protocol,
                    $"Failed to publish cleaned bundle to destination paths: {ex.Message}",
                    innerException: ex));
            }
            finally
            {
                // Retained handles belong to the transaction journal and are
                // released by the outer finally only after the transaction is
                // terminal.  In particular, rollback still needs staged
                // handles when validation or preservation fails before commit.
                // The staging directory cleanup is a hard pre-commit gate
                // (above), so there is deliberately no best-effort
                // TryDeleteDirectory here: a directory whose cleanup could
                // not be proven before commit already failed the commit and
                // flows through rollback, which fails closed.
            }

            // -------------------------------------------------------------
            // Step 10: Emit Evidence
            // -------------------------------------------------------------
            // The final MediaArtifact ownership fields (FileIdentity, length,
            // SHA-256) come from the same-handle publication evidence only —
            // never from a pathname re-lookup after the handle was closed, so
            // a foreign object that later occupies the destination can never
            // be re-claimed as this transaction's output.
            var cleanImgArtifact = new MediaArtifact
            {
                CompoundPrimary = cleanupPlan.CompoundPrimary,
                Path = imgPublished!.FinalPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = bundle.PrimaryImage.MimeType,
                ImageContainer = bundle.PrimaryImage.ImageContainer,
                ImageCodec = bundle.PrimaryImage.ImageCodec,
                ByteLength = imgPublished.ByteLength,
                Sha256 = imgPublished.Sha256,
                FileIdentity = imgPublished.FileIdentity
            };

            MediaArtifact? cleanVidArtifact = null;
            if (vidPublished != null && cleanVidPath != null)
            {
                cleanVidArtifact = new MediaArtifact
                {
                    Path = vidPublished.FinalPath,
                    Kind = MediaArtifactKind.MotionVideo,
                    MimeType = bundle.MotionVideo!.MimeType,
                    VideoContainer = bundle.MotionVideo.VideoContainer,
                    VideoCodec = bundle.MotionVideo.VideoCodec,
                    ByteLength = vidPublished.ByteLength,
                    Sha256 = vidPublished.Sha256,
                    FileIdentity = vidPublished.FileIdentity
                };
            }

            sw.Stop();

            return new ProtocolCleanResult
            {
                Success = true,
                CleanedImage = cleanImgArtifact,
                CleanedVideo = cleanVidArtifact,
                CleanedGainMap = bundle.GainMap,
                AuxiliaryMedia = bundle.AuxiliaryMedia,
                PreservationCarriers = bundle.PreservationCarriers,
                RemovedFacts = removedFacts,
                PreservationOutcome = preservationReport.OverallOutcome,
                PreservationReport = preservationReport,
                GainMapExpectedSha256 = preservationBaseline.GainMapExpected
                    ? preservationBaseline.GainMapSha256
                    : null,
                CleanupPlan = cleanupPlan,
                TransactionState = journal.State,
                Duration = sw.Elapsed
            };
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            journal.ReleaseValidationNamespaceLease();
            try
            {
                journal.Rollback(FaultInjectionHook, currentProtocol);
            }
            catch (CleanerException rbEx)
            {
                throw new CleanerException(
                    CleanerFailureCategory.RollbackFailed,
                    CleanerFailureStage.Rollback,
                    currentProtocol,
                    $"Cancellation was requested but rollback failed: {rbEx.Message}",
                    innerException: rbEx);
            }
            throw;
        }
        catch (CleanerException ex)
        {
            return Refused(ex);
        }
        catch (Exception ex)
        {
            sw.Stop();
            journal.ReleaseValidationNamespaceLease();
            try
            {
                journal.Rollback(FaultInjectionHook, currentProtocol);
            }
            catch (CleanerException rbEx)
            {
                return new ProtocolCleanResult
                {
                    Success = false,
                    ErrorMessage = $"Original error: {ex.Message}. Critical rollback failure: {rbEx.Message}",
                    FailureCategory = CleanerFailureCategory.RollbackFailed,
                    FailureStage = CleanerFailureStage.Rollback,
                    TransactionState = CleanerTransactionState.RollbackFailed,
                    PreservationOutcome = PreservationOutcome.PartiallyPreserved,
                    Duration = sw.Elapsed
                };
            }
            return new ProtocolCleanResult
            {
                Success = false,
                ErrorMessage = ex.Message,
                FailureCategory = CleanerFailureCategory.None,
                FailureStage = CleanerFailureStage.Preflight,
                TransactionState = journal.State,
                PreservationOutcome = PreservationOutcome.PartiallyPreserved,
                Duration = sw.Elapsed
            };
        }
        finally
        {
            // Plans issued inside CleanAsync are released here; caller-supplied
            // plans remain owned by the caller.  Retained transaction handles
            // are closed only after the transaction has reached Committed,
            // RolledBack, or RollbackFailed and all exact cleanup attempts have
            // completed.
            journal.DisposeOwnedHandles();
            if (disposeAuthorityAfterClean && cleanupAuthority != null)
            {
                cleanupAuthority.Dispose();
            }
        }
    }
}
