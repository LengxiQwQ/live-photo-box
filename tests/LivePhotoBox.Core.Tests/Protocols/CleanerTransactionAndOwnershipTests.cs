using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;
using Xunit;

namespace LivePhotoBox.Core.Tests.Protocols;

// ==================== Merged from CleanerFourthRoundOwnershipTests.cs ====================

/// <summary>
/// Fourth-round external-gate blockers: staged-output ownership, exact
/// rollback deletion, exception/cancellation staging ownership, and
/// same-thread re-entrant raw-writer authority.
///
/// Core invariant under test: "I need to delete/publish the path that has this
/// File ID" is no longer enough — the transaction must prove "this File ID was
/// created/owned by MY transaction, and the instant I mutate it, it is still
/// that object."  A same-content replacement (same SHA, same length, different
/// filesystem object) must fail closed everywhere in the P2 -> P3 chain.
/// </summary>
public sealed class CleanerFourthRoundOwnershipTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);


    private static async Task<CleanerException> ExpectCleanerExceptionAsync(Func<Task> action)
        => await Assert.ThrowsAsync<CleanerException>(async () => await action());

    /// <summary>
    /// Moves A away and creates a NEW filesystem object B with byte-identical
    /// content at A's former pathname.  This works with P3's intentional
    /// READ|DELETE (no WRITE) lease: an overwrite-in-place would be blocked,
    /// while a rename is the adversarial pathname takeover we must resist.
    /// </summary>
    private sealed record SameContentReplacement(
        string MovedOwnedPath,
        string ForeignPath,
        WindowsFileIdentity OwnedIdentity,
        WindowsFileIdentity ForeignIdentity);

    private static SameContentReplacement MoveOwnedAwayAndPlaceSameContentForeign(
        string path,
        string workspaceRoot,
        string ownedName)
    {
        using var originalHandle = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        WindowsFileIdentity ownedIdentity = WindowsFileIdentity.Capture(originalHandle.SafeFileHandle);
        using var copy = new MemoryStream();
        originalHandle.CopyTo(copy);
        byte[] bytes = copy.ToArray();

        string movedOwnedPath = Path.Combine(workspaceRoot, ownedName);
        File.Move(path, movedOwnedPath);
        using var foreignCreate = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        foreignCreate.Write(bytes);
        foreignCreate.Flush(flushToDisk: true);
        WindowsFileIdentity foreignIdentity = WindowsFileIdentity.Capture(foreignCreate.SafeFileHandle);
        return new SameContentReplacement(movedOwnedPath, path, ownedIdentity, foreignIdentity);
    }

    private static WindowsFileIdentity CaptureDirectoryIdentity(string path)
    {
        using SafeFileHandle handle = WindowsOwnedFilePublisher.OpenOwnedDirectory(path);
        return WindowsFileIdentity.Capture(handle);
    }

    private static WindowsFileIdentity CreateNewTestFile(string path, byte[] bytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        return WindowsFileIdentity.Capture(stream.SafeFileHandle);
    }

    private static WindowsFileIdentity CaptureFileIdentityFromHeldHandle(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return WindowsFileIdentity.Capture(stream.SafeFileHandle);
    }

    private static void DeleteKnownTestFileIfPresent(
        string? path,
        WindowsFileIdentity? expectedIdentity,
        string volumeProbePath)
    {
        if (path is null || expectedIdentity is null || !File.Exists(path))
            return;

        using SafeFileHandle handle = WindowsOwnedFilePublisher.OpenOwnedStagedFile(path, expectedIdentity);
        OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
            handle,
            expectedIdentity,
            volumeProbePath,
            out bool dispositionArmed);
        Assert.True(dispositionArmed, $"Test-only cleanup of '{path}' must use a real exact-object delete disposition.");
        Assert.True(proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked,
            $"Test-only cleanup of '{path}' was not proven: {proof}.");
        Assert.False(File.Exists(path), $"Exact test-only cleanup left '{path}' visible.");
    }

    private static void DeleteKnownEmptyDirectoryIfPresent(
        string? path,
        WindowsFileIdentity? expectedIdentity,
        string volumeProbePath)
    {
        if (path is null || expectedIdentity is null || !Directory.Exists(path))
            return;

        using SafeFileHandle handle = WindowsOwnedFilePublisher.OpenOwnedDirectory(path);
        Assert.Equal(expectedIdentity, WindowsFileIdentity.Capture(handle));
        OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
            handle,
            expectedIdentity,
            volumeProbePath,
            out bool dispositionArmed);
        Assert.True(dispositionArmed, $"Test-only cleanup of '{path}' must use a real exact-directory delete disposition.");
        Assert.True(proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked,
            $"Test-only cleanup of '{path}' was not proven: {proof}.");
        Assert.False(Directory.Exists(path), $"Exact test-only cleanup left '{path}' visible.");
    }

    private static void CleanupSameContentAttack(
        SameContentReplacement replacement,
        string stagingDirectory,
        WindowsFileIdentity stagingDirectoryIdentity,
        string volumeProbePath)
    {
        DeleteKnownTestFileIfPresent(replacement.MovedOwnedPath, replacement.OwnedIdentity, volumeProbePath);
        DeleteKnownTestFileIfPresent(replacement.ForeignPath, replacement.ForeignIdentity, volumeProbePath);
        DeleteKnownEmptyDirectoryIfPresent(stagingDirectory, stagingDirectoryIdentity, volumeProbePath);
    }

    // ------------------------------------------------------------------
    // B1: Rollback exact delete happens on the verified handle; a
    // same-content replacement that appears before rollback runs can never
    // be deleted (identity mismatch on the delete handle).
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Adversarial_Rollback_StagedSameContentReplacedAfterCancel_LeavesForeignObject()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using var cts = new CancellationTokenSource();

        var cleaner = new SourceProtocolCleaner();
        string? stagedReplacement = null;
        string? movedOwnedPath = null;
        string? stagingDirectory = null;
        WindowsFileIdentity? stagingDirectoryIdentity = null;
        SameContentReplacement? replacement = null;

        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "BeforeImageHandleAcquisition")
            {
                // Same-content replacement of the staged output AFTER the
                // Native cleaner created and registered it.  The replacement
                // has a different File ID; rollback must refuse to delete it.
                stagingDirectory = Directory.GetDirectories(workspace.RootDirectory, "staging_*").Single();
                stagedReplacement = Directory.GetFiles(stagingDirectory, "stage-img*").Single();
                stagingDirectoryIdentity = CaptureDirectoryIdentity(stagingDirectory);
                replacement = MoveOwnedAwayAndPlaceSameContentForeign(
                    stagedReplacement, workspace.RootDirectory, "owned-image-before-acquisition.jpg");
                movedOwnedPath = replacement.MovedOwnedPath;
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };

        // Cancellation with a failed rollback is a hard failure: the cleaner
        // must throw with an explicit RollbackFailed state (never pretend the
        // rollback succeeded) because the same-content foreign object at the
        // staged pathname must not be deleted.
        CleanerException cleanEx = await Assert.ThrowsAsync<CleanerException>(() =>
            cleaner.CleanAsync(
                new ProtocolCleanRequest { ExtractedBundle = bundle, CleanupPlan = cleanupPlan },
                workspace,
                cts.Token));
        Assert.Equal(CleanerFailureCategory.RollbackFailed, cleanEx.Category);

        Assert.NotNull(stagedReplacement);
        Assert.True(File.Exists(stagedReplacement), "The same-content foreign staged object must survive rollback.");
        Assert.NotNull(movedOwnedPath);
        Assert.True(File.Exists(movedOwnedPath), "Path absence before exact-handle acquisition cannot prove A is gone.");
        CleanupSameContentAttack(
            Assert.IsType<SameContentReplacement>(replacement),
            Assert.IsType<string>(stagingDirectory),
            Assert.IsType<WindowsFileIdentity>(stagingDirectoryIdentity),
            workspace.RootDirectory);
    }

    // ------------------------------------------------------------------
    // B2: On Native exception / cancellation, staged ownership comes ONLY
    // from the Native registry.  A foreign file injected into the staging
    // directory is never claimed, so rollback cannot delete it.
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Adversarial_CancellationPath_ForeignStagingChild_NotClaimedByRegistry()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using var cts = new CancellationTokenSource();

        var cleaner = new SourceProtocolCleaner();
        string? foreignChildPath = null;
        string? stagingDir = null;
        string? stageAPath = null;
        WindowsFileIdentity? stageAIdentity = null;
        WindowsFileIdentity? foreignChildIdentity = null;
        WindowsFileIdentity? stagingDirectoryIdentity = null;

        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "ImageStaged")
            {
                stagingDir = Directory.GetDirectories(workspace.RootDirectory, "staging_*").Single();
                stageAPath = Directory.GetFiles(stagingDir, "stage-img*").Single();
                stageAIdentity = CaptureFileIdentityFromHeldHandle(stageAPath);
                stagingDirectoryIdentity = CaptureDirectoryIdentity(stagingDir);
                // A foreign file appears in the staging directory while the
                // Native cleaner is (about to be) interrupted.  The Native
                // registry never reported it; CaptureNativeStagedOutputs must
                // NOT claim it as transaction-owned.
                foreignChildPath = Path.Combine(stagingDir, "foreign-injected.bin");
                foreignChildIdentity = CreateNewTestFile(foreignChildPath, [0xAB, 0xCD, 0xEF]);
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };

        // Cancellation with a failed rollback is a hard failure: the foreign
        // child was never claimed as transaction-owned, so rollback refuses to
        // delete it, and the staging directory is left in place.
        CleanerException cleanEx = await Assert.ThrowsAsync<CleanerException>(() =>
            cleaner.CleanAsync(
                new ProtocolCleanRequest { ExtractedBundle = bundle, CleanupPlan = cleanupPlan },
                workspace,
                cts.Token));
        Assert.Equal(CleanerFailureCategory.RollbackFailed, cleanEx.Category);

        // The foreign child survives (never claimed, never deleted), and the
        // staging directory is left in place because it is not empty.
        Assert.NotNull(foreignChildPath);
        Assert.True(File.Exists(foreignChildPath), "A foreign file injected into the staging directory must never be deleted by rollback.");
        Assert.Equal(new byte[] { 0xAB, 0xCD, 0xEF }, File.ReadAllBytes(foreignChildPath));
        Assert.NotNull(stagingDir);
        Assert.True(Directory.Exists(stagingDir), "The staging directory must be left in place when it contains a foreign child.");
        DeleteKnownTestFileIfPresent(stageAPath, stageAIdentity, workspace.RootDirectory);
        DeleteKnownTestFileIfPresent(foreignChildPath, foreignChildIdentity, workspace.RootDirectory);
        DeleteKnownEmptyDirectoryIfPresent(
            stagingDir,
            stagingDirectoryIdentity,
            workspace.RootDirectory);
    }

    // ------------------------------------------------------------------
    // B3: Native -> Managed staging ownership is continuous.  The Managed
    // layer uses the Native registry identity for commit, and re-verifies
    // the exact object on the same path before the move: a same-content
    // replacement between Native return and commit fails closed.
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Adversarial_StagedReplacedBeforeCommit_SameContent_FailsClosed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;

        var cleaner = new SourceProtocolCleaner();
        string? stagedReplacement = null;
        string? movedOwnedPath = null;
        string? stagingDirectory = null;
        WindowsFileIdentity? stagingDirectoryIdentity = null;
        SameContentReplacement? replacement = null;

        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "BeforeImageHandleAcquisition")
            {
                // The Native cleaner returned and registered ownership of its
                // staged object; a same-content object now takes over the path.
                stagingDirectory = Directory.GetDirectories(workspace.RootDirectory, "staging_*").Single();
                stagedReplacement = Directory.GetFiles(stagingDirectory, "stage-img*").Single();
                stagingDirectoryIdentity = CaptureDirectoryIdentity(stagingDirectory);
                replacement = MoveOwnedAwayAndPlaceSameContentForeign(
                    stagedReplacement, workspace.RootDirectory, "owned-image-before-commit.jpg");
                movedOwnedPath = replacement.MovedOwnedPath;
            }
            return Task.CompletedTask;
        };

        ProtocolCleanResult result = await cleaner.CleanAsync(
            new ProtocolCleanRequest { ExtractedBundle = bundle, CleanupPlan = cleanupPlan },
            workspace);

        // Commit must fail closed (the object at the staged path is no longer
        // the exact object Native registered), and the same-content foreign
        // staged object must survive rollback.
        Assert.False(result.Success);
        string? failureMessage = result.ErrorMessage;
        Assert.True(
            failureMessage != null && (
                failureMessage.Contains("no longer matches the identity", StringComparison.OrdinalIgnoreCase) ||
                failureMessage.Contains("identity this transaction registered", StringComparison.OrdinalIgnoreCase) ||
                failureMessage.Contains("not the exact object", StringComparison.OrdinalIgnoreCase) ||
                failureMessage.Contains("foreign", StringComparison.OrdinalIgnoreCase)),
            $"Expected a fail-closed identity error, got: {failureMessage}");

        Assert.NotNull(stagedReplacement);
        Assert.True(File.Exists(stagedReplacement), "The same-content foreign staged object must survive the failed commit.");
        Assert.NotNull(movedOwnedPath);
        Assert.True(File.Exists(movedOwnedPath), "A rename before handle acquisition must not be hidden by pathname absence.");
        Assert.False(
            Directory.GetFiles(workspace.RootDirectory, "clean-img*").Any(),
            "No destination may be published when the staged object was replaced.");
        CleanupSameContentAttack(
            Assert.IsType<SameContentReplacement>(replacement),
            Assert.IsType<string>(stagingDirectory),
            Assert.IsType<WindowsFileIdentity>(stagingDirectoryIdentity),
            workspace.RootDirectory);
    }

    // ------------------------------------------------------------------
    // B4: thread-local authority cannot be borrowed by a SAME-thread
    // re-entrant external callback.  The cleaner suspends its capability
    // across the cancellation callback; a raw writer invoked from inside the
    // callback must fail with AuthorityViolation.
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task ProductionChain_SameThreadReentrantCancelCallback_CannotBorrowCleanerAuthority()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();

        var probe = new ReentrantProbe { Context = attempt.ContextLease.Handle };
        GCHandle probeHandle = GCHandle.Alloc(probe);
        try
        {
            unsafe
            {
                delegate* unmanaged[Cdecl]<nint, int> fn = &ReentrantCancelCallback;
                NativeResult setResult = TestHarnessNativeMethods.TestSetCancelCallback(
                    attempt.ContextLease.Handle, (nint)fn, GCHandle.ToIntPtr(probeHandle));
                Assert.Equal(NativeResult.Ok, setResult);
            }

            string cleanedPath = outputFixture.AllocateFilePath("clean-img", ".jpg");
            IReadOnlyList<RemovedProtocolFact> removed = await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null, cleanedPath, null);

            Assert.NotEmpty(removed);
            Assert.True(File.Exists(cleanedPath), "The authorized clean must still succeed.");

            // The re-entrant raw writer ran on the SAME native thread while the
            // cleaner's cancellation callback was live.  It must have been
            // rejected: the capability window is suspended across the callback.
            Assert.NotNull(probe.Result);
            Assert.Equal(NativeResult.AuthorityViolation, probe.Result!.Value);
        }
        finally
        {
            probeHandle.Free();
        }
    }

    [DllImport("LivePhotoBox.Native.dll", EntryPoint = "lpb_jpeg_inject_xmp", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe NativeResult JpegInjectXmp(
        nint context,
        byte* input,
        nuint inputSize,
        byte* xmpXml,
        nuint xmpXmlSize,
        byte* output,
        nuint outputSize,
        out nuint outWritten);

    private static unsafe NativeResult InjectJpegXmpRaw(nint contextHandle)
    {
        byte[] input = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] xmp = System.Text.Encoding.UTF8.GetBytes("<x:xmpmeta/>");
        byte[] output = new byte[4096];
        fixed (byte* pInput = input)
        fixed (byte* pXmp = xmp)
        fixed (byte* pOutput = output)
        {
            return JpegInjectXmp(
                contextHandle,
                pInput,
                (nuint)input.Length,
                pXmp,
                (nuint)xmp.Length,
                pOutput,
                (nuint)output.Length,
                out _);
        }
    }

    private sealed class ReentrantProbe
    {
        public nint Context;
        public NativeResult? Result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReentrantCancelCallback(nint userData)
    {
        if (userData == nint.Zero) return 0;
        try
        {
            GCHandle handle = GCHandle.FromIntPtr(userData);
            if (handle.IsAllocated && handle.Target is ReentrantProbe probe)
            {
                // Same native thread as the authorized cleaner, same context —
                // but the cleaner has suspended its capability across this
                // external callback boundary.  The raw destructive primitive
                // must fail the authority gate instead of borrowing it.
                probe.Result = InjectJpegXmpRaw(probe.Context);
            }
        }
        catch
        {
            // Best effort: the probe must never crash the clean.
        }
        return 0; // do not actually cancel
    }
}

// ==================== Merged from CleanerFifthRoundOwnershipTests.cs ====================

/// <summary>
/// Fifth-round external-gate blockers (B1-B4): the final ownership window is
/// the one BETWEEN "the object was created/published" and "the registry record
/// was established", plus the last two bare-pathname mutation points.
///
/// Invariant: ownership must be established from the creating/publishing
/// HANDLE.  No code path may re-open a pathname to re-create ownership, and no
/// failure path may bare-delete by pathname.  A foreign object that occupies an
/// expected output path, a legacy fixed temp name, or a same-content
/// replacement must fail closed and survive.
/// </summary>
public sealed class CleanerFifthRoundOwnershipTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static unsafe void InitFacts(NativeRemovedProtocolFact* facts, int count)
    {
        for (int i = 0; i < count; i++)
        {
            facts[i].StructSize = (uint)sizeof(NativeRemovedProtocolFact);
        }
    }

    // ------------------------------------------------------------------
    // B1 (evidence): the Native ownership registry is captured from the
    // publishing handle, so the registered identity must exactly match the
    // filesystem object that was published to the destination path.  This is
    // the continuous chain: create handle -> exact identity -> registry ->
    // publish -> commit/rollback on the same exact identity.
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Production_NativeRegistryIdentity_MatchesPublishedObjectOnDisk()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();
        string outPath = outputFixture.AllocateFilePath("registry-identity", ".jpg");

        IReadOnlyList<RemovedProtocolFact> removed = await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
            attempt, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null, outPath, null);
        Assert.NotEmpty(removed);

        Assert.True(File.Exists(outPath));
        var records = NativeCleanService.QueryStagedOutputs(attempt);
        var record = Assert.Single(records);
        Assert.Equal(MediaArtifactKind.PrimaryImage, record.ArtifactRole);

        WindowsFileIdentity disk = WindowsFileIdentity.Capture(outPath);
        Assert.Equal(disk.VolumeSerialNumber, record.VolumeSerial);
        Assert.Equal(disk.FileIndex, record.FileIndex);
        Assert.Equal(disk.LinkCount, record.LinkCount);
    }

    // ------------------------------------------------------------------
    // B3: the Native BUFFER_TOO_SMALL failure path must remove only the exact
    // object the transaction published (identity from the creating handle).
    // It must never bare-delete by pathname.  After the failure the output
    // path is empty again and the ownership registry is cleared.
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Adversarial_NativeBufferTooSmall_LeavesOnlyOwnedOutputForTransactionRollback()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();
        string outPath = outputFixture.AllocateFilePath("buffer-too-small", ".jpg");

        unsafe
        {
            var facts = new NativeRemovedProtocolFact[1];
            fixed (NativeRemovedProtocolFact* pFacts = facts)
            {
                InitFacts(pFacts, 1);
                nuint outCount = 0;
                NativeResult res = NativeMethods.CleanSourceProtocolWithCleanupPlan(
                    attempt.ContextLease.Handle, attempt.NativeHandle, attempt.Generation,
                    bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null,
                    outPath, null, pFacts, 0, out outCount);

                Assert.Equal(NativeResult.BufferTooSmall, res);
            }
        }

        // The Native BUFFER_TOO_SMALL path never pathname-deletes.  The
        // published object and its ownership registry record are left intact so
        // that only the transaction rollback (exact verified handle +
        // FileDispositionInfo) may remove the object this transaction created.
        // A same-content replacement or foreign object that took over the path
        // is therefore never at risk, and the caller can retry with a larger
        // buffer or roll back through the registry.
        Assert.True(File.Exists(outPath), "The published object is left for the transaction rollback to decide.");
        var records = NativeCleanService.QueryStagedOutputs(attempt);
        var record = Assert.Single(records);
        WindowsFileIdentity disk = WindowsFileIdentity.Capture(outPath);
        Assert.Equal(disk.VolumeSerialNumber, record.VolumeSerial);
        Assert.Equal(disk.FileIndex, record.FileIndex);
        Assert.Equal(disk.LinkCount, record.LinkCount);
    }

    // ------------------------------------------------------------------
    // B4: the Samsung HEIF cleaner must never pre-delete a fixed temp
    // pathname.  It creates a unique temp (CreateNew semantics), publishes it
    // no-overwrite, and only ever cleans its own objects.  A foreign file
    // that happens to sit on the legacy fixed temp name must survive.
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Adversarial_HeicLegacyFixedTempName_InjectedSurvivesClean()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();
        string outPath = outputFixture.AllocateFilePath("clean-samsung", ".heic");
        string injectedTemp = outPath + ".lpb-heif-cleaning-tmp";
        File.WriteAllBytes(injectedTemp, [0xDE, 0xAD, 0xBE, 0xEF]);

        unsafe
        {
            var facts = new NativeRemovedProtocolFact[256];
            fixed (NativeRemovedProtocolFact* pFacts = facts)
            {
                InitFacts(pFacts, 256);
                nuint outCount = 0;
                NativeResult res = NativeMethods.CleanSourceProtocolWithCleanupPlan(
                    attempt.ContextLease.Handle, attempt.NativeHandle, attempt.Generation,
                    bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null,
                    outPath, null, pFacts, 256, out outCount);
                Assert.Equal(NativeResult.Ok, res);
            }
        }

        Assert.True(File.Exists(outPath), "The Samsung HEIC clean must publish its output.");
        Assert.True(File.Exists(injectedTemp), "A foreign file on the legacy fixed temp name must never be pre-deleted.");
        Assert.Equal([0xDE, 0xAD, 0xBE, 0xEF], File.ReadAllBytes(injectedTemp));
    }

    // ------------------------------------------------------------------
    // Sixth-round gate: ownership for the three dedicated Cleaner sinks
    // (MP4 video, Samsung SEF JPEG, Samsung HEIC) must be continuous from the
    // creating handle.  Each sink writes, publishes and captures identity with
    // ONE handle; the registry record must exactly match the filesystem object
    // on disk.  These tests drive each real sink (not the OPPO write_file_binary
    // path) so the sink-specific chain is actually covered.
    // ------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Production_Mp4VideoSink_RegistryIdentity_MatchesPublishedObjectOnDisk()
    {
        string samplePath = ResolveSample("vivo.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();
        string outPath = outputFixture.AllocateFilePath("clean-vivo", ".jpg");
        string outVidPath = outputFixture.AllocateFilePath("clean-vivo-video", ".mp4");

        IReadOnlyList<RemovedProtocolFact> removed = await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
            attempt, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null, outPath, outVidPath);
        Assert.NotEmpty(removed);

        Assert.True(File.Exists(outVidPath), "The MP4 sink must publish its video output.");
        var records = NativeCleanService.QueryStagedOutputs(attempt);

        bool found = false;
        ulong videoVolumeSerial = 0, videoFileIndex = 0;
        uint videoLinkCount = 0;
        foreach (var r in records)
        {
            if (r.ArtifactRole == MediaArtifactKind.MotionVideo)
            {
                videoVolumeSerial = r.VolumeSerial;
                videoFileIndex = r.FileIndex;
                videoLinkCount = r.LinkCount;
                found = true;
                break;
            }
        }
        Assert.True(found, "The MP4 sink must register the published video object in the ownership registry.");

        WindowsFileIdentity videoDisk = WindowsFileIdentity.Capture(outVidPath);
        Assert.Equal(videoDisk.VolumeSerialNumber, videoVolumeSerial);
        Assert.Equal(videoDisk.FileIndex, videoFileIndex);
        Assert.Equal(videoDisk.LinkCount, videoLinkCount);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Production_SamsungSefJpegSink_RegistryIdentity_MatchesPublishedObjectOnDisk()
    {
        string samplePath = ResolveSample("三星.jpg");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();
        string outPath = outputFixture.AllocateFilePath("clean-samsung-jpeg", ".jpg");

        Assert.NotNull(bundle.CleanupSource);
        IReadOnlyList<RemovedProtocolFact> removed = await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
            attempt, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, bundle.CleanupSource.Path, outPath, null);
        Assert.NotEmpty(removed);

        Assert.True(File.Exists(outPath), "The Samsung SEF sink must publish its output.");
        var records = NativeCleanService.QueryStagedOutputs(attempt);
        var record = Assert.Single(records);
        Assert.Equal(MediaArtifactKind.PrimaryImage, record.ArtifactRole);

        WindowsFileIdentity disk = WindowsFileIdentity.Capture(outPath);
        Assert.Equal(disk.VolumeSerialNumber, record.VolumeSerial);
        Assert.Equal(disk.FileIndex, record.FileIndex);
        Assert.Equal(disk.LinkCount, record.LinkCount);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "CleanerProductionChain")]
    public async Task Production_SamsungHeicSink_RegistryIdentity_MatchesPublishedObjectOnDisk()
    {
        string samplePath = ResolveSample("三星.heic");
        using var workspace = new MediaWorkspace();
        using var outputFixture = new TestFixtureWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, null, workspace);
        using CleanupPlan cleanupPlan = bundle.CleanupPlan!;
        using CleanupPlanAttempt attempt = cleanupPlan.BeginCleanupAttempt();
        string outPath = outputFixture.AllocateFilePath("clean-samsung-heic", ".heic");

        IReadOnlyList<RemovedProtocolFact> removed = await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
            attempt, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null, outPath, null);
        Assert.NotEmpty(removed);

        Assert.True(File.Exists(outPath), "The Samsung HEIC sink must publish its output.");
        var records = NativeCleanService.QueryStagedOutputs(attempt);
        var record = Assert.Single(records);
        Assert.Equal(MediaArtifactKind.PrimaryImage, record.ArtifactRole);

        WindowsFileIdentity disk = WindowsFileIdentity.Capture(outPath);
        Assert.Equal(disk.VolumeSerialNumber, record.VolumeSerial);
        Assert.Equal(disk.FileIndex, record.FileIndex);
        Assert.Equal(disk.LinkCount, record.LinkCount);
    }
}

// ==================== Merged from CleanerEighthRoundOwnershipTests.cs ====================

/// <summary>
/// Eighth-round external-gate closeout: the LAST ownership seam is the
/// publish step itself.  Every active Cleaner sink must publish through the
/// SAME HANDLE that created and wrote the object
/// (SetFileInformationByHandle / FileRenameInfo, ReplaceIfExists = FALSE) and
/// must never hand a pathname to MoveFileExW as the "source" of ownership.
///
/// The publish-race seam (lpb_test_set_cleaner_publish_fault) is now
/// ARTIFACT-ROLE TARGETED: it fires exactly once, immediately before the first
/// publish whose artifact role equals the armed target (PrimaryImage for the
/// generic/SEF/HEIC sinks, MotionVideo for the MP4 sink).  Publishes for any
/// other role run normally and never consume the seam, so a test named after
/// one sink can no longer be silently satisfied by an earlier PrimaryImage
/// publish.  A harness-only getter records which role actually consumed the
/// seam, and every test asserts it.
///
/// MP4 tests use the REAL Vivo legacy dual-file pair (vivo双文件.jpg +
/// vivo双文件.mp4) and assert the detected protocol (VivoLegacyDualFile) and a
/// MotionVideo residue, which pins the production chain to
/// clean_vivo_legacy_video -> stream_clean_mp4_bytes ->
/// lpb_publish_cleaner_output_handle(artifact_role = MotionVideo) instead of
/// the generic write_file_binary path.
///
/// Failure-cleanup variant: the targeted sink's destination is pre-occupied by
/// a foreign object, so its no-overwrite publish fails.  For the MP4 case the
/// PrimaryImage destination stays FREE so PrimaryImage really publishes and is
/// registered FIRST, then the MotionVideo sink fails.  The failure cleanup
/// (FileDispositionInfo through the owned handle) must delete only the
/// transaction-owned object and must never bare-delete by pathname: both the
/// temp-pathname foreign object and the destination foreign object must
/// survive byte-for-byte.
/// </summary>
public sealed class CleanerEighthRoundOwnershipTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static async Task<(ExtractedMediaBundle Bundle, MediaWorkspace Workspace)> ExtractAsync(
        string samplePath,
        string? secondaryPath = null)
    {
        var workspace = new MediaWorkspace();
        using var inspected = await new SourceInspector().InspectWithPlanAsync(samplePath, secondaryPath);
        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan, samplePath, secondaryPath, workspace);
        return (bundle, workspace);
    }

    // The seam writes a well-known 24-byte ASCII marker into the foreign
    // object it creates at the stolen temp pathname.
    private static ReadOnlySpan<byte> ForeignMarker => "LPB-FOREIGN-RACE-MARKER"u8;

    /// <summary>
    /// One sink under adversarial test: which real sample drives it, which
    /// artifact role the publish-race seam is armed for (and MUST be consumed
    /// by), and whether the sample must resolve to the Vivo legacy dual-file
    /// chain (the dedicated MP4 / stream_clean_mp4_bytes sink).
    /// </summary>
    private sealed record CleanerSinkCase(
        string SamplePath,
        string? SecondaryPath,
        string InputPrefix,
        string InputExt,
        string OutputPrefix,
        string OutputExt,
        string? VideoOutputPrefix,
        MediaArtifactKind SeamTarget,
        bool RequireVivoLegacyDualChain = false);

    private static List<string> FindForeignMarkerFiles(string rootDir)
    {
        var hits = new List<string>();
        foreach (string file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length < ForeignMarker.Length)
                {
                    continue;
                }
                Span<byte> head = stackalloc byte[ForeignMarker.Length];
                int read = fs.Read(head);
                if (read >= ForeignMarker.Length && head.SequenceEqual(ForeignMarker))
                {
                    hits.Add(file);
                }
            }
            catch (IOException)
            {
                // Transient share/race on a file that is being moved or deleted;
                // it is not a stable foreign object, so it is not evidence.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return hits;
    }

    private static List<string> FindRaceSideFiles(string rootDir)
    {
        try
        {
            return Directory.EnumerateFiles(rootDir, "*lpb-race-side*", SearchOption.AllDirectories).ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return new List<string>();
        }
    }

    private static void AssertFileDoesNotCarryForeignMarker(string path)
    {
        byte[] head = new byte[ForeignMarker.Length];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.True(fs.Read(head, 0, ForeignMarker.Length) >= ForeignMarker.Length,
                "Published object must be at least as large as the foreign marker.");
        }

        Assert.False(head.AsSpan().SequenceEqual(ForeignMarker),
            "The destination must contain the real cleaned payload, never the foreign marker.");
    }

    private static void AssertRegistryIdentity(
        string path,
        uint volumeSerial,
        ulong fileIndex,
        uint linkCount)
    {
        WindowsFileIdentity disk = WindowsFileIdentity.Capture(path);
        Assert.Equal(disk.VolumeSerialNumber, volumeSerial);
        Assert.Equal(disk.FileIndex, fileIndex);
        Assert.Equal(disk.LinkCount, linkCount);
    }

    /// <summary>
    /// Harness-only proof of where the seam actually fired: exactly once, and
    /// only by the targeted artifact role.  This is what prevents a test named
    /// after one sink from silently exercising another.
    /// </summary>
    private static void AssertSeamConsumedOn(nint contextHandle, MediaArtifactKind expectedRole)
    {
        NativeResult ok = TestHarnessNativeMethods.GetCleanerPublishFault(
            contextHandle, out int lastTriggeredArtifactRole, out int triggerCount);
        Assert.Equal(NativeResult.Ok, ok);
        Assert.Equal(1, triggerCount);
        Assert.Equal((int)expectedRole, lastTriggeredArtifactRole);
    }

    // ------------------------------------------------------------------
    // Publish-race: the temp pathname is taken over by a foreign object
    // immediately before the TARGETED sink's publish.  The handle-based
    // publish must move the ORIGINAL object to the destination, register the
    // ORIGINAL object's identity, and leave the foreign object untouched at
    // its temp pathname.  Publishes that ran BEFORE the targeted sink (e.g.
    // PrimaryImage before MotionVideo) must not consume the seam.
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PublishRace_GenericJpegSink_ForeignTempObjectSurvives()
    {
        await AssertPublishRaceAsync(new CleanerSinkCase(
            ResolveSample("oppo.jpg"), null, "race-oppo", ".jpg", "clean-race-oppo", ".jpg", null,
            MediaArtifactKind.PrimaryImage));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PublishRace_Mp4Sink_ForeignTempObjectSurvives()
    {
        // Real Vivo legacy dual-file pair -> LPB_SOURCE_PROTOCOL_VIVO_LEGACY_DUAL,
        // whose production chain runs write_file_binary(PrimaryImage) first and
        // THEN clean_vivo_legacy_video -> stream_clean_mp4_bytes (MotionVideo).
        // The seam is armed for MotionVideo, so the PrimaryImage publish that
        // runs first MUST NOT consume it; only the MP4 sink publish may.
        await AssertPublishRaceAsync(new CleanerSinkCase(
            ResolveSample("vivo双文件.jpg"),
            ResolveSample("vivo双文件.mp4"),
            "race-vivo", ".jpg", "clean-race-vivo", ".jpg", "clean-race-vivo-video",
            MediaArtifactKind.MotionVideo,
            RequireVivoLegacyDualChain: true));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PublishRace_SamsungSefJpegSink_ForeignTempObjectSurvives()
    {
        await AssertPublishRaceAsync(new CleanerSinkCase(
            ResolveSample("三星.jpg"), null, "race-samsung-jpeg", ".jpg", "clean-race-samsung-jpeg", ".jpg", null,
            MediaArtifactKind.PrimaryImage));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PublishRace_SamsungHeicSink_ForeignTempObjectSurvives()
    {
        await AssertPublishRaceAsync(new CleanerSinkCase(
            ResolveSample("三星.heic"), null, "race-samsung-heic", ".heic", "clean-race-samsung-heic", ".heic", null,
            MediaArtifactKind.PrimaryImage));
    }

    private static async Task AssertPublishRaceAsync(CleanerSinkCase c)
    {
        (ExtractedMediaBundle bundle, MediaWorkspace workspace) = await ExtractAsync(c.SamplePath, c.SecondaryPath);
        using var workspaceLease = workspace;
        using var extractionCleanupPlan = bundle.CleanupPlan;
        using var outputFixture = new TestFixtureWorkspace();
        using var context = TestNativeContext.Create();
        using var plan = await TestCleanerPlans.IssueFromBundleAsync(context, bundle);

        if (c.RequireVivoLegacyDualChain)
        {
            // Pins the production chain to Vivo legacy dual-file:
            // write_file_binary(PrimaryImage) -> clean_vivo_legacy_video ->
            // stream_clean_mp4_bytes -> lpb_publish_cleaner_output_handle with
            // artifact_role == MotionVideo (NOT the generic write_file_binary
            // MotionVideo path, which only runs for Vivo X300 / Oppo).
            Assert.Equal(SourceProtocol.VivoLegacyDualFile, bundle.SourceFacts.Protocol);
            Assert.Contains(bundle.SourceFacts.ConfirmedResidues,
                r => r.ArtifactRole == MediaArtifactKind.MotionVideo);
        }

        string outPath = outputFixture.AllocateFilePath(c.OutputPrefix, c.OutputExt);
        string? outVidPath = c.VideoOutputPrefix is null
            ? null
            : outputFixture.AllocateFilePath(c.VideoOutputPrefix, ".mp4");

        // Arm the one-shot seam for exactly the targeted sink.
        NativeResult armed = TestHarnessNativeMethods.SetCleanerPublishFault(context.Handle, 1, (int)c.SeamTarget);
        Assert.Equal(NativeResult.Ok, armed);

        using CleanupPlanAttempt attempt = plan.BeginCleanupAttempt();
        IReadOnlyList<RemovedProtocolFact> removed =
            await NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, bundle.PrimaryImage!.Path, bundle.MotionVideo?.Path,
                bundle.CleanupSource?.Path, outPath, outVidPath);

        Assert.NotEmpty(removed);

        var records = NativeCleanService.QueryStagedOutputs(attempt);

        // PrimaryImage published first through its own sink, registered the
        // ORIGINAL object's identity at outPath, and must NOT have consumed a
        // MotionVideo-targeted seam.
        Assert.True(File.Exists(outPath), "The handle-based publish must move the original object to the destination.");
        Assert.Contains(records, r => r.ArtifactRole == MediaArtifactKind.PrimaryImage);
        var primary = records.Single(r => r.ArtifactRole == MediaArtifactKind.PrimaryImage);
        AssertRegistryIdentity(outPath, primary.VolumeSerial, primary.FileIndex, primary.LinkCount);
        AssertFileDoesNotCarryForeignMarker(outPath);

        if (outVidPath is not null)
        {
            // The MotionVideo publish reached the MP4 sink, consumed the seam
            // exactly there, and registered the ORIGINAL owned MP4 object's
            // identity at outVidPath -- not a foreign object and not the
            // PrimaryImage object.
            Assert.True(File.Exists(outVidPath), "The MotionVideo handle-based publish must move the original MP4 object to the destination.");
            Assert.Contains(records, r => r.ArtifactRole == MediaArtifactKind.MotionVideo);
            var motion = records.Single(r => r.ArtifactRole == MediaArtifactKind.MotionVideo);
            AssertRegistryIdentity(outVidPath, motion.VolumeSerial, motion.FileIndex, motion.LinkCount);
            AssertFileDoesNotCarryForeignMarker(outVidPath);
        }

        // The seam was consumed exactly once, by exactly the targeted sink.
        AssertSeamConsumedOn(context.Handle, c.SeamTarget);

        // The foreign object survives byte-for-byte at the stolen temp
        // pathname: exactly one marker file remains in the staging root, and
        // it is neither destination.
        List<string> foreign = FindForeignMarkerFiles(outputFixture.RootDirectory);
        Assert.Single(foreign);
        Assert.NotEqual(outPath, foreign[0]);
        if (outVidPath is not null)
        {
            Assert.NotEqual(outVidPath, foreign[0]);
        }

        // The owned object was renamed by handle from temp -> destination, so
        // the seam's side pathname must be empty afterwards.
        Assert.Empty(FindRaceSideFiles(outputFixture.RootDirectory));
    }

    // ------------------------------------------------------------------
    // Failure-cleanup race: the TARGETED sink's destination is pre-occupied
    // and its temp pathname is taken over.  Publish fails.  Failure cleanup
    // must act through the owned HANDLE only: the temp-pathname foreign
    // object and the destination foreign object both survive byte-for-byte.
    // For the MP4 case, PrimaryImage publishes (and registers) FIRST because
    // its destination stays free; only the MotionVideo sink fails.
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FailureCleanup_GenericJpegSink_ForeignTempAndDestinationSurvive()
    {
        await AssertFailureCleanupAsync(new CleanerSinkCase(
            ResolveSample("oppo.jpg"), null, "fail-oppo", ".jpg", "clean-fail-oppo", ".jpg", null,
            MediaArtifactKind.PrimaryImage));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FailureCleanup_Mp4Sink_ForeignTempAndDestinationSurvive()
    {
        // Real Vivo legacy dual-file pair; seam armed for MotionVideo only.
        // outPath stays FREE so PrimaryImage really publishes and registers
        // first; only outVidPath is pre-occupied so the MP4 sink's
        // no-overwrite publish fails.
        await AssertFailureCleanupAsync(new CleanerSinkCase(
            ResolveSample("vivo双文件.jpg"),
            ResolveSample("vivo双文件.mp4"),
            "fail-vivo", ".jpg", "clean-fail-vivo", ".jpg", "clean-fail-vivo-video",
            MediaArtifactKind.MotionVideo,
            RequireVivoLegacyDualChain: true));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FailureCleanup_SamsungSefJpegSink_ForeignTempAndDestinationSurvive()
    {
        await AssertFailureCleanupAsync(new CleanerSinkCase(
            ResolveSample("三星.jpg"), null, "fail-samsung-jpeg", ".jpg", "clean-fail-samsung-jpeg", ".jpg", null,
            MediaArtifactKind.PrimaryImage));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task FailureCleanup_SamsungHeicSink_ForeignTempAndDestinationSurvive()
    {
        await AssertFailureCleanupAsync(new CleanerSinkCase(
            ResolveSample("三星.heic"), null, "fail-samsung-heic", ".heic", "clean-fail-samsung-heic", ".heic", null,
            MediaArtifactKind.PrimaryImage));
    }

    private static async Task AssertFailureCleanupAsync(CleanerSinkCase c)
    {
        (ExtractedMediaBundle bundle, MediaWorkspace workspace) = await ExtractAsync(c.SamplePath, c.SecondaryPath);
        using var workspaceLease = workspace;
        using var extractionCleanupPlan = bundle.CleanupPlan;
        using var outputFixture = new TestFixtureWorkspace();
        using var context = TestNativeContext.Create();
        using var plan = await TestCleanerPlans.IssueFromBundleAsync(context, bundle);

        if (c.RequireVivoLegacyDualChain)
        {
            Assert.Equal(SourceProtocol.VivoLegacyDualFile, bundle.SourceFacts.Protocol);
            Assert.Contains(bundle.SourceFacts.ConfirmedResidues,
                r => r.ArtifactRole == MediaArtifactKind.MotionVideo);
        }

        string outPath = outputFixture.AllocateFilePath(c.OutputPrefix, c.OutputExt);
        string? outVidPath = c.VideoOutputPrefix is null
            ? null
            : outputFixture.AllocateFilePath(c.VideoOutputPrefix, ".mp4");

        // Foreign object occupies the TARGETED sink's destination so its
        // no-overwrite publish fails closed instead of replacing it.
        byte[] destForeign = "LPB-DEST-FOREIGN-OBJECT"u8.ToArray();
        if (outVidPath is not null)
        {
            // MP4 case: only the MotionVideo destination is pre-occupied.  The
            // PrimaryImage destination must stay FREE so PrimaryImage publishes
            // and registers BEFORE the MotionVideo sink fails.
            File.WriteAllBytes(outVidPath, destForeign);
        }
        else
        {
            // Single-sink case: the PrimaryImage destination is the target.
            File.WriteAllBytes(outPath, destForeign);
        }

        NativeResult armed = TestHarnessNativeMethods.SetCleanerPublishFault(context.Handle, 1, (int)c.SeamTarget);
        Assert.Equal(NativeResult.Ok, armed);

        using CleanupPlanAttempt attempt = plan.BeginCleanupAttempt();
        // Aligned with cb1235df (NativeCleanService.cs:55-58): native cleaner failures
        // surface as typed CleanerException while preserving every foreign object byte-for-byte.
        await Assert.ThrowsAsync<CleanerException>(() =>
            NativeCleanService.CleanSourceProtocolWithCleanupPlanAsync(
                attempt, bundle.PrimaryImage!.Path, bundle.MotionVideo?.Path,
                bundle.CleanupSource?.Path, outPath, outVidPath));

        var records = NativeCleanService.QueryStagedOutputs(attempt);

        if (outVidPath is not null)
        {
            // The MotionVideo publish failed BEFORE any MotionVideo record
            // could be registered; the destination foreign object survived
            // byte-for-byte.
            Assert.Equal(destForeign, File.ReadAllBytes(outVidPath));
            Assert.DoesNotContain(records, r => r.ArtifactRole == MediaArtifactKind.MotionVideo);

            // PrimaryImage published first (its destination was free), was
            // registered with the ORIGINAL object's identity, and did NOT
            // consume the MotionVideo-targeted seam.
            Assert.True(File.Exists(outPath), "PrimaryImage must publish before the MotionVideo sink fails.");
            Assert.Contains(records, r => r.ArtifactRole == MediaArtifactKind.PrimaryImage);
            var primary = records.Single(r => r.ArtifactRole == MediaArtifactKind.PrimaryImage);
            AssertRegistryIdentity(outPath, primary.VolumeSerial, primary.FileIndex, primary.LinkCount);
            AssertFileDoesNotCarryForeignMarker(outPath);
        }
        else
        {
            // The destination foreign object was never covered or deleted.
            Assert.Equal(destForeign, File.ReadAllBytes(outPath));
            Assert.DoesNotContain(records, r => r.ArtifactRole == MediaArtifactKind.PrimaryImage);
        }

        // The seam was consumed exactly once, by exactly the targeted sink.
        AssertSeamConsumedOn(context.Handle, c.SeamTarget);

        // The temp-pathname foreign object (seam marker) survives byte-for-byte.
        List<string> foreign = FindForeignMarkerFiles(outputFixture.RootDirectory);
        Assert.Single(foreign);

        // No race-side leftover: the owned object's failure cleanup was
        // exact-handle (FileDispositionInfo), and the publish never moved a
        // foreign object.
        Assert.Empty(FindRaceSideFiles(outputFixture.RootDirectory));
    }
}

// ==================== Merged from CleanerManagedCommitOwnershipTests.cs ====================

/// <summary>
/// P3 final-commit object-identity adversarial proofs.  The validation-window
/// cases prove that the strict staging-directory lease denies source pathname
/// replacement before path-based validators run.  The post-publish cases use
/// the still-retained exact handle outside that namespace to prove that a
/// foreign rename/alias cannot hide an owned object from rollback.  Together
/// they prove that validation and publication remain bound to the same object.
/// </summary>
public sealed class CleanerManagedCommitOwnershipTests
{
    private const string ForeignMarkerText = "LPB-MANAGED-COMMIT-FOREIGN";
    private static readonly byte[] ForeignMarker = Encoding.UTF8.GetBytes(ForeignMarkerText);

    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static async Task<(ExtractedMediaBundle Bundle, TestNativeContext Context, CleanupPlan Plan)> PrepareAsync(
        string samplePath,
        string? secondaryPath,
        TestFixtureWorkspace workspace)
    {
        var facts = await new SourceInspector().InspectAsync(samplePath, secondaryPath);
        ExtractedMediaBundle extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, secondaryPath, workspace);
        TestNativeContext nativeContext = TestNativeContext.Create();
        CleanupPlan cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        return (extracted, nativeContext, cleanupPlan);
    }

    private static (string StagingDir, string StagedPath) FindStagedFile(TestFixtureWorkspace workspace, string pattern)
    {
        string stagingDir = Assert.Single(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
        string stagedPath = Assert.Single(Directory.GetFiles(stagingDir, pattern));
        return (stagingDir, stagedPath);
    }

    /// <summary>
    /// Workspace that pins the Cleaner's publish destination for a role to a
    /// caller-chosen pathname (so the test can occupy it with a foreign object
    /// deterministically at the seam).  Only used to PRE-ALLOCATE the
    /// destination name; nothing is created before the seam.
    /// </summary>
    private sealed class FixedPublishWorkspace : IMediaWorkspace
    {
        private readonly IMediaWorkspace _inner;
        private readonly string? _fixedImagePath;
        private readonly string? _fixedVideoPath;

        public FixedPublishWorkspace(IMediaWorkspace inner, string? fixedImagePath, string? fixedVideoPath)
        {
            _inner = inner;
            _fixedImagePath = fixedImagePath;
            _fixedVideoPath = fixedVideoPath;
        }

        public string RootDirectory => _inner.RootDirectory;

        public string AllocateFilePath(string prefix, string extension)
        {
            if (prefix == "clean-img" && _fixedImagePath != null) return _fixedImagePath;
            if (prefix == "clean-vid" && _fixedVideoPath != null) return _fixedVideoPath;
            return _inner.AllocateFilePath(prefix, extension);
        }

        public Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
            => _inner.ComputeFileSha256Async(filePath, cancellationToken);

        public Task AssertSourceUnmodifiedAsync(string sourcePath, string expectedSha256, CancellationToken cancellationToken = default)
            => _inner.AssertSourceUnmodifiedAsync(sourcePath, expectedSha256, cancellationToken);

        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    // ---------------------------------------------------------------------
    // P3 immediate-ownership boundary.  A path rename before handle
    // acquisition is deliberately NOT proof that the object is gone: without
    // an exact retained handle, rollback must fail closed.  Once acquisition
    // succeeds, the same rename is cleaned through that exact handle.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImmediateImageHandle_BeforeAcquisitionRenameAway_FailsRollbackClosed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? movedOwnedPath = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "BeforeImageHandleAcquisition")
                {
                    triggerCount++;
                    string stagedImage = FindStagedFile(workspace, "stage-img*").StagedPath;
                    movedOwnedPath = Path.Combine(workspace.RootDirectory, "owned-image-before-acquisition.jpg");
                    File.Move(stagedImage, movedOwnedPath);
                    throw new IOException("Simulated image rename before retained-handle acquisition.");
                }
                return Task.CompletedTask;
            };

            try
            {
                ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.NotNull(movedOwnedPath);
                Assert.True(File.Exists(movedOwnedPath), "A missing staging pathname without an exact handle must not be treated as object-gone.");
                Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            }
            finally
            {
                if (movedOwnedPath != null && File.Exists(movedOwnedPath)) File.Delete(movedOwnedPath);
            }

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImmediateImageHandle_AfterAcquisitionRenameAway_ExactHandleRollsBack()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? movedOwnedPath = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "ImageHandleAcquired")
                {
                    triggerCount++;
                    string stagedImage = FindStagedFile(workspace, "stage-img*").StagedPath;
                    movedOwnedPath = Path.Combine(workspace.RootDirectory, "owned-image-after-acquisition.jpg");
                    File.Move(stagedImage, movedOwnedPath);
                    throw new IOException("Simulated image rename after retained-handle acquisition.");
                }
                return Task.CompletedTask;
            };

            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Equal(1, triggerCount);
            Assert.NotNull(movedOwnedPath);
            Assert.False(File.Exists(movedOwnedPath), "The retained exact handle must delete the owned object after a pathname rename.");
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImmediateVideoHandle_BeforeAcquisitionRenameAway_FailsRollbackClosed()
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        string secondaryPath = ResolveSample("苹果双文件.MOV");
        string imageShaBefore = ComputeSha256(samplePath);
        string videoShaBefore = ComputeSha256(secondaryPath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, secondaryPath, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? movedOwnedPath = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "BeforeVideoHandleAcquisition")
                {
                    triggerCount++;
                    string stagedVideo = FindStagedFile(workspace, "stage-vid*").StagedPath;
                    movedOwnedPath = Path.Combine(workspace.RootDirectory, "owned-video-before-acquisition.mov");
                    File.Move(stagedVideo, movedOwnedPath);
                    throw new IOException("Simulated video rename before retained-handle acquisition.");
                }
                return Task.CompletedTask;
            };

            try
            {
                ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.NotNull(movedOwnedPath);
                Assert.True(File.Exists(movedOwnedPath), "Path absence cannot prove that a pre-acquisition video object is gone.");
                Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-vid*", SearchOption.AllDirectories));
            }
            finally
            {
                if (movedOwnedPath != null && File.Exists(movedOwnedPath)) File.Delete(movedOwnedPath);
            }

            Assert.Equal(imageShaBefore, ComputeSha256(samplePath));
            Assert.Equal(videoShaBefore, ComputeSha256(secondaryPath));
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImmediateVideoHandle_AfterAcquisitionRenameAway_ExactHandleRollsBack()
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        string secondaryPath = ResolveSample("苹果双文件.MOV");
        string imageShaBefore = ComputeSha256(samplePath);
        string videoShaBefore = ComputeSha256(secondaryPath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, secondaryPath, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? movedOwnedPath = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "VideoHandleAcquired")
                {
                    triggerCount++;
                    string stagedVideo = FindStagedFile(workspace, "stage-vid*").StagedPath;
                    movedOwnedPath = Path.Combine(workspace.RootDirectory, "owned-video-after-acquisition.mov");
                    File.Move(stagedVideo, movedOwnedPath);
                    throw new IOException("Simulated video rename after retained-handle acquisition.");
                }
                return Task.CompletedTask;
            };

            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Equal(1, triggerCount);
            Assert.NotNull(movedOwnedPath);
            Assert.False(File.Exists(movedOwnedPath), "The retained exact video handle must delete its renamed owned object.");
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-vid*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Equal(imageShaBefore, ComputeSha256(samplePath));
            Assert.Equal(videoShaBefore, ComputeSha256(secondaryPath));
        }
    }

    // ---------------------------------------------------------------------
    // 0b. P3 commit seam: the retained exact handle exists but imgPublished is
    //     still null when the failure fires (AfterImageIdentityVerified-
    //     BeforeRename, i.e. BEFORE RegisterPublishedRecord / PublishOwned-
    //     Handle).  A rename-away + throw at this seam must still clean A
    //     through the retained handle: the transaction must never skip handle
    //     cleanup because a DTO field is null, and must never report a false
    //     RolledBack while A lives under another pathname.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_RenameAwayAtIdentityVerifiedSeam_ExactHandleRollsBackEvenWhenNotYetPublished()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            string? movedAwayPath = null;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "AfterImageIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;
                    string stagedImage = FindStagedFile(workspace, "stage-img*").StagedPath;
                    movedAwayPath = stagedImage + ".lpb-owned-moved-away";
                    File.Move(stagedImage, movedAwayPath);
                    throw new IOException("Simulated failure after identity verification while the staged object is renamed away.");
                }
                return Task.CompletedTask;
            };

            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Equal(1, triggerCount);
            Assert.Equal("AfterImageIdentityVerifiedBeforeRename", observedStage);
            Assert.NotNull(movedAwayPath);
            Assert.False(File.Exists(movedAwayPath), "The retained exact handle must delete A even though imgPublished was not yet set.");
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 1. The strict validation namespace lease denies a source-path takeover
    //    before validation/publish.  The handle-driven commit seam remains
    //    covered by the post-publish tests below, where the published object
    //    lives outside the leased staging namespace.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommitRace_PrimaryImage_ValidationLeaseDeniesSourcePathnameTakeover()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            int beforeImageHandleAcquisitionCount = 0;
            int imageHandleAcquiredCount = 0;
            string? observedStage = null;
            WindowsFileIdentity? ownedBeforeTakeover = null;
            bool validationLeaseDenied = false;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "BeforeImageHandleAcquisition")
                {
                    beforeImageHandleAcquisitionCount++;
                }
                else if (stage == CleanerFailureStage.Staging && detail == "ImageHandleAcquired")
                {
                    imageHandleAcquiredCount++;
                }

                if (stage == CleanerFailureStage.Commit && detail == "AfterImageIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;

                    string stagedImg = FindStagedFile(workspace, "stage-img*").StagedPath;
                    // Identity of the object the Cleaner verified from its open handle.
                    ownedBeforeTakeover = WindowsFileIdentity.Capture(stagedImg);

                    // The strict validation namespace lease must deny a
                    // pathname takeover.  Do not manufacture B after a failed
                    // move: that would turn a blocked attack into misleading
                    // evidence.
                    validationLeaseDenied = !TryManagedMove(
                        stagedImg,
                        stagedImg + ".lpb-validation-attack");
                }
                return Task.CompletedTask;
            };

            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
            Assert.True(validationLeaseDenied,
                "the strict validation namespace lease allowed a primary-image source takeover");
            Assert.Equal(1, beforeImageHandleAcquisitionCount);
            Assert.Equal(1, imageHandleAcquiredCount);
            Assert.Equal(1, triggerCount);
            Assert.Equal("AfterImageIdentityVerifiedBeforeRename", observedStage);
            Assert.NotNull(ownedBeforeTakeover);
            Assert.NotNull(result.CleanedImage);
            Assert.Equal(ownedBeforeTakeover, result.CleanedImage.FileIdentity);
            Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));

            // Source untouched.
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 2. Same-content source-path takeover is also denied during the strict
    //    validation window; identical bytes do not weaken the namespace gate.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommitRace_PrimaryImage_SameContentSourceTakeover_IsDeniedByValidationLease()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            byte[]? ownedBytes = null;
            WindowsFileIdentity? ownedBeforeTakeover = null;
            bool validationLeaseDenied = false;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "AfterImageIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;

                    string stagedImg = FindStagedFile(workspace, "stage-img*").StagedPath;
                    ownedBeforeTakeover = WindowsFileIdentity.Capture(stagedImg);
                    // The commit handle is open with DELETE access (share
                    // READ|DELETE, no WRITE share); a pathname reader MUST
                    // declare FILE_SHARE_DELETE or the open fails with a
                    // sharing violation.  File.ReadAllBytes (share=Read only)
                    // is therefore unusable here.
                    using (var stagedStream = new FileStream(
                        stagedImg, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Write | FileShare.Delete))
                    {
                        ownedBytes = new byte[stagedStream.Length];
                        stagedStream.ReadExactly(ownedBytes, 0, ownedBytes.Length);
                    }

                    // A same-content B is still foreign, but this attack is
                    // not allowed to enter the validation namespace at all.
                    validationLeaseDenied = !TryManagedMove(
                        stagedImg,
                        stagedImg + ".lpb-validation-attack");
                }
                return Task.CompletedTask;
            };

            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
            Assert.True(validationLeaseDenied,
                "the strict validation namespace lease allowed a same-content source takeover");
            Assert.Equal(1, triggerCount);
            Assert.Equal("AfterImageIdentityVerifiedBeforeRename", observedStage);
            Assert.NotNull(ownedBeforeTakeover);
            Assert.NotNull(ownedBytes);
            Assert.NotNull(result.CleanedImage);
            Assert.Equal(ownedBeforeTakeover, result.CleanedImage.FileIdentity);
            Assert.Equal(ownedBytes, File.ReadAllBytes(result.CleanedImage.Path));

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 3. Foreign destination takeover: no-overwrite must fail closed
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommitRace_PrimaryImage_ForeignDestinationTakeover_FailsClosedAndLeavesAllForeign()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        string foreignDestination = Path.Combine(workspace.RootDirectory, "foreign-img-dest.jpg");
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            bool validationLeaseDenied = false;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "AfterImageIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;

                    string stagedImg = FindStagedFile(workspace, "stage-img*").StagedPath;
                    // The strict lease blocks a source takeover.  The
                    // destination remains independently attackable and must
                    // still be protected by the atomic no-overwrite publish.
                    validationLeaseDenied = !TryManagedMove(
                        stagedImg,
                        stagedImg + ".lpb-validation-attack");
                    File.WriteAllBytes(foreignDestination, ForeignMarker);
                }
                return Task.CompletedTask;
            };

            var fixedWorkspace = new FixedPublishWorkspace(workspace, foreignDestination, null);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, fixedWorkspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.True(validationLeaseDenied,
                "the strict validation namespace lease allowed a primary-image source takeover");
            Assert.Equal(1, triggerCount);
            Assert.Equal("AfterImageIdentityVerifiedBeforeRename", observedStage);

            // Foreign C at the destination survives byte-for-byte (no overwrite).
            Assert.True(File.Exists(foreignDestination));
            Assert.Equal(ForeignMarker, File.ReadAllBytes(foreignDestination));

            // No staged source takeover was admitted and no owned output was
            // published; rollback cleaned the exact owned staging object.
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*", SearchOption.AllDirectories));

            // Source untouched.
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 4. MotionVideo source-path takeover is denied by the same strict lease
    //    used for PrimaryImage.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommitRace_MotionVideo_ValidationLeaseDeniesSourcePathnameTakeover()
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        string secondaryPath = ResolveSample("苹果双文件.MOV");
        string shaBefore = ComputeSha256(samplePath);
        string shaVideoBefore = ComputeSha256(secondaryPath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, secondaryPath, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            int beforeVideoHandleAcquisitionCount = 0;
            int videoHandleAcquiredCount = 0;
            string? observedStage = null;
            WindowsFileIdentity? ownedBeforeTakeover = null;
            bool validationLeaseDenied = false;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "BeforeVideoHandleAcquisition")
                {
                    beforeVideoHandleAcquisitionCount++;
                }
                else if (stage == CleanerFailureStage.Staging && detail == "VideoHandleAcquired")
                {
                    videoHandleAcquiredCount++;
                }

                if (stage == CleanerFailureStage.Commit && detail == "AfterVideoIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;

                    string stagedVid = FindStagedFile(workspace, "stage-vid*").StagedPath;
                    ownedBeforeTakeover = WindowsFileIdentity.Capture(stagedVid);

                    validationLeaseDenied = !TryManagedMove(
                        stagedVid,
                        stagedVid + ".lpb-validation-attack");
                }
                return Task.CompletedTask;
            };

            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
            Assert.True(validationLeaseDenied,
                "the strict validation namespace lease allowed a motion-video source takeover");
            Assert.Equal(1, triggerCount);
            Assert.Equal(1, beforeVideoHandleAcquisitionCount);
            Assert.Equal(1, videoHandleAcquiredCount);
            Assert.Equal("AfterVideoIdentityVerifiedBeforeRename", observedStage);
            Assert.NotNull(ownedBeforeTakeover);

            Assert.NotNull(result.CleanedImage);
            Assert.NotNull(result.CleanedVideo);
            Assert.Equal(ownedBeforeTakeover, result.CleanedVideo.FileIdentity);
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
            Assert.Equal(shaVideoBefore, ComputeSha256(secondaryPath));
        }
    }

    // ---------------------------------------------------------------------
    // 5. Partial commit: image publishes, video destination is taken over
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommitRace_PartialPublish_ImageSucceedsVideoForeignDestination_RollsBackOwnedArtifacts()
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        string secondaryPath = ResolveSample("苹果双文件.MOV");
        string shaBefore = ComputeSha256(samplePath);
        string shaVideoBefore = ComputeSha256(secondaryPath);

        using var workspace = new TestFixtureWorkspace();
        string foreignVideoDestination = Path.Combine(workspace.RootDirectory, "foreign-vid-dest.mov");
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, secondaryPath, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            bool validationLeaseDenied = false;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "AfterVideoIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;

                    string stagedVid = FindStagedFile(workspace, "stage-vid*").StagedPath;
                    // The strict lease blocks a source takeover.  The video
                    // destination remains independently attackable after the
                    // image publish and must be protected by no-overwrite.
                    validationLeaseDenied = !TryManagedMove(
                        stagedVid,
                        stagedVid + ".lpb-validation-attack");
                    File.WriteAllBytes(foreignVideoDestination, ForeignMarker);
                }
                return Task.CompletedTask;
            };

            var fixedWorkspace = new FixedPublishWorkspace(workspace, null, foreignVideoDestination);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, fixedWorkspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.True(validationLeaseDenied,
                "the strict validation namespace lease allowed a motion-video source takeover");
            Assert.Equal(1, triggerCount);
            Assert.Equal("AfterVideoIdentityVerifiedBeforeRename", observedStage);

            // Foreign C at the video destination survives byte-for-byte.
            Assert.True(File.Exists(foreignVideoDestination));
            Assert.Equal(ForeignMarker, File.ReadAllBytes(foreignVideoDestination));

            // Foreign C at the video destination survives byte-for-byte.
            Assert.True(File.Exists(foreignVideoDestination));
            Assert.Equal(ForeignMarker, File.ReadAllBytes(foreignVideoDestination));

            // The image publication was rolled back exactly: no owned clean-img
            // output remains, and no owned clean-vid output was ever created
            // (the only file at the video destination is foreign C).
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-vid*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));

            // Sources untouched.
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
            Assert.Equal(shaVideoBefore, ComputeSha256(secondaryPath));
        }
    }

    // ---------------------------------------------------------------------
    // 6. Cancellation between verify and rename fails closed
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_CancellationBetweenVerifyAndRename_FailsClosedAndCleansOwnedObject()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            using var cts = new CancellationTokenSource();
            int triggerCount = 0;
            string? observedStage = null;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "AfterImageIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                }
                return Task.CompletedTask;
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace, cts.Token);
            });

            Assert.Equal(1, triggerCount);
            Assert.Equal("AfterImageIdentityVerifiedBeforeRename", observedStage);

            // Cancellation between verify and rename fails closed: no orphaned
            // staging directories, no published clean outputs.
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 7. Post-rename failure: the journal pre-registered the published record
    //    BEFORE the rename, so rollback exact-deletes the owned object at its
    //    real (published) location instead of leaking a transaction-owned
    //    clean-img output.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_PostRenameFailure_JournalFallbackExactDeletesPublishedObject()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;

            // The image rename has ALREADY succeeded (A is at clean-img) when
            // this seam fires.  Throw after publication: rollback must find the
            // owned object through the journal's published record — the
            // transaction-owned output must never leak.
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
                {
                    triggerCount++;
                    observedStage = detail;
                    throw new IOException("Simulated post-rename failure.");
                }
                return Task.CompletedTask;
            };

            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Equal(1, triggerCount);
            Assert.Equal("ImagePublished", observedStage);

            // The published object was exact-deleted through the journal's
            // published record (no foreign object was involved).
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "*lpb-race-side*", SearchOption.AllDirectories));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }



    // ---------------------------------------------------------------------
    // 8. Cancellation AFTER the rename: the same journal fallback cleans the
    //    published object; cancellation never leaves a transaction-owned
    //    clean-img behind.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_PostRenameCancellation_JournalFallbackExactDeletesPublishedObject()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            using var cts = new CancellationTokenSource();
            int triggerCount = 0;
            string? observedStage = null;

            // Cancel AFTER the image rename succeeded (A is at clean-img).
            // The journal pre-registered the published record BEFORE the
            // rename, so rollback deletes A at its real location.
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
                {
                    triggerCount++;
                    observedStage = detail;
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                }
                return Task.CompletedTask;
            };

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace, cts.Token);
            });

            Assert.Equal(1, triggerCount);
            Assert.Equal("ImagePublished", observedStage);

            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "*lpb-race-side*", SearchOption.AllDirectories));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 9. Rollback exact-delete failure: ERROR_ACCESS_DENIED (READONLY object
    //    made undeletable by a foreign actor) must surface as RollbackFailed —
    //    never a silent "already gone" like a genuine NOT_FOUND.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_RollbackExactDeleteAccessDenied_SurfacesAsRollbackFailed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            string? stagedPath = null;

            // A foreign actor makes the transaction-owned staged object
            // UNDELETABLE (READONLY) at the seam, then fails the transaction
            // BEFORE the rename.  Rollback's exact-delete then opens the
            // object (DELETE-open succeeds on READONLY files) but its
            // FileDispositionInfo fails with ERROR_ACCESS_DENIED — which is
            // NOT "already gone".  The transaction must surface RollbackFailed
            // and leave the owned object in place instead of falsely reporting
            // RolledBack.
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "AfterImageIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;
                    stagedPath = FindStagedFile(workspace, "stage-img*").StagedPath;
                    File.SetAttributes(stagedPath, FileAttributes.ReadOnly);
                    throw new IOException("Simulated pre-rename failure while the staged object is made undeletable.");
                }
                return Task.CompletedTask;
            };

            try
            {
                var result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.Equal("AfterImageIdentityVerifiedBeforeRename", observedStage);

                // Fail closed: the rollback could not DELETE the staged object
                // (ACCESS_DENIED, not NOT_FOUND), so the transaction reports
                // RollbackFailed and the transaction-owned object is left
                // where it was — never deleted through an unverified path.
                Assert.NotNull(stagedPath);
                Assert.True(File.Exists(stagedPath));
            }
            finally
            {
                // Clean up the read-only leftover so MediaWorkspace can
                // dispose its scratch directory.
                if (stagedPath != null && File.Exists(stagedPath))
                {
                    File.SetAttributes(stagedPath, FileAttributes.Normal);
                    File.Delete(stagedPath);
                }
            }

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 10. A retained handle can prove that a foreign actor unlinked the exact
    //     owned object: LinkCount == 0 is valid cleanup evidence.  This is
    //     deliberately different from a pathname-only NOT_FOUND, which P3
    //     treats as CleanupUnproven and therefore RollbackFailed.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_RollbackRetainedHandleZeroLink_ProvesObjectGone()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;

            // The image rename has already succeeded and the journal still
            // owns its exact handle. A foreign actor unlinks A before rollback
            // runs; DeleteOwnedObject cannot disposition an unlinked object,
            // but LinkCount == 0 from that exact handle proves A is gone.
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
                {
                    triggerCount++;
                    observedStage = detail;
                    string cleanImg = Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
                    File.Delete(cleanImg);
                    throw new IOException("Simulated post-rename failure.");
                }
                return Task.CompletedTask;
            };

            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Equal(1, triggerCount);
            Assert.Equal("ImagePublished", observedStage);

            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 11. Post-image-publish rename-away: while the bundle transaction is
    //     still active the published object's exact handle is retained, so a
    //     foreign actor renaming A away from clean-img (not deleting it)
    //     cannot make rollback report a false RolledBack — A is deleted
    //     through the handle no matter what pathname it now occupies.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_PostImagePublish_RenameAwayThenFailure_ExactHandleRollbackCleansOwnedObject()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            string? movedAwayPath = null;

            // At ImagePublished the image rename has already succeeded and the
            // commit handle to A is STILL open (the bundle transaction has not
            // committed).  A foreign actor renames A away from clean-img — not
            // a delete: A still exists under a different pathname.  The
            // subsequent failure must still clean A through the retained
            // handle; rollback must NOT report success while A survives.
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
                {
                    triggerCount++;
                    observedStage = detail;
                    string cleanImg = Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
                    movedAwayPath = cleanImg + ".lpb-owned-moved-away";
                    File.Move(cleanImg, movedAwayPath);
                    throw new IOException("Simulated post-image-publish failure.");
                }
                return Task.CompletedTask;
            };

            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, workspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Equal(1, triggerCount);
            Assert.Equal("ImagePublished", observedStage);

            // The transaction-owned object was deleted through its retained
            // exact handle even though it had been renamed away: no clean-img
            // output and no moved-away owned artifact survive.
            Assert.NotNull(movedAwayPath);
            Assert.False(File.Exists(movedAwayPath));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "*lpb-owned-moved-away*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // 12. Multi-artifact: image published and renamed away, then the video
    //     publish fails -> the image is rolled back through its retained
    //     exact handle; no owned artifact leaks and the foreign video
    //     destination survives byte-for-byte.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_ImagePublishedRenamedAway_VideoPublishFails_ImageExactHandleRollback()
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        string secondaryPath = ResolveSample("苹果双文件.MOV");
        string shaBefore = ComputeSha256(samplePath);
        string shaVideoBefore = ComputeSha256(secondaryPath);

        using var workspace = new TestFixtureWorkspace();
        string foreignVideoDestination = Path.Combine(workspace.RootDirectory, "foreign-vid-dest.mov");
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, secondaryPath, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            string? movedAwayPath = null;

            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
                {
                    triggerCount++;
                    // Image A is already published; rename it away BEFORE the
                    // video publish fails.
                    string cleanImg = Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
                    movedAwayPath = cleanImg + ".lpb-owned-moved-away";
                    File.Move(cleanImg, movedAwayPath);
                }
                else if (stage == CleanerFailureStage.Commit && detail == "AfterVideoIdentityVerifiedBeforeRename")
                {
                    triggerCount++;
                    observedStage = detail;
                    // Occupy the video destination so the video publish fails.
                    File.WriteAllBytes(foreignVideoDestination, ForeignMarker);
                }
                return Task.CompletedTask;
            };

            var fixedWorkspace = new FixedPublishWorkspace(workspace, null, foreignVideoDestination);
            var result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle,
                CleanupPlan = cleanupPlan
            }, fixedWorkspace);

            Assert.False(result.Success);
            Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Equal(2, triggerCount);
            Assert.Equal("AfterVideoIdentityVerifiedBeforeRename", observedStage);

            // The published image was deleted through its retained handle even
            // though it had been renamed away mid-transaction.
            Assert.NotNull(movedAwayPath);
            Assert.False(File.Exists(movedAwayPath));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "*lpb-owned-moved-away*", SearchOption.AllDirectories));

            // The foreign video destination survives byte-for-byte; no owned
            // clean-vid output was ever created.
            Assert.True(File.Exists(foreignVideoDestination));
            Assert.Equal(ForeignMarker, File.ReadAllBytes(foreignVideoDestination));
            Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-vid*", SearchOption.AllDirectories));

            Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
            Assert.Equal(shaBefore, ComputeSha256(samplePath));
            Assert.Equal(shaVideoBefore, ComputeSha256(secondaryPath));
        }
    }

    // ---------------------------------------------------------------------
    // 13. Post-image-publish rename-away where the retained exact-handle
    //     cleanup FAILS: the destination pathname is gone (NOT_FOUND) and the
    //     staging record was already dropped, so the pathname fallback sees
    //     NOTHING to delete — yet the pre-rollback failure recorded by
    //     AddRollbackFailure must survive Rollback()'s exception-list reset
    //     and force RollbackFailed.  A false RolledBack would leave the
    //     transaction-owned object alive under the side pathname.
    // ---------------------------------------------------------------------
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ManagedCommit_PostImagePublish_RenameAway_RetainedHandleDeleteFails_ForcesRollbackFailed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? observedStage = null;
            string? movedAwayPath = null;

            // A is published (clean-img) and its exact handle is RETAINED while
            // the bundle transaction is still active.  The foreign actor renames
            // A away — so the destination pathname resolves to nothing and the
            // staging record was already dropped — AND makes A UNDELETABLE
            // (READONLY), so the retained-handle exact cleanup provably fails
            // (FileDispositionInfo -> ERROR_ACCESS_DENIED, file retained).
            // The pre-rollback failure evidence must survive Rollback()'s
            // internal exception reset: rollback must report RollbackFailed,
            // never a false RolledBack, because A is still alive.
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
                {
                    triggerCount++;
                    observedStage = detail;
                    string cleanImg = Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
                    movedAwayPath = cleanImg + ".lpb-owned-moved-away";
                    File.Move(cleanImg, movedAwayPath);
                    File.SetAttributes(movedAwayPath, FileAttributes.ReadOnly);
                    throw new IOException("Simulated post-image-publish failure with the owned object renamed away and made undeletable.");
                }
                return Task.CompletedTask;
            };

            try
            {
                var result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.Equal("ImagePublished", observedStage);

                // The pre-rollback failure evidence survived Rollback()'s
                // exception-list reset: the reported rollback failure explicitly
                // names the retained-handle cleanup — the ONLY reason this
                // rollback is (truthfully) failed, because the pathname fallback
                // itself saw nothing to delete at clean-img.
                Assert.NotNull(result.ErrorMessage);
                Assert.Contains("through its retained handle", result.ErrorMessage);

                // The transaction-owned object is still alive under the side
                // pathname (the exact-handle cleanup could not delete it), which
                // is exactly why RollbackFailed — not RolledBack — is the
                // truthful verdict.
                Assert.NotNull(movedAwayPath);
                Assert.True(File.Exists(movedAwayPath));
                Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*.jpg", SearchOption.AllDirectories));
            }
            finally
            {
                // Restore and remove the owned leftover so MediaWorkspace can
                // dispose its scratch directory.
                if (movedAwayPath != null && File.Exists(movedAwayPath))
                {
                    File.SetAttributes(movedAwayPath, FileAttributes.Normal);
                    File.Delete(movedAwayPath);
                }
            }

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    // ---------------------------------------------------------------------
    // P3 object-lifetime final-closeout adversarial proofs (probe-driven):
    //
    //  * Hard-link alias:  while the retained staged-file handle is open,
    //    CreateHardLinkW CAN succeed (probe H1).  A disposition success then
    //    only removes one name — the object survives under the alias (probe
    //    H4/E1/F4) — so "FileDispositionInfo == TRUE" is NOT object-gone
    //    proof.  Rollback must verify the exact FileId by
    //    FILE_OPEN_BY_FILE_ID after the final lease closes; if the object is
    //    still resolvable, cleanup is unproven and the transaction must
    //    report RollbackFailed (never a false RolledBack).
    //
    //  * Staging-directory rename-away:  the directory is a transaction-owned
    //    object.  While the staged FILE handles are open, even a raw
    //    MoveFileW of the whole directory fails with ACCESS_DENIED (probe
    //    D11/D12) — the lease is real.  The only observable takeover window
    //    is BEFORE the file handles are acquired (probe D2: empty/unreferenced
    //    directory renames fine).  In that window rollback holds no exact
    //    authority: PathMissing is NOT DirectoryGone and must fail closed,
    //    and a foreign directory occupying the old pathname is never deleted.
    // ---------------------------------------------------------------------

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ObjectLifetime_HardLinkAliasCreatedWhileHandleOpen_DispositionNotGoneProof_RollbackFailed()
    {
        // A hard link created while the P3 retained handle is open keeps the
        // exact filesystem object alive under a foreign name after the staged
        // name is dispositioned.  Only the kernel-backed by-FileId check can
        // detect this; rollback must fail closed and never delete the alias.
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? aliasPath = null;
            string? cleanImgPath = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                // The staging-directory lease (no FILE_SHARE_WRITE) denies hard
                // links to staged files (probe H4b: err=32), so the observable
                // alias window is AFTER the object is published to the final
                // destination.  The retained publish handle is still open and
                // the bundle transaction is still active, so an alias created
                // here is exactly the mid-transaction alias the by-FileId proof
                // must detect.
                if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
                {
                    triggerCount++;
                    cleanImgPath = Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
                    aliasPath = Path.Combine(workspace.RootDirectory, "owned-object-hardlink-alias.jpg");
                    if (!NativeIo.CreateHardLinkW(aliasPath, cleanImgPath, IntPtr.Zero))
                    {
                        throw new IOException($"CreateHardLinkW failed with Win32 error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}.");
                    }
                    throw new IOException("Simulated failure after a foreign hard-link alias was created on the owned object.");
                }
                return Task.CompletedTask;
            };

            try
            {
                ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                // Disposition was not attempted (the alias raised LinkCount), and
                // the by-FileId re-check proves the exact object is still alive
                // under the foreign alias: cleanup is unproven => RollbackFailed.
                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerFailureStage.Rollback, result.FailureStage);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.Contains("hard-link alias", result.ErrorMessage);
                Assert.NotNull(aliasPath);
                Assert.True(File.Exists(aliasPath), "foreign hard-link alias must never be deleted");
                // The owned object is STILL ALIVE under clean-img (and its
                // alias): the by-FileId proof detects the alias and rollback
                // truthfully reports RollbackFailed — never a false RolledBack.
                Assert.NotNull(cleanImgPath);
                Assert.True(File.Exists(cleanImgPath), "the owned object must still be alive under clean-img");
            }
            finally
            {
                if (aliasPath != null && File.Exists(aliasPath))
                {
                    File.SetAttributes(aliasPath, FileAttributes.Normal);
                    File.Delete(aliasPath);
                }
            }

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ObjectLifetime_StagingDirectoryRenamedAwayBeforeFileHandles_FailsClosedNoFalseRolledBack()
    {
        // The ONLY window in which an external actor can move the staging
        // directory is before the staged-file handles are acquired (probe
        // D11/D12: open file handles deny the directory rename).  In that
        // window the transaction holds no exact authority over the files or
        // the directory: PathMissing is NOT ObjectGone and must fail closed.
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? movedDir = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "BeforeImageHandleAcquisition")
                {
                    triggerCount++;
                    string stagingDir = FindStagedFile(workspace, "stage-img*").StagingDir;
                    movedDir = stagingDir + ".owned-moved-away";
                    if (!NativeIo.MoveFileW(stagingDir, movedDir))
                    {
                        throw new IOException($"MoveFileW(staging dir) failed with Win32 error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}.");
                    }
                    throw new IOException("Simulated failure after the staging directory was renamed away.");
                }
                return Task.CompletedTask;
            };

            try
            {
                ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.NotNull(movedDir);
                Assert.True(Directory.Exists(movedDir), "the moved owned directory (with the staged object) must still exist");
                Assert.True(Directory.EnumerateFiles(movedDir).Any(), "the staged owned object must still exist under the moved directory");
                Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            }
            finally
            {
                if (movedDir != null && Directory.Exists(movedDir))
                {
                    Directory.Delete(movedDir, recursive: true);
                }
            }

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ObjectLifetime_StagingDirectoryRenamedAway_ForeignEmptyDirectoryOccupiesOldPath_ForeignNeverDeleted()
    {
        // Same pre-acquisition takeover window, but a FOREIGN empty directory
        // now occupies the original staging pathname.  Rollback must never
        // delete the foreign directory (identity mismatch / no exact
        // authority) and must report RollbackFailed — never RolledBack while
        // the owned object lives under the moved directory.
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(samplePath, null, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? movedDir = null;
            string? foreignDir = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                if (stage == CleanerFailureStage.Staging && detail == "BeforeImageHandleAcquisition")
                {
                    triggerCount++;
                    string stagingDir = FindStagedFile(workspace, "stage-img*").StagingDir;
                    movedDir = stagingDir + ".owned-moved-away";
                    if (!NativeIo.MoveFileW(stagingDir, movedDir))
                    {
                        throw new IOException($"MoveFileW(staging dir) failed with Win32 error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}.");
                    }
                    Directory.CreateDirectory(stagingDir);
                    foreignDir = stagingDir;
                    throw new IOException("Simulated failure after a foreign empty directory took over the staging pathname.");
                }
                return Task.CompletedTask;
            };

            try
            {
                ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.NotNull(foreignDir);
                Assert.NotNull(movedDir);
                Assert.True(Directory.Exists(foreignDir), "foreign empty directory must survive rollback");
                Assert.Empty(Directory.EnumerateFileSystemEntries(foreignDir));
                Assert.True(Directory.Exists(movedDir), "the moved owned directory must still exist");
                Assert.True(Directory.EnumerateFiles(movedDir).Any(), "the staged owned object must still exist under the moved directory");
                Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
            }
            finally
            {
                if (movedDir != null && Directory.Exists(movedDir))
                {
                    Directory.Delete(movedDir, recursive: true);
                }
                if (foreignDir != null && Directory.Exists(foreignDir))
                {
                    Directory.Delete(foreignDir, recursive: true);
                }
            }

            Assert.Equal(shaBefore, ComputeSha256(samplePath));
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ObjectLifetime_MotionVideoHardLinkAliasWhileHandleOpen_ImageAndVideoRolledBack_VideoAliasSurvives()
    {
        // Dual-file bundle (image + motion video).  After the image has been
        // published, an external hard-link alias is created on the STAGED
        // VIDEO object while its retained handle is open.  The video publish
        // then fails.  Rollback must exact-delete BOTH owned objects (the
        // published image through its handle, the staged video through its
        // handle) — but the video disposition only removes the staged name;
        // the object survives under the foreign alias, so the by-FileId
        // re-check proves it alive and the transaction must report
        // RollbackFailed (never a false RolledBack while the owned video
        // object still exists).
        string imgPath = ResolveSample("苹果双文件.HEIC");
        string movPath = ResolveSample("苹果双文件.MOV");
        string shaBefore = ComputeSha256(imgPath);

        using var workspace = new TestFixtureWorkspace();
        var cleaner = new SourceProtocolCleaner();
        var (bundle, nativeContext, cleanupPlan) = await PrepareAsync(imgPath, movPath, workspace);
        using (nativeContext)
        using (cleanupPlan)
        {
            int triggerCount = 0;
            string? videoAliasPath = null;
            string? cleanVidPath = null;
            cleaner.FaultInjectionHook = (stage, detail) =>
            {
                // The staging-directory lease denies hard links to staged files
                // (probe H4b: err=32), so the observable alias window is AFTER
                // the video is published.  The retained publish handle is still
                // open and the bundle transaction is still active.
                if (stage == CleanerFailureStage.Commit && detail == "VideoPublished")
                {
                    triggerCount++;
                    cleanVidPath = Assert.Single(Directory.GetFiles(workspace.RootDirectory, "clean-vid*", SearchOption.AllDirectories));
                    videoAliasPath = Path.Combine(workspace.RootDirectory, "owned-video-hardlink-alias.mov");
                    if (!NativeIo.CreateHardLinkW(videoAliasPath, cleanVidPath, IntPtr.Zero))
                    {
                        throw new IOException($"CreateHardLinkW failed with Win32 error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}.");
                    }
                    throw new IOException("Simulated failure after a foreign hard-link alias was created on the owned video.");
                }
                return Task.CompletedTask;
            };

            try
            {
                ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
                {
                    ExtractedBundle = bundle,
                    CleanupPlan = cleanupPlan
                }, workspace);

                Assert.False(result.Success);
                Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
                Assert.Equal(1, triggerCount);
                Assert.Contains("hard-link alias", result.ErrorMessage);
                Assert.NotNull(videoAliasPath);
                Assert.True(File.Exists(videoAliasPath), "foreign hard-link alias on the video object must never be deleted");
                // The image publish was rolled back exactly: no clean image output remains.
                Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "clean-img*", SearchOption.AllDirectories));
                // The owned VIDEO object is STILL ALIVE under clean-vid (and its
                // alias): the by-FileId proof detects the alias and rollback
                // truthfully reports RollbackFailed — never a false RolledBack.
                Assert.NotNull(cleanVidPath);
                Assert.True(File.Exists(cleanVidPath), "the owned video object must still be alive under clean-vid");
            }
            finally
            {
                if (videoAliasPath != null && File.Exists(videoAliasPath))
                {
                    File.SetAttributes(videoAliasPath, FileAttributes.Normal);
                    File.Delete(videoAliasPath);
                }
            }

            Assert.Equal(shaBefore, ComputeSha256(imgPath));
        }
    }

    // ---------------------------------------------------------------------
    // B5-C: staging-directory ownership is captured from the ATOMIC creating
    // handle (CreateOwnedDirectory = NtCreateFile FILE_CREATE +
    // FILE_DIRECTORY_FILE in one kernel transition).  A directory that
    // ALREADY exists at the staging pathname is never claimed — the create
    // fails closed with STATUS_OBJECT_NAME_COLLISION — so the old
    // create-then-reopen(pathname) TOCTOU can never turn a foreign directory
    // into "this transaction's" staging directory and later delete it.
    // ---------------------------------------------------------------------
    [Fact]
    public void ObjectLifetime_CreateOwnedDirectory_PreExistingForeignDirectory_FailsClosed()
    {
        using var workspace = new TestFixtureWorkspace();
        string dir = Path.Combine(workspace.RootDirectory, "staging_preexisting_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CleanerException ex = Assert.Throws<CleanerException>(
                () => WindowsOwnedFilePublisher.CreateOwnedDirectory(dir));
            Assert.Equal(CleanerFailureCategory.OutputCreateFailed, ex.Category);
            Assert.Contains("already exists", ex.Message);
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    private static bool TryManagedMove(string source, string destination)
    {
        if (!File.Exists(source))
        {
            throw new FileNotFoundException(
                $"The deterministic namespace attack source disappeared before the move attempt: '{source}'.",
                source);
        }

        try
        {
            File.Move(source, destination);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static class NativeIo
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        public static extern bool MoveFileW(string existingFileName, string newFileName);
    }
}

// ==================== Merged from CleanerRealFilesystemTransactionTests.cs ====================

public sealed class CleanerRealFilesystemTransactionTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private sealed class LockedDestinationWorkspace : IMediaWorkspace
    {
        private readonly IMediaWorkspace _inner;
        private readonly string _lockedFilePath;

        public LockedDestinationWorkspace(IMediaWorkspace inner, string lockedFilePath)
        {
            _inner = inner;
            _lockedFilePath = lockedFilePath;
        }

        public string RootDirectory => _inner.RootDirectory;

        public string AllocateFilePath(string prefix, string extension)
        {
            if (prefix == "clean-img")
            {
                return _lockedFilePath;
            }
            return _inner.AllocateFilePath(prefix, extension);
        }

        public Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
            => _inner.ComputeFileSha256Async(filePath, cancellationToken);

        public Task AssertSourceUnmodifiedAsync(string sourcePath, string expectedSha256, CancellationToken cancellationToken = default)
            => _inner.AssertSourceUnmodifiedAsync(sourcePath, expectedSha256, cancellationToken);

        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_RealFileSystem_DestinationLockedWithNoShare_FailsClosedAndRollsBack()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        // Pre-create and lock destination file with exclusive FileShare.None
        string lockedPath = Path.Combine(workspace.RootDirectory, "locked-destination.jpg");
        using var lockStream = new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        lockStream.WriteByte(0x42);
        lockStream.Flush();

        var lockedWorkspace = new LockedDestinationWorkspace(workspace, lockedPath);

        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
        CleanupPlan = cleanupPlan
        }, lockedWorkspace);

        Assert.False(cleanResult.Success);
        Assert.Equal(CleanerFailureCategory.PublishFailed, cleanResult.FailureCategory);
        Assert.Equal(CleanerFailureStage.Commit, cleanResult.FailureStage);
        Assert.Equal(CleanerTransactionState.RolledBack, cleanResult.TransactionState);

        // Verify original source immutability
        Assert.Equal(shaBefore, ComputeSha256(samplePath));

        // Verify rollback cleaned up staging directories
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(stagingDirs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_RealFileSystem_PreExecutionCancellation_RollsBackCleanly()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        using var cts = new CancellationTokenSource();
        // Cancel token immediately before clean to trigger real OS cancellation in async path
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = extracted,
            CleanupPlan = cleanupPlan
            }, workspace, cts.Token);
        });

        // Verify original source immutability
        Assert.Equal(shaBefore, ComputeSha256(samplePath));

        // Verify no orphan staging directories
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(stagingDirs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_RealFileSystem_InFlightCancellationDuringStaging_RollsBackCleanly()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        using var cts = new CancellationTokenSource();
        // Trigger real cancellation in-flight when staging starts
        cleaner.OnStagingStarted += () => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = extracted,
            CleanupPlan = cleanupPlan
            }, workspace, cts.Token);
        });

        // Verify original source immutability
        Assert.Equal(shaBefore, ComputeSha256(samplePath));

        // Verify no orphan staging directories
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(stagingDirs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_RealFileSystem_MidFlightUnprovenPartialWrite_CancellationLeavesItUntouchedFailClosed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        using var cts = new CancellationTokenSource();
        string? partiallyWrittenStagedPath = null;

        // A fake invoker that has NO Native ownership registry proof: it writes
        // a partial staging file and cancels mid-stream.  Because ownership of
        // that file can never be established (no creating-handle registry
        // record), the transaction must NOT claim it, rollback must NOT delete
        // it, and the cleanup gap must be reported honestly (fail closed).
        var cleaner = new SourceProtocolCleaner(
            inspector,
            async (factsArg, actions, targets, inImg, inVid, outImg, outVid, ct) =>
            {
                // 1. Cleaner starts actual writing of staging output
                partiallyWrittenStagedPath = outImg;
                byte[] partialData = new byte[4096];
                Array.Fill(partialData, (byte)0xAA);
                await File.WriteAllBytesAsync(outImg!, partialData, ct);

                // 2. Confirm partial data has actually been written to disk in staging
                Assert.True(File.Exists(outImg));
                Assert.True(new FileInfo(outImg!).Length > 0);

                // 3. Trigger cancellation mid-stream during staging write
                cts.Cancel();
                ct.ThrowIfCancellationRequested();

                return Array.Empty<RemovedProtocolFact>();
            });

        var cleanException = await Assert.ThrowsAnyAsync<CleanerException>(async () =>
        {
            await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = extracted,
                CleanupPlan = cleanupPlan
            }, workspace, cts.Token);
        });

        // 4. Check results:
        // - source original file unchanged
        Assert.Equal(shaBefore, ComputeSha256(samplePath));

        // - the unproven partial staged file is PRESERVED: the transaction
        //   never claimed an object it cannot prove it created
        Assert.NotNull(partiallyWrittenStagedPath);
        Assert.True(File.Exists(partiallyWrittenStagedPath));

        // - the staging temp directory is PRESERVED (still holds the unproven file)
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.NotEmpty(stagingDirs);

        // - the cleanup gap is reported honestly instead of a silent success
        Assert.Equal(CleanerFailureCategory.RollbackFailed, cleanException.Category);
        Assert.Equal(CleanerFailureStage.Rollback, cleanException.Stage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_RealFileSystem_MidFlightNativeStagingCancellation_LeavesNoArtifactsAndCleansStaging()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        using var cts = new CancellationTokenSource();
        string? observedStagedFile = null;

        cleaner.FaultInjectionHook = (stage, location) =>
        {
            if (stage == CleanerFailureStage.Staging && location == "ImageStaged")
            {
                // 1. Native cleaner has written the staged image file
                var stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
                Assert.Single(stagingDirs);
                var stagedFiles = Directory.GetFiles(stagingDirs[0]);
                Assert.NotEmpty(stagedFiles);
                observedStagedFile = stagedFiles[0];

                // 2. Confirm data actually written to disk in staging
                Assert.True(File.Exists(observedStagedFile));
                Assert.True(new FileInfo(observedStagedFile).Length > 0);

                // 3. Trigger cancellation mid-flight
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = extracted,
            CleanupPlan = cleanupPlan
            }, workspace, cts.Token);
        });

        // 4. Check results:
        // - source original file unchanged
        Assert.Equal(shaBefore, ComputeSha256(samplePath));

        // - destination and staging have no lingering artifacts
        Assert.NotNull(observedStagedFile);
        Assert.False(File.Exists(observedStagedFile));

        // - staging temp directory cleaned up
        string[] lingeringStagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(lingeringStagingDirs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_RealFileSystem_ReadOnlyExistingDestinationFile_FailsClosedAndRollsBack()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);
        // Create a subfolder with ReadOnly attribute and allocate destination inside it
        string readOnlySubdir = Path.Combine(workspace.RootDirectory, "readonly_dest");
        Directory.CreateDirectory(readOnlySubdir);
        
        string nonWritableDest = Path.Combine(readOnlySubdir, "clean-img.jpg");
        // Create destination file with ReadOnly attribute
        await File.WriteAllBytesAsync(nonWritableDest, [0x01, 0x02]);
        File.SetAttributes(nonWritableDest, FileAttributes.ReadOnly);

        try
        {
            var lockedWorkspace = new LockedDestinationWorkspace(workspace, nonWritableDest);

            var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = extracted,
            CleanupPlan = cleanupPlan
            }, lockedWorkspace);

            Assert.False(cleanResult.Success);
            Assert.Equal(CleanerFailureCategory.PublishFailed, cleanResult.FailureCategory);
            Assert.Equal(CleanerFailureStage.Commit, cleanResult.FailureStage);
            Assert.Equal(CleanerTransactionState.RolledBack, cleanResult.TransactionState);

            // Verify original source immutability
            Assert.Equal(shaBefore, ComputeSha256(samplePath));

            // Verify rollback cleaned up staging directories
            string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
            Assert.Empty(stagingDirs);
        }
        finally
        {
            // Restore attributes for cleanup
            File.SetAttributes(nonWritableDest, FileAttributes.Normal);
        }
    }
}

// ==================== Merged from CleanerTransactionTests.cs ====================

public sealed class CleanerTransactionTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private sealed class DelegateInspector(Func<string, string?, Task<SourceMediaFacts>> handler) : ISourceInspector
    {
        public Task<SourceMediaFacts> InspectAsync(
            string primaryPath,
            string? secondaryPath = null,
            CancellationToken cancellationToken = default)
        {
            return handler(primaryPath, secondaryPath);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_DeterministicCancellation_MidStaging_RollsBackCleanlyAndThrows()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        using var cts = new CancellationTokenSource();

        // Inject deterministic cancellation right after image staged
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "ImageStaged")
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = extracted,
            CleanupPlan = cleanupPlan
            }, workspace, cts.Token);
        });

        // Verify source immutability
        Assert.Equal(shaBefore, ComputeSha256(samplePath));

        // Verify no orphaned staging or published clean outputs exist
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(stagingDirs);
        string[] publishedImgs = Directory.GetFiles(workspace.RootDirectory, "clean-img*");
        Assert.Empty(publishedImgs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_DeterministicCancellation_BeforeCommit_RollsBackCleanlyAndThrows()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        using var cts = new CancellationTokenSource();

        // Inject deterministic cancellation in commit stage right before publishing
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Commit && detail == "BeforePublish")
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = extracted,
            CleanupPlan = cleanupPlan
            }, workspace, cts.Token);
        });

        // Verify source immutability
        Assert.Equal(shaBefore, ComputeSha256(samplePath));

        // Verify no orphaned staging or published clean outputs exist
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(stagingDirs);
        string[] publishedImgs = Directory.GetFiles(workspace.RootDirectory, "clean-img*");
        Assert.Empty(publishedImgs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_PartialPublishFailure_ImageSucceedsVideoFails_RollsBackAndLeavesZeroPartialArtifacts()
    {
        string imgPath = ResolveSample("苹果双文件.HEIC");
        string movPath = ResolveSample("苹果双文件.MOV");
        string imgShaBefore = ComputeSha256(imgPath);
        string movShaBefore = ComputeSha256(movPath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        // Inject simulated failure right after image is published, before video is moved
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Commit && detail == "ImagePublished")
            {
                throw new IOException("Simulated disk full or hardware fault during video publish.");
            }
            return Task.CompletedTask;
        };

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
        CleanupPlan = cleanupPlan
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.PublishFailed, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Commit, result.FailureStage);
        Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
        Assert.Null(result.CleanedImage);
        Assert.Null(result.CleanedVideo);

        // Sources must remain untouched
        Assert.Equal(imgShaBefore, ComputeSha256(imgPath));
        Assert.Equal(movShaBefore, ComputeSha256(movPath));

        // Zero partial output guarantee: Clean image published must have been rolled back and deleted!
        string[] cleanImgs = Directory.GetFiles(workspace.RootDirectory, "clean-img*");
        Assert.Empty(cleanImgs);
        string[] cleanVids = Directory.GetFiles(workspace.RootDirectory, "clean-vid*");
        Assert.Empty(cleanVids);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_RollbackFailure_ExplicitlySurfacedAsRollbackFailed()
    {
        string samplePath = ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts = await inspector.InspectAsync(samplePath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, samplePath, null, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        // Inject commit failure, and then trigger simulated failure during rollback
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Commit && detail == "BeforePublish")
            {
                throw new IOException("Simulated commit failure");
            }
            if (stage == CleanerFailureStage.Rollback)
            {
                throw new IOException("Simulated locked file error during rollback deletion");
            }
            return Task.CompletedTask;
        };

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
        CleanupPlan = cleanupPlan
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.RollbackFailed, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.Rollback, result.FailureStage);
        Assert.Equal(CleanerTransactionState.RollbackFailed, result.TransactionState);
        Assert.Contains("Critical rollback failure", result.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_PostCleanInspection_FailsWhenVideoResidualProtocolDetected()
    {
        string imgPath = ResolveSample("苹果双文件.HEIC");
        string movPath = ResolveSample("苹果双文件.MOV");

        using var workspace = new TestFixtureWorkspace();
        var realInspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await realInspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        // Mock inspector: when inspecting video individually, reports residual AppleLivePhoto
        var stubInspector = new DelegateInspector(async (p, s) =>
        {
            if (s == null && (p.EndsWith(".mov", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
            {
                // Video individually inspected reports residual protocol!
                return new SourceMediaFacts
                {
                    Protocol = SourceProtocol.AppleLivePhoto,
                    PrimarySha256 = "dummy_vid",
                    PairingIdentifier = "residual_apple_pair_id",
                    PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = 100, IsPresent = true }
                };
            }
            return await realInspector.InspectAsync(p, s);
        });

        var cleaner = new SourceProtocolCleaner(stubInspector);

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
        CleanupPlan = cleanupPlan
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ProtocolStillDetected, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.PostCleanInspection, result.FailureStage);
        Assert.Null(result.CleanedImage);
        Assert.Null(result.CleanedVideo);

        // Staging cleaned up
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(stagingDirs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_PostCleanInspection_FailsWhenDualPairStillMatches()
    {
        string imgPath = ResolveSample("苹果双文件.HEIC");
        string movPath = ResolveSample("苹果双文件.MOV");

        using var workspace = new TestFixtureWorkspace();
        var realInspector = new SourceInspector();
        var extractor = new SourceExtractor();

        var facts = await realInspector.InspectAsync(imgPath, movPath);
        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, movPath, workspace);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        // Mock inspector: image alone is NonLive, video alone is NonLive, but pair inspection still finds matching pair!
        var stubInspector = new DelegateInspector(async (p, s) =>
        {
            if (s != null)
            {
                // Pair recheck reports pair still bound!
                return new SourceMediaFacts
                {
                    Protocol = SourceProtocol.AppleLivePhoto,
                    PrimarySha256 = "dummy_img",
                    PairingIdentifier = "still_paired_uuid",
                    PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = 100, IsPresent = true }
                };
            }
            return await realInspector.InspectAsync(p, s);
        });

        var cleaner = new SourceProtocolCleaner(stubInspector);

        var result = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
        CleanupPlan = cleanupPlan
        }, workspace);

        Assert.False(result.Success);
        Assert.Equal(CleanerFailureCategory.ProtocolStillDetected, result.FailureCategory);
        Assert.Equal(CleanerFailureStage.PostCleanInspection, result.FailureStage);
        Assert.Null(result.CleanedImage);
        Assert.Null(result.CleanedVideo);

        // Staging cleaned up
        string[] stagingDirs = Directory.GetDirectories(workspace.RootDirectory, "staging_*");
        Assert.Empty(stagingDirs);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_ConcurrentExecutions_IsolatedWorkspaces_SucceedWithoutInterference()
    {
        string samplePath = ResolveSample("oppo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace1 = new TestFixtureWorkspace();
        using var workspace2 = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        var facts1 = await inspector.InspectAsync(samplePath);
        var facts2 = await inspector.InspectAsync(samplePath);

        var extracted1 = await TestFactsExtractor.ExtractAsync(facts1, samplePath, null, workspace1);
        var extracted2 = await TestFactsExtractor.ExtractAsync(facts2, samplePath, null, workspace2);

        using var nativeContext1 = TestNativeContext.Create();
        using var cleanupPlan1 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext1, extracted1);
        using var nativeContext2 = TestNativeContext.Create();
        using var cleanupPlan2 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext2, extracted2);

        var task1 = cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = extracted1, CleanupPlan = cleanupPlan1 }, workspace1);
        var task2 = cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = extracted2, CleanupPlan = cleanupPlan2 }, workspace2);

        await Task.WhenAll(task1, task2);

        var result1 = await task1;
        var result2 = await task2;

        Assert.True(result1.Success, result1.ErrorMessage);
        Assert.True(result2.Success, result2.ErrorMessage);
        Assert.Equal(result1.CleanedImage!.ByteLength, result2.CleanedImage!.ByteLength);
        Assert.Equal(result1.CleanedImage.Sha256, result2.CleanedImage.Sha256);

        // Source immutable
        Assert.Equal(shaBefore, ComputeSha256(samplePath));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_IdempotencyReturnsNonLiveWithoutAdditionalMutations()
    {
        string samplePath = ResolveSample("vivo.jpg");
        string shaBefore = ComputeSha256(samplePath);

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        // Pass 1
        var facts1 = await inspector.InspectAsync(samplePath);
        var extracted1 = await TestFactsExtractor.ExtractAsync(facts1, samplePath, null, workspace);
        using var nativeContext1 = TestNativeContext.Create();
        using var cleanupPlan1 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext1, extracted1);
        var cleanResult1 = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted1,
            CleanupPlan = cleanupPlan1
        }, workspace);

        Assert.True(cleanResult1.Success, cleanResult1.ErrorMessage);
        Assert.NotNull(cleanResult1.CleanedImage);
        Assert.NotEmpty(cleanResult1.RemovedFacts);

        // Pass 2: Inspect cleaned output
        var facts2 = await inspector.InspectAsync(cleanResult1.CleanedImage.Path);
        Assert.Equal(SourceProtocol.NonLive, facts2.Protocol);

        var extracted2 = await TestFactsExtractor.ExtractAsync(facts2, cleanResult1.CleanedImage.Path, null, workspace);
        using var nativeContext2 = TestNativeContext.Create();
        using var cleanupPlan2 = await TestCleanerPlans.IssueFromBundleAsync(nativeContext2, extracted2);
        var cleanResult2 = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted2,
            CleanupPlan = cleanupPlan2
        }, workspace);

        Assert.True(cleanResult2.Success);
        Assert.NotNull(cleanResult2.CleanedImage);
        Assert.Empty(cleanResult2.RemovedFacts);
        Assert.NotNull(cleanResult2.CleanupPlan);
        Assert.Empty(cleanResult2.CleanupPlan.Actions);
        Assert.Equal(PreservationOutcome.Preserved, cleanResult2.PreservationOutcome);

        // Verify original source immutable throughout both passes
        Assert.Equal(shaBefore, ComputeSha256(samplePath));
    }

    /// <summary>
    /// Verifies that cleaning a large motion video artifact snapshot succeeds end-to-end
    /// under the current immutable-snapshot model, producing a clean NonLive output video.
    /// Note: The current native implementation takes an immutable in-memory snapshot
    /// of the input video to prevent TOCTOU attacks; low-memory streaming remains deferred (Task 09 Plan A).
    /// </summary>
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Clean_LargeVideo_ImmutableSnapshotProcessing_Succeeds()
    {
        string imgPath = ResolveSample("苹果双文件.HEIC");
        string movPath = ResolveSample("苹果双文件.MOV");

        using var workspace = new TestFixtureWorkspace();
        var inspector = new SourceInspector();
        var extractor = new SourceExtractor();
        var cleaner = new SourceProtocolCleaner();

        // Construct a 40MB synthetic Apple MOV by copying ftyp/wide/moov from the real sample
        // but expanding mdat to 40MB.
        string largeMovPath = workspace.AllocateFilePath("large-apple-video", ".MOV");
        {
            byte[] movBytes = await File.ReadAllBytesAsync(movPath);
            const long targetMdatPayload = 40 * 1024 * 1024; // 40MB
            using var outFs = File.Create(largeMovPath);
            outFs.Write(movBytes, 0, 28); // ftyp + wide

            // write mdat header (8 bytes)
            long mdatBoxSize = targetMdatPayload + 8;
            byte[] mdatHdr = [
                (byte)(mdatBoxSize >> 24),
                (byte)(mdatBoxSize >> 16),
                (byte)(mdatBoxSize >> 8),
                (byte)mdatBoxSize,
                (byte)'m', (byte)'d', (byte)'a', (byte)'t'
            ];
            outFs.Write(mdatHdr);

            // Write the original mdat payload so real sample chunk offsets remain valid
            int origPayloadLen = 2776582 - 36;
            outFs.Write(movBytes, 36, origPayloadLen);

            // Sparse seek or chunk write for remaining padding
            long remainingPadding = targetMdatPayload - origPayloadLen;
            outFs.Seek(remainingPadding - 1, SeekOrigin.Current);
            outFs.WriteByte(0);

            // Write the original moov box from the real sample (from offset 2776582 to end)
            int moovStart = 2776582;
            outFs.Write(movBytes, moovStart, movBytes.Length - moovStart);
        }

        Assert.True(new FileInfo(largeMovPath).Length > 40 * 1024 * 1024);

        var facts = await inspector.InspectAsync(imgPath, largeMovPath);
        Assert.Equal(SourceProtocol.AppleLivePhoto, facts.Protocol);

        var extracted = await TestFactsExtractor.ExtractAsync(facts, imgPath, largeMovPath, workspace);
        Assert.NotNull(extracted.MotionVideo);

        using var nativeContext = TestNativeContext.Create();
        using var cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, extracted);

        var cleanResult = await cleaner.CleanAsync(new ProtocolCleanRequest
        {
            ExtractedBundle = extracted,
            CleanupPlan = cleanupPlan
        }, workspace);

        Assert.True(cleanResult.Success, cleanResult.ErrorMessage);
        Assert.NotNull(cleanResult.CleanedVideo);
        Assert.True(File.Exists(cleanResult.CleanedVideo.Path));
        Assert.True(new FileInfo(cleanResult.CleanedVideo.Path).Length > 40 * 1024 * 1024);

        // Cleaned video must be NonLive
        var recheck = await inspector.InspectAsync(cleanResult.CleanedImage!.Path, cleanResult.CleanedVideo.Path);
        Assert.Equal(SourceProtocol.NonLive, recheck.Protocol);
    }
}

// ==================== Merged from CleanerValidatePublishContinuityTests.cs ====================

/// <summary>
/// R2 deterministic continuity checks.  Each test records the identity of A
/// after exact handle acquisition, attempts a namespace takeover at the
/// strict validation boundary, and then proves the committed artifact is A.
/// No timing race or sleep is involved.
/// </summary>
public sealed class CleanerValidatePublishContinuityTests
{
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PrimaryImage_ValidationNamespaceLeaseBlocksReplacement_AndPublishesA()
    {
        string sourcePath = TestSampleResolver.ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await new SourceInspector().InspectAsync(sourcePath);
        ExtractedMediaBundle bundle = await TestFactsExtractor.ExtractAsync(facts, sourcePath, null, workspace);
        using var nativeContext = TestNativeContext.Create();
        using CleanupPlan cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, bundle);

        var cleaner = new SourceProtocolCleaner();
        WindowsFileIdentity? identityA = null;
        bool replacementBlocked = false;
        string? movedA = null;
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "ImageHandleAcquired")
            {
                string staged = FindStagedPath(workspace, "stage-img*");
                identityA = WindowsFileIdentity.Capture(staged);
            }
            else if (stage == CleanerFailureStage.Staging && detail == "ValidationNamespaceLeaseAcquired")
            {
                string staged = FindStagedPath(workspace, "stage-img*");
                movedA = staged + ".r2-attack-a";
                replacementBlocked = !TryManagedMove(staged, movedA);
                if (!replacementBlocked)
                {
                    // If the first takeover step ever succeeds, attempt the
                    // complete A -> B construction.  The assertion below must
                    // fail rather than silently accepting a weakened lease.
                    File.Copy(sourcePath, staged, overwrite: false);
                }
            }
            return Task.CompletedTask;
        };

        try
        {
            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle with { CleanupPlan = cleanupPlan }
            }, workspace);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
            Assert.True(replacementBlocked, "strict validation lease allowed a primary-image namespace takeover");
            Assert.NotNull(identityA);
            Assert.Equal(identityA, result.CleanedImage!.FileIdentity);
        }
        finally
        {
            if (movedA != null && File.Exists(movedA)) File.Delete(movedA);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task MotionVideo_ValidationNamespaceLeaseBlocksReplacement_AndPublishesA()
    {
        string imagePath = TestSampleResolver.ResolveSample("苹果双文件.HEIC");
        string videoPath = TestSampleResolver.ResolveSample("苹果双文件.MOV");
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await new SourceInspector().InspectAsync(imagePath, videoPath);
        ExtractedMediaBundle bundle = await TestFactsExtractor.ExtractAsync(facts, imagePath, videoPath, workspace);
        using var nativeContext = TestNativeContext.Create();
        using CleanupPlan cleanupPlan = await TestCleanerPlans.IssueAsync(
            nativeContext, facts, bundle.PrimaryImage.Path, bundle.MotionVideo?.Path, null);

        var cleaner = new SourceProtocolCleaner();
        WindowsFileIdentity? imageA = null;
        WindowsFileIdentity? videoA = null;
        bool imageBlocked = false;
        bool videoBlocked = false;
        string? movedImage = null;
        string? movedVideo = null;
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "ImageHandleAcquired")
            {
                imageA = WindowsFileIdentity.Capture(FindStagedPath(workspace, "stage-img*"));
            }
            else if (stage == CleanerFailureStage.Staging && detail == "VideoHandleAcquired")
            {
                videoA = WindowsFileIdentity.Capture(FindStagedPath(workspace, "stage-vid*"));
            }
            else if (stage == CleanerFailureStage.Staging && detail == "ValidationNamespaceLeaseAcquired")
            {
                string stagedImage = FindStagedPath(workspace, "stage-img*");
                string stagedVideo = FindStagedPath(workspace, "stage-vid*");
                movedImage = stagedImage + ".r2-attack-a";
                movedVideo = stagedVideo + ".r2-attack-a";
                imageBlocked = !TryManagedMove(stagedImage, movedImage);
                videoBlocked = !TryManagedMove(stagedVideo, movedVideo);
            }
            return Task.CompletedTask;
        };

        try
        {
            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle with { CleanupPlan = cleanupPlan }
            }, workspace);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
            Assert.True(imageBlocked, "strict validation lease allowed an image namespace takeover");
            Assert.True(videoBlocked, "strict validation lease allowed a video namespace takeover");
            Assert.Equal(imageA, result.CleanedImage!.FileIdentity);
            Assert.Equal(videoA, result.CleanedVideo!.FileIdentity);
        }
        finally
        {
            if (movedImage != null && File.Exists(movedImage)) File.Delete(movedImage);
            if (movedVideo != null && File.Exists(movedVideo)) File.Delete(movedVideo);
        }
    }

    [Fact]
    public async Task NonLive_ValidationEvidenceAndPublishUseSameRetainedA()
    {
        using var workspace = new TestFixtureWorkspace();
        string sourcePath = workspace.AllocateFilePath("r2-nonlive-source", ".jpg");
        byte[] bytes =
        [
            0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01,
            0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9
        ];
        await File.WriteAllBytesAsync(sourcePath, bytes);
        string sha = Convert.ToHexString(SHA256.HashData(bytes));
        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.NonLive,
            PrimarySha256 = sha,
            PrimaryImage = new ImageFacts { ByteOffset = 0, ByteLength = bytes.Length, IsPresent = true }
        };
        var bundle = new ExtractedMediaBundle
        {
            SourceFacts = facts,
            PrimaryImage = new MediaArtifact
            {
                Path = sourcePath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = bytes.Length,
                Sha256 = sha
            }
        };
        using var nativeContext = TestNativeContext.Create();
        using CleanupPlan cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, bundle);

        var cleaner = new SourceProtocolCleaner();
        WindowsFileIdentity? identityA = null;
        bool replacementBlocked = false;
        string? movedA = null;
        string? stagedPath = null;
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "ValidationNamespaceLeaseAcquired")
            {
                stagedPath = FindStagedPath(workspace, "stage-img*");
                identityA = WindowsFileIdentity.Capture(stagedPath);
                movedA = stagedPath + ".r2-attack-a";
                replacementBlocked = !TryManagedMove(stagedPath, movedA);
                if (!replacementBlocked)
                {
                    File.Copy(sourcePath, stagedPath, overwrite: false);
                }
            }
            return Task.CompletedTask;
        };

        try
        {
            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle with { CleanupPlan = cleanupPlan }
            }, workspace);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(CleanerTransactionState.Committed, result.TransactionState);
            Assert.True(replacementBlocked, "NonLive strict validation lease allowed a namespace takeover");
            Assert.NotNull(identityA);
            Assert.Equal(identityA, result.CleanedImage!.FileIdentity);
            Assert.Equal(sha, result.CleanedImage.Sha256);
        }
        finally
        {
            if (movedA != null && File.Exists(movedA)) File.Delete(movedA);
            if (stagedPath != null && File.Exists(stagedPath)) File.Delete(stagedPath);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task CorruptedPrimaryA_IsWhatValidationSees_WhenBReplacementIsDenied()
    {
        string sourcePath = TestSampleResolver.ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await new SourceInspector().InspectAsync(sourcePath);
        ExtractedMediaBundle bundle = await TestFactsExtractor.ExtractAsync(facts, sourcePath, null, workspace);
        using var nativeContext = TestNativeContext.Create();
        using CleanupPlan cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, bundle);

        var cleaner = new SourceProtocolCleaner();
        WindowsFileIdentity? identityA = null;
        bool replacementBlocked = false;
        string? movedA = null;
        string? stagedPath = null;
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "BeforeImageHandleAcquisition")
            {
                stagedPath = FindStagedPath(workspace, "stage-img*");
                identityA = WindowsFileIdentity.Capture(stagedPath);

                // Same-length corruption while no retained file handle exists.
                // This is deliberately before exact handle acquisition so the
                // identity remains A even though the bytes are now bad.
                using var corruptor = new FileStream(
                    stagedPath,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
                corruptor.WriteByte(0x00);
                corruptor.Flush(flushToDisk: true);
            }
            else if (stage == CleanerFailureStage.Staging && detail == "ValidationNamespaceLeaseAcquired")
            {
                string staged = FindStagedPath(workspace, "stage-img*");
                movedA = staged + ".r2-corrupt-a";
                replacementBlocked = !TryManagedMove(staged, movedA);
                if (!replacementBlocked)
                {
                    // A weakened implementation would now validate this good
                    // foreign B while publishing retained corrupted A.
                    File.Copy(sourcePath, staged, overwrite: false);
                }
            }
            return Task.CompletedTask;
        };

        try
        {
            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle with { CleanupPlan = cleanupPlan }
            }, workspace);

            Assert.False(result.Success, "corrupted retained A must not reach Committed through a B pathname");
            Assert.True(replacementBlocked, "strict validation lease allowed the A -> B replacement attack");
            Assert.NotEqual(CleanerTransactionState.Committed, result.TransactionState);
            Assert.NotNull(identityA);
        }
        finally
        {
            if (movedA != null && File.Exists(movedA)) File.Delete(movedA);
            if (stagedPath != null && File.Exists(stagedPath)) File.Delete(stagedPath);
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PreLeaseReplacement_IsRejectedBeforeAnyPathValidatorCanRun()
    {
        string sourcePath = TestSampleResolver.ResolveSample("oppo.jpg");
        using var workspace = new TestFixtureWorkspace();
        SourceMediaFacts facts = await new SourceInspector().InspectAsync(sourcePath);
        ExtractedMediaBundle bundle = await TestFactsExtractor.ExtractAsync(facts, sourcePath, null, workspace);
        using var nativeContext = TestNativeContext.Create();
        using CleanupPlan cleanupPlan = await TestCleanerPlans.IssueFromBundleAsync(nativeContext, bundle);

        var cleaner = new SourceProtocolCleaner();
        WindowsFileIdentity? identityA = null;
        WindowsFileIdentity? identityB = null;
        string? movedA = null;
        string? stagedPath = null;
        bool attackConstructed = false;
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "ImageHandleAcquired")
            {
                stagedPath = FindStagedPath(workspace, "stage-img*");
                identityA = WindowsFileIdentity.Capture(stagedPath);
                movedA = stagedPath + ".r2-prelease-a";
                if (!TryManagedMove(stagedPath, movedA))
                {
                    throw new IOException(
                        $"The deterministic pre-lease A -> side move failed with Win32 error {Marshal.GetLastWin32Error()}.");
                }

                // No strict lease exists yet.  Construct the full A/B
                // discontinuity without throwing: VerifyRetainedStagedNamespace
                // must reject B before preservation or post-clean validation.
                File.Copy(sourcePath, stagedPath, overwrite: false);
                identityB = WindowsFileIdentity.Capture(stagedPath);
                attackConstructed = true;
            }
            return Task.CompletedTask;
        };

        try
        {
            ProtocolCleanResult result = await cleaner.CleanAsync(new ProtocolCleanRequest
            {
                ExtractedBundle = bundle with { CleanupPlan = cleanupPlan }
            }, workspace);

            Assert.True(attackConstructed);
            Assert.NotNull(identityA);
            Assert.NotNull(identityB);
            Assert.NotEqual(identityA, identityB);
            Assert.False(result.Success, "pre-lease B must never be validated and committed as A");
            Assert.NotEqual(CleanerTransactionState.Committed, result.TransactionState);
        }
        finally
        {
            if (stagedPath != null && File.Exists(stagedPath)) File.Delete(stagedPath);
            if (movedA != null && File.Exists(movedA)) File.Delete(movedA);
        }
    }

    private static string FindStagedPath(TestFixtureWorkspace workspace, string pattern)
    {
        string stagingDir = Assert.Single(Directory.GetDirectories(workspace.RootDirectory, "staging_*"));
        return Assert.Single(Directory.GetFiles(stagingDir, pattern));
    }

    private static bool TryManagedMove(string source, string destination)
    {
        if (!File.Exists(source))
        {
            throw new FileNotFoundException(
                $"The deterministic namespace attack source disappeared before the move attempt: '{source}'.",
                source);
        }

        try
        {
            File.Move(source, destination);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}

// ==================== Merged from CleanerObjectGoneProofTests.cs ====================

/// <summary>
/// Focused R1 probes for the one object-gone contract used by both files and
/// staging directories.  These tests deliberately exercise the real Windows
/// identity and disposition APIs; the error-classifier cases keep ambiguous
/// kernel results deterministic.
/// </summary>
public sealed class CleanerObjectGoneProofTests
{
    [Theory]
    [InlineData(2)]   // ERROR_FILE_NOT_FOUND
    [InlineData(3)]   // ERROR_PATH_NOT_FOUND
    public void OpenFileByIdErrorClassifier_DefiniteNotFound_IsNotAlive(int error)
    {
        Assert.Equal(ObjectAliveCheck.NotAlive, WindowsOwnedFilePublisher.ClassifyOpenFileByIdError(error));
    }

    [Theory]
    [InlineData(87)]  // ERROR_INVALID_PARAMETER
    [InlineData(5)]   // ERROR_ACCESS_DENIED
    [InlineData(32)]  // ERROR_SHARING_VIOLATION
    [InlineData(50)]  // ERROR_NOT_SUPPORTED
    [InlineData(1)]   // ERROR_INVALID_FUNCTION / other inconclusive failure
    public void OpenFileByIdErrorClassifier_AmbiguousKernelFailure_IsUnknown(int error)
    {
        Assert.Equal(ObjectAliveCheck.Unknown, WindowsOwnedFilePublisher.ClassifyOpenFileByIdError(error));
    }

    [Fact]
    public void OpenFileById_LiveExactFile_IsAlive()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("r1-live", ".bin");
        File.WriteAllBytes(path, [0x4C, 0x50, 0x42]);

        WindowsFileIdentity identity = WindowsFileIdentity.Capture(path);
        Assert.Equal(ObjectAliveCheck.Alive,
            WindowsOwnedFilePublisher.IsObjectAliveByFileId(identity, workspace.RootDirectory));
    }

    [Fact]
    public void OpenFileById_GenuinelyDeletedExactFile_NeverClaimsAlive()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("r1-deleted", ".bin");
        File.WriteAllBytes(path, [0x52, 0x31]);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(path);

        File.Delete(path);

        // A supported filesystem may return a definite NOT_FOUND or may reject
        // this FileId descriptor as unsupported.  Both are safe outcomes; the
        // latter must remain Unknown.  No other result is acceptable, and the
        // deterministic classifier tests above prove that a genuine
        // ERROR_FILE_NOT_FOUND result is the only route to NotAlive.
        ObjectAliveCheck result =
            WindowsOwnedFilePublisher.IsObjectAliveByFileId(identity, workspace.RootDirectory);
        Assert.True(
            result is ObjectAliveCheck.NotAlive or ObjectAliveCheck.Unknown,
            $"A deleted exact object may only be NotAlive on definite not-found or Unknown on an ambiguous descriptor; actual result was {result}.");
        Assert.Equal(ObjectAliveCheck.NotAlive,
            WindowsOwnedFilePublisher.ClassifyOpenFileByIdError(2));
    }

    [Fact]
    public void DeleteExactFile_UsesDeletePendingAndProvesCleanup()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("r1-file", ".bin");
        File.WriteAllBytes(path, [0x52, 0x31, 0x2D, 0x46]);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(path);
        SafeFileHandle handle = OpenDeleteCapableHandle(path);

        try
        {
            OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                handle,
                identity,
                workspace.RootDirectory,
                out bool deletePendingArmed);

            Assert.True(deletePendingArmed, "the object proof must observe an armed disposition");
            Assert.Contains(proof, new[] { OwnedObjectCleanupProof.Gone, OwnedObjectCleanupProof.Unlinked });
            Assert.False(File.Exists(path));
        }
        finally
        {
            handle.Dispose();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void DeleteExactDirectory_UsesTheSameObjectProofContract()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = Path.Combine(workspace.RootDirectory, "r1-directory");
        SafeFileHandle handle = WindowsOwnedFilePublisher.CreateOwnedDirectory(path);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(handle);

        try
        {
            OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                handle,
                identity,
                workspace.RootDirectory,
                out bool deletePendingArmed);

            Assert.True(deletePendingArmed, "directory cleanup must not skip the disposition stage");
            Assert.Contains(proof, new[] { OwnedObjectCleanupProof.Gone, OwnedObjectCleanupProof.Unlinked });
            Assert.False(Directory.Exists(path));
        }
        finally
        {
            handle.Dispose();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void DeleteAccepted_DirectoryObjectCanStillBeAliveUntilLastHandleCloses()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = Path.Combine(workspace.RootDirectory, "r1-delete-pending-directory");
        SafeFileHandle handle = WindowsOwnedFilePublisher.CreateOwnedDirectory(path);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(handle);
        SafeFileHandle observer = OpenDirectoryObserver(path);

        try
        {
            // FileDispositionInfo returning TRUE only arms delete-pending.  A
            // second valid handle still proves that the exact directory
            // object is alive until the last handle closes, so this BOOL can
            // never itself be recorded as ExactDeleted.
            Assert.True(WindowsOwnedFilePublisher.DeleteOwnedObject(handle));
            handle.Dispose();

            WindowsFileIdentity stillOpen = WindowsFileIdentity.Capture(observer);
            Assert.Equal(identity.VolumeSerialNumber, stillOpen.VolumeSerialNumber);
            Assert.Equal(identity.FileIndex, stillOpen.FileIndex);
        }
        finally
        {
            handle.Dispose();
            observer.Dispose();
            if (Directory.Exists(path)) Directory.Delete(path);
        }
    }

    [Fact]
    public void DeleteExactFileWithHardLinkAlias_IsNotGoneProof()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("r1-alias-source", ".bin");
        string alias = workspace.AllocateFilePath("r1-alias", ".bin");
        File.WriteAllBytes(path, [0x41, 0x4C, 0x49, 0x41, 0x53]);
        Assert.True(CreateHardLinkW(alias, path, IntPtr.Zero),
            $"CreateHardLinkW failed with Win32 error {Marshal.GetLastWin32Error()}.");

        WindowsFileIdentity identity = WindowsFileIdentity.Capture(path);
        SafeFileHandle handle = OpenDeleteCapableHandle(path);
        try
        {
            OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
                handle,
                identity,
                workspace.RootDirectory,
                out bool deletePendingArmed);

            Assert.False(deletePendingArmed, "an existing alias must be rejected before arming disposition");
            Assert.Equal(OwnedObjectCleanupProof.AliasAlive, proof);
            Assert.True(File.Exists(path));
            Assert.True(File.Exists(alias));
            Assert.Equal(ObjectAliveCheck.Alive,
                WindowsOwnedFilePublisher.IsObjectAliveByFileId(identity, workspace.RootDirectory));
        }
        finally
        {
            handle.Dispose();
            if (File.Exists(alias)) File.Delete(alias);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(
        string lpFileName,
        string lpExistingFileName,
        IntPtr lpSecurityAttributes);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    private static SafeFileHandle OpenDeleteCapableHandle(string path)
        => CreateFileW(
            path,
            GenericRead | DeleteAccess | FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            OpenReparsePoint,
            IntPtr.Zero);

    private static SafeFileHandle OpenDirectoryObserver(string path)
        => CreateFileW(
            path,
            GenericRead | DeleteAccess | FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            OpenReparsePoint | BackupSemantics,
            IntPtr.Zero);

    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
}

// ==================== Merged from P7R2OwnedObjectProofTests.cs ====================

public sealed class P7R2OwnedObjectProofTests
{
    [Fact]
    public void ObjectGoneProbe_WrongRecordedVolumeSerial_FailsClosed()
    {
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("r2-proof-volume-serial", ".bin");
        File.WriteAllBytes(path, [0x52, 0x32, 0x56]);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(path);
        WindowsFileIdentity wrongVolume = identity with
        {
            VolumeSerialNumber = identity.VolumeSerialNumber ^ 0xFFFFFFFFu
        };
        Assert.Equal(ObjectAliveCheck.Unknown,
            WindowsOwnedFilePublisher.IsObjectAliveByFileId(wrongVolume, path));
        Assert.Equal(identity, WindowsFileIdentity.Capture(path));
        Assert.Equal(new byte[] { 0x52, 0x32, 0x56 }, File.ReadAllBytes(path));
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "RealFilesystem")]
    [Trait("Category", "Extended")]
    public void ObjectGoneProbe_RealDifferentVolume_FailsClosedAndPreservesOwnedFile()
    {
        string volumeRoot = Environment.GetEnvironmentVariable("LPB_R2_DISK_ROOT")
            ?? throw new InvalidOperationException("The dedicated R2 VHDX must be mounted for this real-volume probe.");
        Assert.True(Directory.Exists(volumeRoot));
        using var workspace = new TestFixtureWorkspace();
        string path = workspace.AllocateFilePath("r2-proof-cross-volume", ".bin");
        File.WriteAllBytes(path, [0x52, 0x32, 0x56, 0x48, 0x44]);
        WindowsFileIdentity before = WindowsFileIdentity.Capture(path);
        string shaBefore = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        WindowsFileIdentity otherVolume = CaptureDirectory(volumeRoot);
        Assert.NotEqual(before.VolumeSerialNumber, otherVolume.VolumeSerialNumber);
        ObjectAliveCheck result = WindowsOwnedFilePublisher.IsObjectAliveByFileId(before, volumeRoot);
        WindowsFileIdentity after = WindowsFileIdentity.Capture(path);
        string shaAfter = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal(ObjectAliveCheck.Unknown, result);
        Assert.Equal(before, after);
        Assert.Equal(shaBefore, shaAfter);
        string evidence = Environment.GetEnvironmentVariable("LPB_R2_EVIDENCE")
            ?? throw new InvalidOperationException("R2 evidence directory is required.");
        Directory.CreateDirectory(evidence);
        using FileStream output = new(Path.Combine(evidence, "object-gone-cross-volume-proof.json"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(output, new
        {
            operation = "IsObjectAliveByFileId", category = "RealFilesystem / different mounted volume",
            path, volumeRoot, before, after, otherVolume, shaBefore, shaAfter,
            result = result.ToString(), ownedObjectStillExists = File.Exists(path)
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static WindowsFileIdentity CaptureDirectory(string path)
    {
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFileW(
            path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        Assert.False(handle.IsInvalid);
        return WindowsFileIdentity.Capture(handle);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
        string path, uint access, uint sharing, IntPtr security, uint disposition, uint flags, IntPtr template);
}

// ==================== Merged from P7R2CleanerCancellationTests.cs ====================

public sealed class P7R2CleanerCancellationTests
{
    [Theory]
    [InlineData("Oppo", CleanerFailureStage.Preflight, null)]
    [InlineData("Oppo", CleanerFailureStage.ArtifactVerification, null)]
    [InlineData("Oppo", CleanerFailureStage.Authorization, null)]
    [InlineData("Oppo", CleanerFailureStage.Planning, null)]
    [InlineData("Oppo", CleanerFailureStage.Staging, "BeforeNative")]
    [InlineData("ApplePair", CleanerFailureStage.Staging, "ImageStaged")]
    [InlineData("ApplePair", CleanerFailureStage.Staging, "VideoStaged")]
    [InlineData("ApplePair", CleanerFailureStage.PreservationDiff, null)]
    [InlineData("ApplePair", CleanerFailureStage.MediaValidation, null)]
    [InlineData("ApplePair", CleanerFailureStage.PostCleanInspection, "BeforeInspect")]
    [InlineData("ApplePair", CleanerFailureStage.Commit, "BeforePublish")]
    [InlineData("ApplePair", CleanerFailureStage.Commit, "AfterImageIdentityVerifiedBeforeRename")]
    [InlineData("ApplePair", CleanerFailureStage.Commit, "ImagePublished")]
    [InlineData("ApplePair", CleanerFailureStage.Commit, "AfterVideoIdentityVerifiedBeforeRename")]
    [InlineData("ApplePair", CleanerFailureStage.Commit, "VideoPublished")]
    [InlineData("ApplePair", CleanerFailureStage.Commit, "BeforeBundleCommit")]
    [InlineData("NonLive", CleanerFailureStage.Commit, "ImagePublished")]
    [InlineData("NonLive", CleanerFailureStage.Commit, "BeforeBundleCommit")]
    [Trait("Category", "RealSamples")]
    public async Task Clean_CancellationAtManagedSeam_PropagatesAndLeavesExtractedBaseline(
        string sampleKind,
        CleanerFailureStage targetStage,
        string? targetDetail)
    {
        (string primaryPath, string? secondaryPath) = ResolveSources(sampleKind);
        string[] sourcePaths = secondaryPath is null
            ? [primaryPath]
            : [primaryPath, secondaryPath];
        SortedDictionary<string, string> sourceHashesBefore = SnapshotHashes(sourcePaths);

        using var workspace = new MediaWorkspace();
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(
            primaryPath,
            secondaryPath);
        ExtractedMediaBundle extracted = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            primaryPath,
            secondaryPath,
            workspace);

        if (sampleKind == "NonLive")
        {
            using CleanupPlan originalPlan = extracted.CleanupPlan!;
            ProtocolCleanResult neutral = await new SourceProtocolCleaner().CleanAsync(
                new ProtocolCleanRequest { ExtractedBundle = extracted }, workspace);
            Assert.True(neutral.Success, neutral.ErrorMessage);
            using InspectedSource neutralInspection = await new SourceInspector().InspectWithPlanAsync(neutral.CleanedImage!.Path);
            Assert.Equal(SourceProtocol.NonLive, neutralInspection.Facts.Protocol);
            extracted = await new SourceExtractor().ExtractAsync(neutralInspection.ExtractionPlan, neutral.CleanedImage.Path, null, workspace);
        }

        Assert.NotNull(extracted.CleanupPlan);
        using CleanupPlan cleanupPlan = extracted.CleanupPlan!;

        // The baseline is taken only after production P2 extraction has published its
        // authorized artifacts into the workspace.
        KeyValuePair<string, string>[] extractedFilesBefore = SnapshotFiles(workspace.RootDirectory);
        string[] extractedDirectoriesBefore = SnapshotDirectories(workspace.RootDirectory);

        using var cancellationSource = new CancellationTokenSource();
        var cleaner = new SourceProtocolCleaner();
        bool targetSeamReached = false;

        // This hook only requests cancellation.  In particular, it never throws;
        // propagation must come from the cleaner/native operation observing the token.
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (!targetSeamReached &&
                stage == targetStage &&
                string.Equals(detail, targetDetail, StringComparison.Ordinal))
            {
                targetSeamReached = true;
                cancellationSource.Cancel();
            }

            return Task.CompletedTask;
        };

        ProtocolCleanResult? cleanResult = null;
        Exception? observedException = null;
        try
        {
            cleanResult = await cleaner.CleanAsync(
                new ProtocolCleanRequest
                {
                    ExtractedBundle = extracted,
                    CleanupPlan = cleanupPlan
                },
                workspace,
                cancellationSource.Token);
        }
        catch (Exception exception)
        {
            observedException = exception;
        }

        SortedDictionary<string, string> sourceHashesAfter = SnapshotHashes(sourcePaths);
        KeyValuePair<string, string>[] workspaceFilesAfter = SnapshotFiles(workspace.RootDirectory);
        string[] workspaceDirectoriesAfter = SnapshotDirectories(workspace.RootDirectory);
        string actualOutcome = GetActualOutcome(cleanResult, observedException);

        WriteCaseEvidenceIfConfigured(
            sampleKind,
            targetStage,
            targetDetail,
            new
            {
                sampleKind,
                sourceFiles = sourcePaths,
                sourceHashesBefore,
                sourceHashesAfter,
                targetSeam = new
                {
                    stage = targetStage.ToString(),
                    detail = targetDetail,
                    reached = targetSeamReached,
                    cancellationRequested = cancellationSource.IsCancellationRequested
                },
                actualOutcome,
                observedException = observedException?.ToString(),
                cleanerResult = cleanResult is null
                    ? null
                    : new
                    {
                        cleanResult.Success,
                        failureCategory = cleanResult.FailureCategory?.ToString(),
                        failureStage = cleanResult.FailureStage?.ToString(),
                        transactionState = cleanResult.TransactionState?.ToString(),
                        cleanResult.ErrorMessage,
                        cleanedImagePath = cleanResult.CleanedImage?.Path,
                        cleanedVideoPath = cleanResult.CleanedVideo?.Path
                    },
                workspace = new
                {
                    root = workspace.RootDirectory,
                    extractedFilesBefore,
                    workspaceFilesAfter,
                    extractedDirectoriesBefore,
                    workspaceDirectoriesAfter
                }
            });

        Assert.True(
            targetSeamReached,
            $"The requested managed seam {targetStage}/{targetDetail ?? "<stage>"} was not reached. " +
            $"Actual outcome: {actualOutcome}. Failure: {DescribeFailure(cleanResult, observedException)}");
        Assert.True(
            cancellationSource.IsCancellationRequested,
            "The target seam was reached without requesting cancellation.");
        Assert.IsAssignableFrom<OperationCanceledException>(observedException);

        Assert.Equal(
            sourceHashesBefore.ToArray(),
            sourceHashesAfter.ToArray());
        Assert.Equal(extractedFilesBefore, workspaceFilesAfter);
        Assert.Equal(extractedDirectoriesBefore, workspaceDirectoriesAfter);
        Assert.Empty(Directory.GetDirectories(workspace.RootDirectory, "staging_*", SearchOption.TopDirectoryOnly));
        // The NonLive fixture's setup first materializes and then re-extracts a
        // cleaned artifact, so legitimate clean-img/clean-vid files already
        // belong to the extracted baseline. Exact file/hash equality above is
        // the ownership check: it rejects newly created residue without
        // incorrectly requiring those baseline artifacts to be absent.
    }

    private static (string PrimaryPath, string? SecondaryPath) ResolveSources(string sampleKind)
    {
        return sampleKind switch
        {
            "Oppo" => (TestSampleResolver.ResolveSample("oppo.jpg"), null),
            "NonLive" => (TestSampleResolver.ResolveSample("oppo.jpg"), null),
            "ApplePair" =>
            (
                TestSampleResolver.ResolveSample("苹果双文件.HEIC"),
                TestSampleResolver.ResolveSample("苹果双文件.MOV")
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(sampleKind), sampleKind, "Unknown real-sample fixture.")
        };
    }

    private static SortedDictionary<string, string> SnapshotHashes(IEnumerable<string> paths)
    {
        var hashes = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            using var stream = File.OpenRead(path);
            hashes[path] = Convert.ToHexString(SHA256.HashData(stream));
        }

        return hashes;
    }

    private static KeyValuePair<string, string>[] SnapshotFiles(string rootDirectory)
    {
        return Directory
            .EnumerateFiles(rootDirectory, "*", SearchOption.AllDirectories)
            .Select(path => new KeyValuePair<string, string>(
                NormalizeRelativePath(rootDirectory, path),
                ComputeSha256(path)))
            .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string[] SnapshotDirectories(string rootDirectory)
    {
        return Directory
            .EnumerateDirectories(rootDirectory, "*", SearchOption.AllDirectories)
            .Select(path => NormalizeRelativePath(rootDirectory, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string NormalizeRelativePath(string rootDirectory, string path)
    {
        return Path.GetRelativePath(rootDirectory, path)
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');
    }

    private static string GetActualOutcome(ProtocolCleanResult? result, Exception? exception)
    {
        if (exception is OperationCanceledException) return "OperationCanceledException";
        if (exception is not null) return "UnexpectedException";
        if (result?.Success == true) return "ReturnedSuccess";
        if (result is not null) return "ReturnedFailure";
        return "NoOutcome";
    }

    private static string DescribeFailure(ProtocolCleanResult? result, Exception? exception)
    {
        if (exception is not null) return exception.ToString();
        if (result is null) return "No result or exception.";
        return result.ErrorMessage ?? result.FailureCategory?.ToString() ?? "No failure details.";
    }

    private static void WriteCaseEvidenceIfConfigured(
        string sampleKind,
        CleanerFailureStage stage,
        string? detail,
        object evidence)
    {
        string? evidenceRoot = Environment.GetEnvironmentVariable("LPB_R2_EVIDENCE");
        if (string.IsNullOrWhiteSpace(evidenceRoot)) return;

        Directory.CreateDirectory(evidenceRoot);
        string detailPart = string.IsNullOrWhiteSpace(detail) ? "stage" : detail;
        string fileName = $"{sampleKind}-{stage}-{detailPart}.json";
        string evidencePath = Path.Combine(evidenceRoot, fileName);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(
            evidence,
            new JsonSerializerOptions { WriteIndented = true });

        // CreateNew makes evidence immutable across reruns: an existing case file
        // is retained and the collision is surfaced to the caller.
        using var output = new FileStream(
            evidencePath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None);
        output.Write(json);
        output.Flush(flushToDisk: true);
    }
}
