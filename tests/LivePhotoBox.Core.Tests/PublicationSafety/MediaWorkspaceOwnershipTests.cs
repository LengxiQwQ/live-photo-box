using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using Microsoft.Win32.SafeHandles;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/MediaWorkspaceTests.cs ====================

public sealed class MediaWorkspaceTests
{
    [Fact]
    public async Task Workspace_AllocatesPaths_ComputesHash_AndCleansUp()
    {
        string rootDir;
        string filePath;

        using (var workspace = new MediaWorkspace())
        {
            rootDir = workspace.RootDirectory;
            Assert.True(Directory.Exists(rootDir));

            filePath = workspace.AllocateFilePath("test", ".txt");
            Assert.StartsWith(rootDir, filePath, StringComparison.OrdinalIgnoreCase);

            byte[] contents = Encoding.UTF8.GetBytes("Hello LivePhotoBox");
            string creatingHandleSha256;
            long creatingHandleLength;
            WindowsFileIdentity creatingHandleIdentity;
            using (var output = new FileStream(
                filePath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true))
            {
                await output.WriteAsync(contents);
                await output.FlushAsync();
                output.Flush(flushToDisk: true);

                creatingHandleIdentity = WindowsFileIdentity.Capture(output.SafeFileHandle);
                creatingHandleLength = output.Length;
                output.Position = 0;
                creatingHandleSha256 = Convert.ToHexString(await SHA256.HashDataAsync(output));

                Assert.Equal(contents.LongLength, creatingHandleLength);
                Assert.True(WorkspaceOwnershipRegistry.RegisterCreatedFile(
                    filePath,
                    creatingHandleIdentity,
                    creatingHandleLength,
                    creatingHandleSha256,
                    role: "MediaWorkspaceTests text fixture"));
            }

            string hash = await workspace.ComputeFileSha256Async(filePath);
            Assert.NotEmpty(hash);
            Assert.Equal(creatingHandleSha256, hash);

            await workspace.AssertSourceUnmodifiedAsync(filePath, hash);
        }

        Assert.False(Directory.Exists(rootDir));
    }
}

// ==================== Merged from Media/WorkspaceCleanupEnumerationTests.cs ====================

public sealed class WorkspaceCleanupEnumerationTests
{
    [Fact]
    public void AccessRevokedAfterLease_EnumerationFailureIsDataWithoutFirstChanceException()
    {
        var creation = MediaWorkspace.TryCreate();
        Assert.Null(creation.Failure);
        var workspace = creation.Workspace!;
        string root = workspace.RootDirectory;
        var directory = new DirectoryInfo(root);
        string originalAcl = directory.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var previous = MediaWorkspace.BeforeCleanupEnumerationForTests.Value;
        bool reached = false;
        MediaWorkspace.BeforeCleanupEnumerationForTests.Value = _ =>
        {
            reached = true;
            var acl = directory.GetAccessControl(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny));
            directory.SetAccessControl(acl);
        };
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        MediaWorkspace.WorkspaceCleanupAttempt attempt;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try { attempt = workspace.TryCleanup(); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
            Assert.True(reached);
            Assert.Empty(events);
            Assert.False(attempt.Succeeded);
            Assert.Contains("枚举", attempt.LimitationMessage!);
            Assert.True(Directory.Exists(root));
        }
        finally
        {
            MediaWorkspace.BeforeCleanupEnumerationForTests.Value = previous;
            var restored = new DirectorySecurity(); restored.SetSecurityDescriptorSddlForm(originalAcl, AccessControlSections.Access);
            directory.SetAccessControl(restored);
            Directory.Delete(root);
        }
    }

    [Fact]
    public void RestrictedRoot_EnumerationAndCleanupReturnFailuresWithoutFirstChanceException()
    {
        var creation = MediaWorkspace.TryCreate();
        Assert.Null(creation.Failure);
        var workspace = creation.Workspace!;
        string root = workspace.RootDirectory;
        var directory = new DirectoryInfo(root);
        string originalAcl = directory.GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) =>
        {
            events.Enqueue(e.Exception);
        };

        try
        {
            var acl = directory.GetAccessControl(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                FileSystemRights.ListDirectory, AccessControlType.Deny));
            directory.SetAccessControl(acl);

            AppDomain.CurrentDomain.FirstChanceException += observer;
            try
            {
                var enumeration = ScanFileSystem.Enumerate(root, CancellationToken.None);
                Assert.Null(enumeration.Entries);
                Assert.NotNull(enumeration.Failure);
                var cleanup = workspace.TryCleanup();
                Assert.False(cleanup.Succeeded);
                Assert.NotNull(cleanup.Failure);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= observer;
            }
            Assert.Empty(events);
            Assert.True(Directory.Exists(root));
        }
        finally
        {
            var restored = new DirectorySecurity();
            restored.SetSecurityDescriptorSddlForm(originalAcl, AccessControlSections.Access);
            directory.SetAccessControl(restored);
            if (Directory.Exists(root)) Directory.Delete(root);
        }
    }
}

// ==================== Merged from Media/WorkspaceCleanupResultTests.cs ====================

public sealed class WorkspaceCleanupResultTests
{
    private static async Task<string> CreateRegisteredFileAsync(MediaWorkspace workspace, string name, byte[] contents)
    {
        string path = workspace.AllocateFilePath(name, ".bin");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        await stream.WriteAsync(contents);
        await stream.FlushAsync();
        stream.Flush(flushToDisk: true);
        var identity = WindowsFileIdentity.Capture(stream.SafeFileHandle);
        stream.Position = 0;
        string sha = Convert.ToHexString(await SHA256.HashDataAsync(stream));
        Assert.True(WorkspaceOwnershipRegistry.RegisterCreatedFile(path, identity, contents.LongLength, sha, "test-fixture"));
        return path;
    }

    [Fact]
    public async Task ProductionWorkspace_CleanDispose_SucceedsAndRemovesRoot_ZeroFirstChance()
    {
        var creation = MediaWorkspace.TryCreate();
        Assert.Null(creation.Failure);
        using var workspace = creation.Workspace!;
        string root = workspace.RootDirectory;
        await CreateRegisteredFileAsync(workspace, "clean-test", Encoding.UTF8.GetBytes("clean data"));

        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) =>
        {
            if (e.Exception.StackTrace?.Contains("LivePhotoBox") == true)
                events.Enqueue(e.Exception);
        };

        MediaWorkspace.WorkspaceCleanupAttempt cleanup;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            cleanup = workspace.TryCleanup();
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= observer;
        }

        Assert.Empty(events);
        Assert.True(cleanup.Succeeded);
        Assert.Null(cleanup.Failure);
        Assert.Null(cleanup.LimitationMessage);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task ProductionWorkspace_LockedFile_ReturnsLimitation_PreservesRootAndFile_ZeroFirstChance()
    {
        var creation = MediaWorkspace.TryCreate();
        Assert.Null(creation.Failure);
        var workspace = creation.Workspace!;
        string root = workspace.RootDirectory;
        string filePath = await CreateRegisteredFileAsync(workspace, "locked-test", Encoding.UTF8.GetBytes("locked data"));

        FileStream? shareLock = null;
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) =>
        {
            if (e.Exception.StackTrace?.Contains("LivePhotoBox") == true)
                events.Enqueue(e.Exception);
        };

        MediaWorkspace.WorkspaceCleanupAttempt cleanup;
        try
        {
            shareLock = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try
            {
                cleanup = workspace.TryCleanup();
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= observer;
            }

            Assert.Empty(events);
            Assert.False(cleanup.Succeeded);
            Assert.NotNull(cleanup.Failure);
            Assert.NotNull(cleanup.LimitationMessage);
            Assert.True(Directory.Exists(root));
            Assert.True(File.Exists(filePath));
        }
        finally
        {
            shareLock?.Dispose();
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task ProductionWorkspace_ForeignFile_ReturnsLimitation_PreservesRootAndForeignContent_ZeroFirstChance()
    {
        var creation = MediaWorkspace.TryCreate();
        Assert.Null(creation.Failure);
        var workspace = creation.Workspace!;
        string root = workspace.RootDirectory;
        await CreateRegisteredFileAsync(workspace, "owned-test", Encoding.UTF8.GetBytes("owned data"));

        string foreignPath = Path.Combine(root, "unregistered-foreign.txt");
        File.WriteAllText(foreignPath, "unregistered content");

        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) =>
        {
            if (e.Exception.StackTrace?.Contains("LivePhotoBox") == true)
                events.Enqueue(e.Exception);
        };

        MediaWorkspace.WorkspaceCleanupAttempt cleanup;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try
            {
                cleanup = workspace.TryCleanup();
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= observer;
            }

            Assert.Empty(events);
            Assert.False(cleanup.Succeeded);
            Assert.NotNull(cleanup.Failure);
            Assert.NotNull(cleanup.LimitationMessage);
            Assert.True(Directory.Exists(root));
            Assert.True(File.Exists(foreignPath));
            Assert.Equal("unregistered content", File.ReadAllText(foreignPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task ProductionWorkspace_ReplacedFile_ReturnsLimitation_PreservesBoth_ZeroFirstChance()
    {
        var creation = MediaWorkspace.TryCreate();
        Assert.Null(creation.Failure);
        var workspace = creation.Workspace!;
        string root = workspace.RootDirectory;
        string ownedPath = await CreateRegisteredFileAsync(workspace, "replaced-test", Encoding.UTF8.GetBytes("original data"));
        string relocatedOwnedPath = ownedPath + ".relocated";

        File.Move(ownedPath, relocatedOwnedPath);
        File.WriteAllText(ownedPath, "foreign replacement");

        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) =>
        {
            if (e.Exception.StackTrace?.Contains("LivePhotoBox") == true)
                events.Enqueue(e.Exception);
        };

        MediaWorkspace.WorkspaceCleanupAttempt cleanup;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try
            {
                cleanup = workspace.TryCleanup();
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= observer;
            }

            Assert.Empty(events);
            Assert.False(cleanup.Succeeded);
            Assert.NotNull(cleanup.Failure);
            Assert.NotNull(cleanup.LimitationMessage);
            Assert.True(Directory.Exists(root));
            Assert.True(File.Exists(ownedPath));
            Assert.True(File.Exists(relocatedOwnedPath));
            Assert.Equal("foreign replacement", File.ReadAllText(ownedPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task StrictWorkspace_RetainsThrowsOnFailure()
    {
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        string filePath = await CreateRegisteredFileAsync(workspace, "strict-lock-test", Encoding.UTF8.GetBytes("strict data"));

        FileStream? shareLock = null;
        try
        {
            shareLock = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var ex = Record.Exception(workspace.Dispose);
            Assert.NotNull(ex);
            Assert.IsType<IOException>(ex);
            Assert.StartsWith("[CleanupFailed]", ex.Message);
            Assert.True(Directory.Exists(root));

            shareLock.Dispose();
            shareLock = null;
            workspace.Dispose();
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            shareLock?.Dispose();
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task MergePipeline_WhenCleanupHasLimitation_ReturnsWarningWithCommittedOutputsAndExplainsLimitation_ZeroFirstChance()
    {
        string sampleImage = TestSampleResolver.ResolveSample("苹果双文件.HEIC");
        string sampleVideo = TestSampleResolver.ResolveSample("苹果双文件.MOV");
        string tempOut = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "test-cleanup-limitation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempOut);
        string? workspaceRoot = null;
        FileStream? lockedStream = null;

        var previousHook = MediaWorkspace.TestCleanupHook.Value;
        bool hookTriggered = false;
        MediaWorkspace.TestCleanupHook.Value = (_, root) =>
        {
            workspaceRoot = root;
            hookTriggered = true;
            // Lock a staged file in the workspace root instead of throwing an artificial exception
            var anyFile = Directory.GetFiles(root).FirstOrDefault();
            if (anyFile != null)
            {
                lockedStream = new FileStream(anyFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        };

        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) =>
        {
            if (e.Exception.StackTrace?.Contains("LivePhotoBox") == true)
                events.Enqueue(e.Exception);
        };

        try
        {
            var options = new LivePhotoMergeRunOptions
            {
                OutputDirectory = tempOut,
                OutputProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov),
                StructuredOptions = new() { PreservationPolicy = PreservationPolicy.BestEffort }
            };

            ProductOperationOutcome result;
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try
            {
                result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                    sampleImage, sampleVideo, "test-pair", 1, options, CancellationToken.None);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= observer;
            }

            Assert.True(hookTriggered);
            Assert.Empty(events); // Zero first-chance exceptions from LivePhotoBox code!
            // Aligned with 2a71d8f1 P2-04 (CleanupCompletion.cs:18-30 & LivePhotoMergeRunnerService.cs:433-435):
            // a transient post-publication workspace cleanup limitation preserves Success/TargetCompleted
            // and SourceActionGuard while surfacing non-blocking warnings and diagnostic explanation.
            Assert.Equal(ProductOperationStatus.Success, result.Status);
            Assert.Equal(ProductCompletionKind.TargetCompleted, result.CompletionKind);
            Assert.NotEmpty(result.CommittedOutputs); // Target output is committed and preserved!
            Assert.NotNull(result.SourceActionGuard);
            Assert.Contains(result.Warnings, w => w.Contains("被占用") || w.Contains("受限"));
            Assert.True(!string.IsNullOrEmpty(result.Diagnostic.Message));

            foreach (var output in result.CommittedOutputs)
            {
                Assert.True(File.Exists(output.Path));
            }
            if (workspaceRoot is not null)
            {
                Assert.True(Directory.Exists(workspaceRoot)); // Workspace was preserved because cleanup had a limitation!
            }
        }
        finally
        {
            MediaWorkspace.TestCleanupHook.Value = previousHook;
            lockedStream?.Dispose();
            if (workspaceRoot is not null && Directory.Exists(workspaceRoot))
            {
                try { Directory.Delete(workspaceRoot, recursive: true); } catch { }
            }
            if (Directory.Exists(tempOut))
            {
                try { Directory.Delete(tempOut, recursive: true); } catch { }
            }
        }
    }
}

// ==================== Merged from Media/WorkspaceCreationResultTests.cs ====================

public sealed class WorkspaceCreationResultTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("parent-file")]
    [InlineData("denied")]
    [InlineData("cancelled")]
    public void CreationReturnsExternalFailureAndKeepsExistingObjects(string condition)
    {
        using var fixture = new TestFixtureWorkspace();
        string parent = Path.Combine(fixture.RootDirectory, "private-parent");
        string? originalAcl = null;
        if (condition == "parent-file") File.WriteAllText(parent, "foreign bytes");
        else Directory.CreateDirectory(parent);
        if (condition == "denied")
        {
            var directory = new DirectoryInfo(parent);
            var acl = directory.GetAccessControl(AccessControlSections.Access);
            originalAcl = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
                FileSystemRights.CreateDirectories, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
            directory.SetAccessControl(acl);
        }
        using var cancellation = new CancellationTokenSource(); if (condition == "cancelled") cancellation.Cancel();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        MediaWorkspace.CreationAttempt attempt;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try { attempt = MediaWorkspace.TryCreate(cancellation.Token, parent); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
            Assert.Empty(events);
            if (condition == "valid")
            {
                Assert.Null(attempt.Failure);
                string path = attempt.Workspace!.RootDirectory;
                Assert.True(Directory.Exists(path));
                attempt.Workspace.Dispose();
                Assert.False(Directory.Exists(path));
            }
            else
            {
                Assert.NotNull(attempt.Failure); Assert.Null(attempt.Workspace);
                if (condition == "parent-file") Assert.Equal("foreign bytes", File.ReadAllText(parent));
                else Assert.Empty(Directory.GetFileSystemEntries(parent));
            }
        }
        finally
        {
            if (originalAcl is not null)
            {
                var acl = new DirectorySecurity(); acl.SetSecurityDescriptorSddlForm(originalAcl, AccessControlSections.Access);
                new DirectoryInfo(parent).SetAccessControl(acl);
            }
        }
    }
}

// ==================== Merged from Media/P7R2WorkspaceHandoffTests.cs ====================

public sealed class P7R2WorkspaceHandoffTests
{
    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("Category", "FaultInjection")]
    public async Task ManagedHandoffPreparationFailure_RollsBackNativeObjectsAndRetiresExactWorkspaceReceipts()
    {
        string source = TestSampleResolver.ResolveSample("oppo.jpg");
        string sourceHash = Hash(source);
        WindowsFileIdentity sourceIdentity = WindowsFileIdentity.Capture(source);
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        using var inspected = await new SourceInspector().InspectWithPlanAsync(source);
        string[] producedPaths = [];
        WindowsFileIdentity[] producedIdentities = [];
        bool preparationReached = false;
        var injectedFailure = new OutOfMemoryException("R2 synthetic managed handoff preparation allocation failure.");
        Exception? observedFailure = null;
        Action? previousHook = SourceExtractor.BeforeCleanupPlanIssueTestHook.Value;
        try
        {
            SourceExtractor.BeforeCleanupPlanIssueTestHook.Value = () =>
            {
                preparationReached = true;
                producedPaths = Directory.GetFiles(root);
                Assert.NotEmpty(producedPaths);
                producedIdentities = producedPaths.Select(WindowsFileIdentity.Capture).ToArray();
                for (int i = 0; i < producedPaths.Length; i++)
                    Assert.True(workspace.HasRegisteredFile(producedPaths[i], producedIdentities[i]));
                throw injectedFailure;
            };

            observedFailure = await Record.ExceptionAsync(() => new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan, source, null, workspace));
            Assert.Same(injectedFailure, observedFailure);
            Assert.True(preparationReached);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
            for (int i = 0; i < producedPaths.Length; i++)
                Assert.False(workspace.HasRegisteredFile(producedPaths[i], producedIdentities[i]));
            Assert.Equal(sourceHash, Hash(source));
            Assert.Equal(sourceIdentity, WindowsFileIdentity.Capture(source));

            // Keep the caller's inspected plan alive here: successful cleanup
            // must follow the rollback proof, not deferred context destruction.
            workspace.Dispose();
            Assert.False(Directory.Exists(root));
        }
        finally
        {
            SourceExtractor.BeforeCleanupPlanIssueTestHook.Value = previousHook;
            string evidenceRoot = Environment.GetEnvironmentVariable("LPB_R2_EVIDENCE")
                ?? throw new InvalidOperationException("LPB_R2_EVIDENCE is required.");
            Directory.CreateDirectory(evidenceRoot);
            using (var output = new FileStream(Path.Combine(evidenceRoot, "workspace-managed-handoff-preparation-failure.json"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                JsonSerializer.Serialize(output, new
                {
                    category = "FaultInjection / real Native extraction and filesystem rollback",
                    injectedFailure = injectedFailure.Message,
                    observedFailure = observedFailure?.GetType().FullName,
                    preparationReached, producedPaths, producedIdentities,
                    sourceBefore = new { sha256 = sourceHash, identity = sourceIdentity },
                    sourceAfter = new { sha256 = Hash(source), identity = WindowsFileIdentity.Capture(source) },
                    rootAbsentAfterExplicitDispose = !Directory.Exists(root)
                }, new JsonSerializerOptions { WriteIndented = true });
                output.Flush(flushToDisk: true);
            }
            if (Directory.Exists(root)) workspace.Dispose();
        }
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}

// ==================== Merged from Media/P7R2WorkspaceOwnershipTests.cs ====================

public sealed class P7R2WorkspaceOwnershipTests
{
    private static readonly byte[] RegisteredFixtureBytes = [0x52, 0x32, 0x2D, 0x4F, 0x57, 0x4E, 0x45, 0x52];
    private static readonly byte[] ForeignFixtureBytes = [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E];

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "RealSamples")]
    public async Task ProductionInspectorExtractorCleaner_RegistersReceiptsAndDisposesWorkspaceExactly()
    {
        string imageSource = TestSampleResolver.ResolveSample("苹果双文件.HEIC");
        string videoSource = TestSampleResolver.ResolveSample("苹果双文件.MOV");
        FileEvidence[] sourceBefore = [CaptureFile(imageSource), CaptureFile(videoSource)];
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        InspectedSource? inspected = null;
        CleanupPlan? cleanupPlan = null;
        ExtractedMediaBundle? extracted = null;
        ProtocolCleanResult? cleanResult = null;
        FileEvidence[] ownedOutputsBeforeDispose = [];
        bool primaryReceiptPresent = false;
        bool videoReceiptPresent = false;
        bool cleanImageReceiptPresent = false;
        bool cleanVideoReceiptPresent = false;
        bool rootAbsentAfterDispose = false;
        FileEvidence[] sourceAfter = [];
        Exception? failure = null;

        try
        {
            inspected = await new SourceInspector().InspectWithPlanAsync(imageSource, videoSource);
            extracted = await new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                imageSource,
                videoSource,
                workspace);

            Assert.Equal(SourceProtocol.AppleLivePhoto, extracted.SourceFacts.Protocol);
            Assert.NotNull(extracted.MotionVideo);
            Assert.NotNull(extracted.CleanupPlan);
            cleanupPlan = extracted.CleanupPlan;

            ProtocolCleanResult result = await new SourceProtocolCleaner().CleanAsync(
                new ProtocolCleanRequest
                {
                    ExtractedBundle = extracted,
                    CleanupPlan = cleanupPlan,
                    PreservationPolicy = PreservationPolicy.BestEffort
                },
                workspace);
            cleanResult = result;
            Assert.True(result.Success, result.ErrorMessage);
            Assert.NotNull(result.CleanedImage);
            Assert.NotNull(result.CleanedVideo);
            MediaArtifact cleanedImage = result.CleanedImage!;
            MediaArtifact cleanedVideo = result.CleanedVideo!;

            primaryReceiptPresent = workspace.HasRegisteredFile(
                extracted.PrimaryImage.Path,
                extracted.PrimaryImage.FileIdentity!);
            videoReceiptPresent = workspace.HasRegisteredFile(
                extracted.MotionVideo!.Path,
                extracted.MotionVideo.FileIdentity!);
            WindowsFileIdentity? cleanImageIdentity = cleanedImage.FileIdentity;
            WindowsFileIdentity? cleanVideoIdentity = cleanedVideo.FileIdentity;
            cleanImageReceiptPresent = cleanImageIdentity is not null &&
                workspace.HasRegisteredFile(cleanedImage.Path, cleanImageIdentity);
            cleanVideoReceiptPresent = cleanVideoIdentity is not null &&
                workspace.HasRegisteredFile(cleanedVideo.Path, cleanVideoIdentity);

            Assert.True(primaryReceiptPresent, "The extracted primary image must retain its producer-issued workspace receipt.");
            Assert.True(videoReceiptPresent, "The extracted motion video must retain its producer-issued workspace receipt.");
            Assert.True(cleanImageReceiptPresent, "The cleaned image must be registered from the exact publication receipt.");
            Assert.True(cleanVideoReceiptPresent, "The cleaned video must be registered from the exact publication receipt.");

            ownedOutputsBeforeDispose = SnapshotFiles(root);
            Assert.NotEmpty(ownedOutputsBeforeDispose);

            cleanupPlan.Dispose();
            cleanupPlan = null;
            inspected.Dispose();
            inspected = null;
            workspace.Dispose();
            rootAbsentAfterDispose = !Directory.Exists(root);
            Assert.True(rootAbsentAfterDispose, "Disposing a workspace with known production receipts must remove its root.");
            Assert.All(ownedOutputsBeforeDispose, output =>
                Assert.False(File.Exists(output.Path), $"Workspace disposal left registered output '{output.Path}' behind."));
            sourceAfter = [CaptureFile(imageSource), CaptureFile(videoSource)];
            Assert.Equal(sourceBefore, sourceAfter);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            cleanupPlan?.Dispose();
            inspected?.Dispose();
            if (Directory.Exists(root))
            {
                try { workspace.Dispose(); }
                catch (Exception exception) { failure ??= exception; }
            }

            sourceAfter = sourceAfter.Length == 0
                ? [CaptureFile(imageSource), CaptureFile(videoSource)]
                : sourceAfter;
            WriteEvidence("workspace-production-receipts-dispose", new
            {
                category = "RealSamples",
                authorityChain = "SourceInspector.InspectWithPlanAsync -> SourceExtractor.ExtractAsync -> SourceProtocolCleaner.CleanAsync",
                sources = new { before = sourceBefore, after = sourceAfter },
                protocol = extracted?.SourceFacts.Protocol.ToString(),
                extractedArtifacts = extracted is null ? null : new
                {
                    image = extracted.PrimaryImage.Path,
                    imageIdentity = extracted.PrimaryImage.FileIdentity,
                    video = extracted.MotionVideo?.Path,
                    videoIdentity = extracted.MotionVideo?.FileIdentity
                },
                cleanArtifacts = cleanResult is null ? null : new
                {
                    success = cleanResult.Success,
                    image = cleanResult.CleanedImage?.Path,
                    imageIdentity = cleanResult.CleanedImage?.FileIdentity,
                    video = cleanResult.CleanedVideo?.Path,
                    videoIdentity = cleanResult.CleanedVideo?.FileIdentity
                },
                receipts = new { primaryReceiptPresent, videoReceiptPresent, cleanImageReceiptPresent, cleanVideoReceiptPresent },
                ownedOutputsBeforeDispose,
                root,
                rootAbsentAfterDispose = rootAbsentAfterDispose || !Directory.Exists(root),
                failure = FailureEvidence(failure)
            });
        }
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "RealFilesystem")]
    public void WorkspaceRootPin_BlocksRenameWhileWorkspaceIsLive()
    {
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        string moved = root + ".rename-probe";
        WindowsFileIdentity rootBefore = CaptureDirectory(root);
        Exception? renameFailure = null;
        Exception? disposeFailure = null;
        WindowsFileIdentity? rootAfterAttempt = null;

        try
        {
            renameFailure = Record.Exception(() => Directory.Move(root, moved));
            rootAfterAttempt = Directory.Exists(root) ? CaptureDirectory(root) : null;

            Assert.NotNull(renameFailure);
            Assert.True(renameFailure is IOException or UnauthorizedAccessException, renameFailure.ToString());
            Assert.True(rootAfterAttempt is not null && rootBefore == rootAfterAttempt,
                "A rejected rename must leave the same workspace root object at the registered path.");
            Assert.False(Directory.Exists(moved));

            int nativeError = NativeError(renameFailure);
            Assert.True(nativeError is 5 or 32,
                $"Expected access-denied/sharing-violation from the live root pin; native error was {nativeError}.");
        }
        finally
        {
            // If the pin did not block the operation, restore the exact root
            // name before disposing so this probe cannot orphan its workspace.
            if (Directory.Exists(moved) && !Directory.Exists(root))
                Directory.Move(moved, root);
            try { workspace.Dispose(); }
            catch (Exception exception) { disposeFailure = exception; }
            WriteEvidence("workspace-root-pin-rename", new
            {
                category = "RealFilesystem",
                root,
                moved,
                rootBefore,
                rootAfterAttempt,
                renameOutcome = renameFailure is null ? "Renamed" : "Rejected",
                renameFailure = FailureEvidence(renameFailure),
                nativeError = renameFailure is null ? (int?)null : NativeError(renameFailure),
                disposeFailure = FailureEvidence(disposeFailure),
                rootAbsentAfterDispose = !Directory.Exists(root)
            });
        }

        Assert.Null(disposeFailure);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "SyntheticFilesystem")]
    public void Dispose_RootRenamedAndForeignReplacementInstalled_FailsClosedAndCanRetry()
    {
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        string relocatedOriginal = root + ".relocated-owned";
        string sentinelPath = Path.Combine(root, "foreign-root-sentinel.bin");
        WindowsFileIdentity originalRootIdentity = CaptureDirectory(root);
        FileEvidence? foreignSentinel = null;
        WindowsFileIdentity? replacementRootIdentity = null;
        bool hookReached = false;
        Exception? firstDisposeFailure = null;
        Exception? recoveryFailure = null;
        bool retrySucceeded = false;
        bool originalRootRetainedAfterFailure = false;
        bool foreignRootRetainedAfterFailure = false;
        bool foreignSentinelRetainedAfterFailure = false;
        AsyncLocal<Action<MediaWorkspaceCleanupStage, string>?> hook = MediaWorkspace.TestCleanupHook;
        Action<MediaWorkspaceCleanupStage, string>? previousHook = hook.Value;

        hook.Value = (stage, hookRoot) =>
        {
            if (stage != MediaWorkspaceCleanupStage.PinReleasedBeforeCleanupLease ||
                !string.Equals(Path.GetFullPath(hookRoot), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) ||
                hookReached)
                return;

            hookReached = true;
            Directory.Move(root, relocatedOriginal);
            Directory.CreateDirectory(root);
            replacementRootIdentity = CaptureDirectory(root);
            foreignSentinel = CreateUnregisteredFile(sentinelPath, ForeignFixtureBytes);
        };

        try
        {
            firstDisposeFailure = Record.Exception(workspace.Dispose);

            Assert.True(hookReached, "Dispose did not reach the pin-release/cleanup-lease seam.");
            Assert.IsType<IOException>(firstDisposeFailure);
            Assert.StartsWith("[CleanupFailed]", firstDisposeFailure!.Message, StringComparison.Ordinal);
            Assert.NotNull(foreignSentinel);
            Assert.NotNull(replacementRootIdentity);
            Assert.NotEqual(originalRootIdentity, replacementRootIdentity);
            Assert.True(Directory.Exists(root));
            Assert.True(Directory.Exists(relocatedOriginal));
            Assert.Equal(originalRootIdentity, CaptureDirectory(relocatedOriginal));
            Assert.Equal(replacementRootIdentity!, CaptureDirectory(root));
            Assert.Equal(foreignSentinel!, CaptureFile(sentinelPath));
            originalRootRetainedAfterFailure = true;
            foreignRootRetainedAfterFailure = true;
            foreignSentinelRetainedAfterFailure = true;

            hook.Value = previousHook;
            DeleteExactFile(foreignSentinel!, root);
            Assert.Equal(replacementRootIdentity!, CaptureDirectory(root));
            DeleteExactEmptyDirectory(root, replacementRootIdentity!, Path.GetDirectoryName(root)!);
            Directory.Move(relocatedOriginal, root);
            Assert.Equal(originalRootIdentity, CaptureDirectory(root));

            workspace.Dispose();
            retrySucceeded = !Directory.Exists(root);
            Assert.True(retrySucceeded, "Restoring the original root namespace must allow exact cleanup retry.");
        }
        catch (Exception exception)
        {
            recoveryFailure = exception;
            throw;
        }
        finally
        {
            hook.Value = previousHook;
            if (File.Exists(sentinelPath) && foreignSentinel is not null)
            {
                try
                {
                    if (CaptureFile(sentinelPath).Identity == foreignSentinel.Identity)
                        DeleteExactFile(foreignSentinel, root);
                }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            if (Directory.Exists(root) && replacementRootIdentity is not null)
            {
                try
                {
                    if (CaptureDirectory(root) == replacementRootIdentity && !Directory.EnumerateFileSystemEntries(root).Any())
                        DeleteExactEmptyDirectory(root, replacementRootIdentity, Path.GetDirectoryName(root)!);
                }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            if (Directory.Exists(relocatedOriginal) && !Directory.Exists(root))
            {
                try
                {
                    if (CaptureDirectory(relocatedOriginal) == originalRootIdentity)
                        Directory.Move(relocatedOriginal, root);
                }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            if (Directory.Exists(root))
            {
                try { workspace.Dispose(); }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }

            WriteEvidence("workspace-root-replacement-cleanup", new
            {
                category = "SyntheticFilesystem",
                root,
                relocatedOriginal,
                hookReached,
                cleanupStage = MediaWorkspaceCleanupStage.PinReleasedBeforeCleanupLease.ToString(),
                originalRootIdentity,
                replacementRootIdentity,
                foreignSentinel,
                actualOutcome = firstDisposeFailure is null ? "ReturnedSuccess" : firstDisposeFailure.GetType().Name,
                firstDisposeFailure = FailureEvidence(firstDisposeFailure),
                originalRootRetainedAfterFailure,
                foreignRootRetainedAfterFailure,
                foreignSentinelRetainedAfterFailure,
                retrySucceeded,
                recoveryFailure = FailureEvidence(recoveryFailure),
                rootAbsentAtEvidence = !Directory.Exists(root)
            });
        }
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "SyntheticFilesystem")]
    public void Dispose_RegisteredChildReplacedAtSamePath_PreservesBothObjectsAndCanRetry()
    {
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        string ownedPath = Path.Combine(root, "registered-owned.bin");
        string relocatedOwnedPath = root + ".registered-owned-relocated.bin";
        FileEvidence owned = CreateRegisteredFile(workspace, ownedPath, RegisteredFixtureBytes, "R2 registered child fixture");
        FileEvidence? foreign = null;
        Exception? firstDisposeFailure = null;
        Exception? recoveryFailure = null;
        bool retrySucceeded = false;
        bool originalOwnerRetainedAfterFailure = false;
        bool foreignRetainedAfterFailure = false;
        bool expectedIdentityRetainedAfterFailure = false;

        try
        {
            Assert.False(File.Exists(relocatedOwnedPath));
            File.Move(ownedPath, relocatedOwnedPath);
            foreign = CreateUnregisteredFile(ownedPath, ForeignFixtureBytes);
            firstDisposeFailure = Record.Exception(workspace.Dispose);

            Assert.IsType<IOException>(firstDisposeFailure);
            Assert.StartsWith("[CleanupFailed]", firstDisposeFailure!.Message, StringComparison.Ordinal);
            expectedIdentityRetainedAfterFailure = workspace.HasRegisteredFile(ownedPath, owned.Identity);
            Assert.True(expectedIdentityRetainedAfterFailure,
                "The ledger must keep the original expected identity after a same-path foreign replacement.");
            Assert.Equal(owned with { Path = relocatedOwnedPath }, CaptureFile(relocatedOwnedPath));
            Assert.Equal(foreign, CaptureFile(ownedPath));
            originalOwnerRetainedAfterFailure = true;
            foreignRetainedAfterFailure = true;

            DeleteExactFile(foreign, root);
            File.Move(relocatedOwnedPath, ownedPath);
            Assert.Equal(owned, CaptureFile(ownedPath));
            workspace.Dispose();
            retrySucceeded = !Directory.Exists(root);
            Assert.True(retrySucceeded, "Restoring the registered object's path must allow a bounded cleanup retry.");
        }
        catch (Exception exception)
        {
            recoveryFailure = exception;
            throw;
        }
        finally
        {
            if (foreign is not null && File.Exists(ownedPath))
            {
                try
                {
                    if (CaptureFile(ownedPath).Identity == foreign.Identity)
                        DeleteExactFile(foreign, root);
                }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            if (File.Exists(relocatedOwnedPath) && !File.Exists(ownedPath))
            {
                try
                {
                    if (CaptureFile(relocatedOwnedPath).Identity == owned.Identity)
                        File.Move(relocatedOwnedPath, ownedPath);
                }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            if (Directory.Exists(root))
            {
                try { workspace.Dispose(); }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }

            WriteEvidence("workspace-registered-child-replacement", new
            {
                category = "SyntheticFilesystem",
                root,
                owned,
                relocatedOwnedPath,
                foreign,
                actualOutcome = firstDisposeFailure is null ? "ReturnedSuccess" : firstDisposeFailure.GetType().Name,
                firstDisposeFailure = FailureEvidence(firstDisposeFailure),
                originalOwnerRetainedAfterFailure,
                foreignRetainedAfterFailure,
                expectedIdentityRetainedAfterFailure,
                retrySucceeded,
                recoveryFailure = FailureEvidence(recoveryFailure),
                rootAbsentAtEvidence = !Directory.Exists(root)
            });
        }
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "SyntheticFilesystem")]
    public void Dispose_UnknownForeignDirectory_FailsWithoutRecursiveDeleteAndCanRetry()
    {
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        string foreignDirectory = Path.Combine(root, "unknown-foreign-child");
        string sentinelPath = Path.Combine(foreignDirectory, "sentinel.bin");
        Directory.CreateDirectory(foreignDirectory);
        WindowsFileIdentity directoryIdentity = CaptureDirectory(foreignDirectory);
        FileEvidence sentinel = CreateUnregisteredFile(sentinelPath, ForeignFixtureBytes);
        Exception? firstDisposeFailure = null;
        Exception? recoveryFailure = null;
        bool retrySucceeded = false;
        bool directoryRetainedAfterFailure = false;
        bool sentinelRetainedAfterFailure = false;

        try
        {
            firstDisposeFailure = Record.Exception(workspace.Dispose);
            Assert.IsType<IOException>(firstDisposeFailure);
            Assert.StartsWith("[CleanupFailed]", firstDisposeFailure!.Message, StringComparison.Ordinal);
            Assert.Equal(directoryIdentity, CaptureDirectory(foreignDirectory));
            Assert.Equal(sentinel, CaptureFile(sentinelPath));
            directoryRetainedAfterFailure = true;
            sentinelRetainedAfterFailure = true;

            DeleteExactFile(sentinel, root);
            Assert.Equal(directoryIdentity, CaptureDirectory(foreignDirectory));
            DeleteExactEmptyDirectory(foreignDirectory, directoryIdentity, root);
            workspace.Dispose();
            retrySucceeded = !Directory.Exists(root);
            Assert.True(retrySucceeded);
        }
        catch (Exception exception)
        {
            recoveryFailure = exception;
            throw;
        }
        finally
        {
            if (File.Exists(sentinelPath))
            {
                try
                {
                    if (CaptureFile(sentinelPath) == sentinel)
                        DeleteExactFile(sentinel, root);
                }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            if (Directory.Exists(foreignDirectory))
            {
                try
                {
                    if (CaptureDirectory(foreignDirectory) == directoryIdentity && !Directory.EnumerateFileSystemEntries(foreignDirectory).Any())
                        DeleteExactEmptyDirectory(foreignDirectory, directoryIdentity, root);
                }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            if (Directory.Exists(root))
            {
                try { workspace.Dispose(); }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }

            WriteEvidence("workspace-unknown-directory", new
            {
                category = "SyntheticFilesystem",
                root,
                foreignDirectory,
                directoryIdentity,
                sentinel,
                actualOutcome = firstDisposeFailure is null ? "ReturnedSuccess" : firstDisposeFailure.GetType().Name,
                firstDisposeFailure = FailureEvidence(firstDisposeFailure),
                directoryRetainedAfterFailure,
                sentinelRetainedAfterFailure,
                retrySucceeded,
                recoveryFailure = FailureEvidence(recoveryFailure),
                rootAbsentAtEvidence = !Directory.Exists(root)
            });
        }
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "RealFilesystem")]
    public void Dispose_RegisteredChildWithRealShareLock_FailsAndRetryRemovesExactObject()
    {
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        string path = Path.Combine(root, "registered-sharelock.bin");
        FileEvidence owned = CreateRegisteredFile(workspace, path, RegisteredFixtureBytes, "R2 share-lock fixture");
        FileStream? shareLock = null;
        Exception? firstDisposeFailure = null;
        Exception? recoveryFailure = null;
        bool retrySucceeded = false;
        bool sameIdentityAndBytesAfterFailure = false;
        bool expectedIdentityRetainedAfterFailure = false;

        try
        {
            shareLock = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            firstDisposeFailure = Record.Exception(workspace.Dispose);
            Assert.IsType<IOException>(firstDisposeFailure);
            Assert.StartsWith("[CleanupFailed]", firstDisposeFailure!.Message, StringComparison.Ordinal);
            sameIdentityAndBytesAfterFailure = CaptureFile(path) == owned;
            expectedIdentityRetainedAfterFailure = workspace.HasRegisteredFile(path, owned.Identity);
            Assert.True(sameIdentityAndBytesAfterFailure);
            Assert.True(expectedIdentityRetainedAfterFailure);

            shareLock.Dispose();
            shareLock = null;
            workspace.Dispose();
            retrySucceeded = !Directory.Exists(root);
            Assert.True(retrySucceeded, "Releasing the actual Windows share-lock must make the retained exact-owner retry succeed.");
        }
        catch (Exception exception)
        {
            recoveryFailure = exception;
            throw;
        }
        finally
        {
            shareLock?.Dispose();
            if (Directory.Exists(root))
            {
                try { workspace.Dispose(); }
                catch (Exception exception) { recoveryFailure ??= exception; }
            }
            WriteEvidence("workspace-registered-child-sharelock", new
            {
                category = "RealFilesystem / Windows share-mode exclusion",
                root,
                owned,
                shareLockDeniedDeleteAndRename = true,
                actualOutcome = firstDisposeFailure is null ? "ReturnedSuccess" : firstDisposeFailure.GetType().Name,
                firstDisposeFailure = FailureEvidence(firstDisposeFailure),
                sameIdentityAndBytesAfterFailure,
                expectedIdentityRetainedAfterFailure,
                retrySucceeded,
                recoveryFailure = FailureEvidence(recoveryFailure),
                rootAbsentAtEvidence = !Directory.Exists(root)
            });
        }
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "SyntheticFilesystem")]
    public async Task SinglePublisher_ExistingForeignTargetCannotBeClaimed_RejectsBeforeMutation()
    {
        var workspace = new MediaWorkspace();
        string root = workspace.RootDirectory;
        string target = Path.Combine(root, "foreign-overwrite-target.bin");
        FileEvidence original = CreateUnregisteredFile(target, ForeignFixtureBytes);
        bool targetMutationReached = false;
        Exception? failure = null;
        Exception? cleanupFailure = null;
        FileEvidence? afterRollback = null;
        bool ledgerClaimsForeignObjectAfterRollback = false;
        string[] residualPathsAfterRollback = [];

        Task OnPublicationTraceAsync(SplitPublicationTraceEvent trace, CancellationToken _)
        {
            if (!targetMutationReached &&
                trace.Boundary == SplitPublicationBoundary.AfterTargetMutation &&
                string.Equals(trace.FinalPath, target, StringComparison.OrdinalIgnoreCase))
            {
                targetMutationReached = true;
            }

            return Task.CompletedTask;
        }

        try
        {
            failure = await Record.ExceptionAsync(() => WindowsSplitOutputPublisher.PublishSingleAsync(
                target,
                overwriteExisting: true,
                async (stream, token) =>
                {
                    await stream.WriteAsync(new byte[] { 0x4E, 0x45, 0x57, 0x2D, 0x42, 0x59, 0x54, 0x45 }, token);
                },
                OnPublicationTraceAsync,
                CancellationToken.None));

            Assert.False(targetMutationReached, "A foreign workspace object must be rejected before the real existing-target mutation boundary.");
            IOException registrationFailure = Assert.IsType<IOException>(failure);
            Assert.Contains("Refusing to claim existing workspace target", registrationFailure.Message, StringComparison.Ordinal);
            afterRollback = CaptureFile(target);
            Assert.Equal(original, afterRollback);
            ledgerClaimsForeignObjectAfterRollback = workspace.HasRegisteredFile(target, original.Identity);
            Assert.False(ledgerClaimsForeignObjectAfterRollback,
                "A failed existing-target publication must not turn a foreign object into a workspace-owned receipt.");
            residualPathsAfterRollback = SnapshotRelativeEntries(root);
            Assert.Equal(new[] { Path.GetFileName(target)! }, residualPathsAfterRollback);
        }
        finally
        {
            if (File.Exists(target))
            {
                try
                {
                    FileEvidence actual = CaptureFile(target);
                    if (actual.Identity == original.Identity && actual != original)
                    {
                        File.WriteAllBytes(target, ForeignFixtureBytes);
                        actual = CaptureFile(target);
                    }
                    if (actual == original)
                        DeleteExactFile(original, root);
                }
                catch (Exception exception) { cleanupFailure = exception; }
            }
            if (Directory.Exists(root))
            {
                try { workspace.Dispose(); }
                catch (Exception exception) { cleanupFailure ??= exception; }
            }
            WriteEvidence("workspace-single-publisher-foreign-rollback", new
            {
                category = "SyntheticFilesystem",
                operation = "WindowsSplitOutputPublisher.PublishSingleAsync",
                root,
                originalForeignTarget = original,
                targetMutationBoundary = SplitPublicationBoundary.AfterTargetMutation.ToString(),
                targetMutationReached,
                cancellationRequested = false,
                hookThrows = false,
                actualOutcome = failure is IOException ? "ReceiptRegistrationRejectedAndRolledBack" :
                    failure is null ? "ReturnedSuccess" : "UnexpectedException",
                failure = FailureEvidence(failure),
                targetAfterRollback = afterRollback ?? TryCaptureFile(target),
                ledgerClaimsForeignObjectAfterRollback,
                residualPathsAfterRollback,
                cleanupFailure = FailureEvidence(cleanupFailure),
                rootAbsentAtEvidence = !Directory.Exists(root)
            });
        }

        Assert.Null(cleanupFailure);
        Assert.False(Directory.Exists(root));
    }

    private static FileEvidence CreateRegisteredFile(MediaWorkspace workspace, string path, byte[] bytes, string role)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(stream.SafeFileHandle);
        long length = stream.Length;
        stream.Position = 0;
        string sha256 = Convert.ToHexString(SHA256.HashData(stream));
        Assert.True(WorkspaceOwnershipRegistry.RegisterCreatedFile(path, identity, length, sha256, role),
            "A newly created direct child of this live MediaWorkspace must be registered against its creating handle identity.");
        return new FileEvidence(Path.GetFullPath(path), length, sha256, identity);
    }

    private static FileEvidence CreateUnregisteredFile(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(stream.SafeFileHandle);
        long length = stream.Length;
        stream.Position = 0;
        string sha256 = Convert.ToHexString(SHA256.HashData(stream));
        return new FileEvidence(Path.GetFullPath(path), length, sha256, identity);
    }

    private static FileEvidence CaptureFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        WindowsFileIdentity identity = WindowsFileIdentity.Capture(stream.SafeFileHandle);
        long length = stream.Length;
        string sha256 = Convert.ToHexString(SHA256.HashData(stream));
        return new FileEvidence(Path.GetFullPath(path), length, sha256, identity);
    }

    private static FileEvidence[] SnapshotFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Select(CaptureFile)
            .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static FileEvidence? TryCaptureFile(string path) => File.Exists(path) ? CaptureFile(path) : null;

    private static void DeleteExactFile(FileEvidence expected, string volumeProbePath)
    {
        using SafeFileHandle handle = WindowsOwnedFilePublisher.OpenOwnedStagedFile(expected.Path, expected.Identity);
        OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
            handle,
            expected.Identity,
            volumeProbePath,
            out bool dispositionArmed);
        Assert.True(dispositionArmed, "Cleanup of a test-created file must use a real delete disposition on the exact captured object.");
        Assert.True(proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked,
            $"Exact fixture removal was not proven: {proof}.");
        Assert.False(File.Exists(expected.Path));
    }

    private static void DeleteExactEmptyDirectory(string path, WindowsFileIdentity expectedIdentity, string volumeProbePath)
    {
        using SafeFileHandle handle = WindowsOwnedFilePublisher.OpenOwnedDirectory(path);
        WindowsFileIdentity actual = WindowsFileIdentity.Capture(handle);
        Assert.Equal(expectedIdentity, actual);
        OwnedObjectCleanupProof proof = WindowsOwnedFilePublisher.DeleteOwnedObjectWithProof(
            handle,
            expectedIdentity,
            volumeProbePath,
            out bool dispositionArmed);
        Assert.True(dispositionArmed, "Cleanup of a test-created empty directory must use a real exact-object delete disposition.");
        Assert.True(proof is OwnedObjectCleanupProof.Gone or OwnedObjectCleanupProof.Unlinked,
            $"Exact directory fixture removal was not proven: {proof}.");
        Assert.False(Directory.Exists(path));
    }

    private static WindowsFileIdentity CaptureDirectory(string path)
    {
        using SafeFileHandle handle = CreateFileW(
            path,
            0x00000080,
            0x00000007,
            IntPtr.Zero,
            3,
            0x00200000 | 0x02000000,
            IntPtr.Zero);
        if (handle.IsInvalid)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"Could not open directory '{path}' for its identity.");
        return WindowsFileIdentity.Capture(handle);
    }

    private static int NativeError(Exception exception) => exception.HResult & 0xFFFF;

    private static string[] SnapshotRelativeEntries(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetFileName(path)!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static object FailureEvidence(Exception? exception) => exception is null
        ? new { type = (string?)null, message = (string?)null, hresult = (int?)null, innerType = (string?)null, innerMessage = (string?)null }
        : new
        {
            type = exception.GetType().FullName,
            message = exception.Message,
            hresult = exception.HResult,
            innerType = exception.InnerException?.GetType().FullName,
            innerMessage = exception.InnerException?.Message
        };

    private static void WriteEvidence(string name, object evidence)
    {
        string evidenceRoot = Environment.GetEnvironmentVariable("LPB_R2_EVIDENCE")
            ?? throw new InvalidOperationException("LPB_R2_EVIDENCE is required for workspace ownership evidence.");
        if (string.IsNullOrWhiteSpace(evidenceRoot))
            throw new InvalidOperationException("LPB_R2_EVIDENCE is required for workspace ownership evidence.");
        Directory.CreateDirectory(evidenceRoot);
        string path = Path.Combine(evidenceRoot, name + ".json");
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(evidence, new JsonSerializerOptions { WriteIndented = true });
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(json);
        output.Flush(flushToDisk: true);
    }

    private sealed record FileEvidence(string Path, long Bytes, string Sha256, WindowsFileIdentity Identity);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);
}
