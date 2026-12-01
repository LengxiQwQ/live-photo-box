using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/CleanupCompletionTests.cs ====================

public sealed class CleanupCompletionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealHuaweiRepairReleasesOwnLeasesAndReportsOnlyRealCleanupLimitations(bool insertForeignFile)
    {
        using var fixture = new TestFixtureWorkspace();
        string source = TestSampleResolver.ResolveSample("华为Mate80.heic");
        string before = Hash(source);
        string? workspaceRoot = null;
        var previous = MediaWorkspace.TestCleanupHook.Value;
        MediaWorkspace.TestCleanupHook.Value = (_, root) =>
        {
            workspaceRoot = root;
            if (insertForeignFile) File.WriteAllText(Path.Combine(root, "foreign.txt"), "preserve");
        };
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        LivePhotoRepairService.RepairResult result;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try { result = await LivePhotoRepairService.RepairImageFileAsync(source, fixture.RootDirectory, true, false, new RepairOptions(), CancellationToken.None); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
            Assert.Empty(events);
            Assert.Equal(before, Hash(source));
            Assert.NotNull(workspaceRoot);
            Assert.NotNull(result.Image);
            Assert.True(File.Exists(result.Image));
            if (insertForeignFile)
            {
                Assert.Equal("success", result.Status);
                Assert.Null(result.IsolationDirectory);
                Assert.Equal("repaired", Assert.Single(result.PublishedOutputs).Kind);
                Assert.Contains(result.Image!, LivePhotoRepairService.DescribeResult(result));
                Assert.Contains(workspaceRoot!, result.Message);
                Assert.Equal("preserve", File.ReadAllText(Path.Combine(workspaceRoot!, "foreign.txt")));
            }
            else
            {
                Assert.Equal("success", result.Status);
                Assert.Null(result.IsolationDirectory);
                Assert.False(Directory.Exists(workspaceRoot));
            }
        }
        finally { MediaWorkspace.TestCleanupHook.Value = previous; if (insertForeignFile && workspaceRoot is not null) Directory.Delete(workspaceRoot, true); }
    }

    [Theory]
    [InlineData(SplitMediaFormat.KeepSource)]
    [InlineData(SplitMediaFormat.AppleJpegMov)]
    [InlineData(SplitMediaFormat.VivoJpegMp4)]
    public async Task EverySplitReturnReportsCleanupAndActualIsolatedPair(SplitMediaFormat format)
    {
        using var fixture = new TestFixtureWorkspace();
        string source = await CreateSourceAsync(fixture.RootDirectory);
        string sourceHash = Hash(source);
        string output = Path.Combine(fixture.RootDirectory, "split");
        string? retainedRoot = null;
        var previous = MediaWorkspace.TestCleanupHook.Value;
        MediaWorkspace.TestCleanupHook.Value = (_, root) => { retainedRoot = root; File.WriteAllText(Path.Combine(root, "foreign.txt"), "foreign content"); };
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        ProductOperationOutcome outcome;
        try
        {
            AppDomain.CurrentDomain.FirstChanceException += observer;
            try { outcome = await LivePhotoSplitService.SplitWithOutcomeAsync(source, output, format, CancellationToken.None); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
            Assert.Empty(events);
            Assert.Equal(ProductOperationStatus.Success, outcome.Status);
            Assert.Equal(ProductCompletionKind.TargetCompleted, outcome.CompletionKind);
            Assert.NotNull(outcome.SourceActionGuard);
            Assert.Null(outcome.IsolationDirectory);
            Assert.Equal(2, outcome.CommittedOutputs.Count);
            Assert.All(outcome.CommittedOutputs, artifact =>
            {
                Assert.True(File.Exists(artifact.Path));
                Assert.StartsWith(output + Path.DirectorySeparatorChar, artifact.Path, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(artifact.Path, outcome.Details);
            });
            Assert.NotNull(retainedRoot);
            Assert.Contains(retainedRoot!, outcome.Details);
            Assert.Equal("foreign content", File.ReadAllText(Path.Combine(retainedRoot!, "foreign.txt")));
            Assert.Equal(sourceHash, Hash(source));
        }
        finally
        {
            MediaWorkspace.TestCleanupHook.Value = previous;
            if (retainedRoot is not null) Directory.Delete(retainedRoot, true);
        }
    }

    [Fact]
    public async Task OriginalImageResultKeepsBytesAndIncludesCleanupWarning()
    {
        string source = TestSampleResolver.ResolveSample("一加-改了封面照片.jpg");
        string before = Hash(source);
        string? retainedRoot = null;
        var previous = MediaWorkspace.TestCleanupHook.Value;
        MediaWorkspace.TestCleanupHook.Value = (_, root) => { retainedRoot = root; File.WriteAllText(Path.Combine(root, "foreign.txt"), "preserve"); };
        try
        {
            var result = await EditTimingService.TryReadOriginalPhotoBytesAsync(source, CancellationToken.None);
            Assert.Null(result.Failure); Assert.NotEmpty(result.Bytes!);
            Assert.Contains(result.Warnings, warning => warning.Contains(retainedRoot!, StringComparison.Ordinal));
            Assert.Equal(before, Hash(source));
            Assert.Equal("preserve", File.ReadAllText(Path.Combine(retainedRoot!, "foreign.txt")));
        }
        finally { MediaWorkspace.TestCleanupHook.Value = previous; if (retainedRoot is not null) Directory.Delete(retainedRoot, true); }
    }

    [Fact]
    public async Task EarlyRecoveryRetainsItsCompletionTypeAndReportsCleanup()
    {
        using var fixture = new TestFixtureWorkspace();
        // Aligned with BUG-5B-1 fix: oppo.jpg -> JpegMov Strict now succeeds via lossless remux;
        // use 红米老款-GV1.JPG -> VivoLivePhoto Strict which legitimately rejects pre-publication
        // ("preserved primary-padding") so this test preserves its exact early-failure + cleanup-limitation contract.
        string source = TestSampleResolver.ResolveSample("红米老款-GV1.JPG");
        string before = Hash(source);
        string? retainedRoot = null;
        var previous = MediaWorkspace.TestCleanupHook.Value;
        MediaWorkspace.TestCleanupHook.Value = (_, root) => { retainedRoot = root; File.WriteAllText(Path.Combine(root, "foreign.txt"), "preserve"); };
        try
        {
            var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(source, "", "strict", 0,
                new LivePhotoMergeRunOptions { OutputDirectory = fixture.RootDirectory,
                    OutputProfile = OutputProfile.Create(TargetProtocol.VivoLivePhoto, OutputMediaFormat.JpegMp4),
                    StructuredOptions = new() { PreservationPolicy = PreservationPolicy.Strict } }, CancellationToken.None);
            Assert.NotNull(retainedRoot);
            Assert.Equal(ProductOperationStatus.Failed, outcome.Status);
            Assert.Equal(ProductCompletionKind.NoOutput, outcome.CompletionKind);
            Assert.Contains(retainedRoot!, outcome.Details);
            Assert.Null(outcome.SourceActionGuard);
            Assert.Empty(outcome.CommittedOutputs);
            Assert.Equal(before, Hash(source));
        }
        finally { MediaWorkspace.TestCleanupHook.Value = previous; if (retainedRoot is not null) Directory.Delete(retainedRoot, true); }
    }

    private static async Task<string> CreateSourceAsync(string root)
    {
        string image = Path.Combine(root, "image.jpg"), video = Path.Combine(root, "video.mp4");
        File.WriteAllBytes(image, P9TargetTestInputs.Image); File.WriteAllBytes(video, P9TargetTestInputs.Video);
        var outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(image, video, "input", 0,
            new LivePhotoMergeRunOptions { OutputDirectory = Path.Combine(root, "made"), KeyPhotoTimestampUs = 0,
                OutputProfile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4) }, CancellationToken.None);
        Assert.True(outcome.IsSuccess, outcome.Details);
        return Assert.Single(outcome.CommittedOutputs).Path;
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}

// ==================== Merged from Media/CleanupOutputIsolationTests.cs ====================

public sealed class CleanupOutputIsolationTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("collision")]
    [InlineData("cancel-second")]
    [InlineData("foreign-same-bytes")]
    public async Task RelocationMovesOnlyPublishedObjectsAndRollsBackAnInterruptedPair(string scenario)
    {
        using var fixture = new TestFixtureWorkspace();
        using var scope = WorkspaceCleanupScope.Begin();
        string source = Path.Combine(fixture.RootDirectory, "source.jpg");
        File.WriteAllBytes(source, P9TargetTestInputs.Image);
        string sourceHash = Hash(source);
        var outputs = new List<ProductCommittedArtifact>();
        var identities = new List<WindowsFileIdentity>();
        foreach (string name in new[] { "image.jpg", "movie.mp4" })
        {
            string path = Path.Combine(fixture.RootDirectory, "output", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var result = await WindowsSplitOutputPublisher.TryPublishSingleAsync(path, false,
                (stream, token) => Task.FromResult(TransactionStreamWriteAttempt.Write(stream, new byte[] { 1, 3, 5, 7 }, token)), null, CancellationToken.None);
            Assert.Null(result.Failure);
            outputs.Add(new() { Role = name, Path = path, Sha256 = result.Receipt!.Sha256, ByteLength = result.Receipt.ByteLength });
            identities.Add(result.Receipt.FileIdentity);
        }
        string? collision = null;
        string? relocatedOriginal = null;
        using var cancellation = new CancellationTokenSource();
        if (scenario == "foreign-same-bytes")
        {
            relocatedOriginal = outputs[0].Path + ".original";
            File.Move(outputs[0].Path, relocatedOriginal);
            File.WriteAllBytes(outputs[0].Path, [1, 3, 5, 7]);
        }
        CleanupOutputIsolation.BeforeMoveForTests.Value = (index, destination) =>
        {
            if (index != 1) return;
            if (scenario == "collision") { collision = destination; File.WriteAllText(destination, "foreign destination"); }
            if (scenario == "cancel-second") cancellation.Cancel();
        };
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        CleanupOutputIsolation.IsolationAttempt attempt;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try { attempt = await CleanupOutputIsolation.TryIsolateAsync(outputs, [source], Path.Combine(fixture.RootDirectory, "output"), cancellation.Token); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; CleanupOutputIsolation.BeforeMoveForTests.Value = null; }
        Assert.Empty(events);
        Assert.Equal(sourceHash, Hash(source));
        if (scenario == "success")
        {
            Assert.Null(attempt.Failure); Assert.NotNull(attempt.Directory);
            for (int i = 0; i < outputs.Count; i++)
            {
                Assert.False(File.Exists(outputs[i].Path));
                Assert.Equal(identities[i], WindowsFileIdentity.Capture(attempt.Outputs[i].Path));
                Assert.Equal(outputs[i].Sha256, Hash(attempt.Outputs[i].Path));
                Assert.StartsWith(attempt.Directory! + Path.DirectorySeparatorChar, attempt.Outputs[i].Path, StringComparison.OrdinalIgnoreCase);
            }
        }
        else
        {
            Assert.NotNull(attempt.Failure); Assert.Null(attempt.Directory);
            Assert.Equal(outputs.Skip(scenario == "foreign-same-bytes" ? 1 : 0).Select(x => x.Path), attempt.Outputs.Select(x => x.Path));
            Assert.All(outputs, output => Assert.True(File.Exists(output.Path)));
            if (scenario != "foreign-same-bytes")
                for (int i = 0; i < outputs.Count; i++) Assert.Equal(identities[i], WindowsFileIdentity.Capture(outputs[i].Path));
            else
            {
                Assert.Equal(identities[0], WindowsFileIdentity.Capture(relocatedOriginal!));
                Assert.NotEqual(identities[0].FileIndex, WindowsFileIdentity.Capture(outputs[0].Path).FileIndex);
            }
            if (collision is not null) Assert.Equal("foreign destination", File.ReadAllText(collision));
            if (scenario == "cancel-second") Assert.IsAssignableFrom<OperationCanceledException>(attempt.Failure);
        }
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}

// ==================== Merged from Media/PublicationRecoveryResultTests.cs ====================

public sealed class PublicationRecoveryResultTests
{
    [Theory]
    [InlineData("empty")]
    [InlineData("unreadable-seal")]
    [InlineData("active-journal")]
    [InlineData("root-is-file")]
    public async Task UnusableRecoveryStateIsRetainedWithoutExpectedThrows(string condition)
    {
        using var workspace = new TestFixtureWorkspace();
        string root = Path.Combine(workspace.RootDirectory, "recovery");
        string output = Path.Combine(workspace.RootDirectory, "output");
        Directory.CreateDirectory(output);
        if (condition == "root-is-file") File.WriteAllText(root, "foreign bytes");
        else Directory.CreateDirectory(root);
        string journal = Path.Combine(root, "foreign.lpbr");
        if (condition != "root-is-file") File.WriteAllBytes(journal, condition == "empty" ? [] : new byte[32]);
        using var locked = condition == "active-journal" ? File.Open(journal, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        WindowsSplitOutputPublisher.RecoveryRootForTests.Value = root;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            var issues = WindowsSplitOutputPublisher.RecoverPublications(output, throwFailures: false);
            if (condition == "active-journal") Assert.Empty(issues);
            else
            {
                Assert.NotEmpty(issues);
                var attempt = await WindowsSplitOutputPublisher.TryPublishSingleAsync(Path.Combine(output, "result.jpg"), false,
                    (stream, token) => Task.FromResult(TransactionStreamWriteAttempt.Write(stream, new byte[32], token)), null, CancellationToken.None);
                Assert.NotNull(attempt.Failure);
                Assert.Null(attempt.Receipt);
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= observer;
            WindowsSplitOutputPublisher.RecoveryRootForTests.Value = null;
        }
        Assert.Empty(events);
        Assert.Empty(Directory.GetFiles(output));
        if (condition == "root-is-file") Assert.Equal("foreign bytes", File.ReadAllText(root));
        else if (condition != "active-journal") Assert.Equal(condition == "empty" ? [] : new byte[32], File.ReadAllBytes(journal));
    }

    [Fact]
    public async Task ProductCancellationAfterMutationRestoresOriginalObjectsWithoutThrows()
    {
        using var workspace = new TestFixtureWorkspace();
        string root = workspace.RootDirectory;
        string image = Path.Combine(root, "source.jpg"), video = Path.Combine(root, "source.mp4");
        string targetImage = Path.Combine(root, "target.jpg"), targetVideo = Path.Combine(root, "target.mp4");
        File.WriteAllBytes(image, new byte[128]); File.WriteAllBytes(video, new byte[256]);
        byte[] oldImage = [1,2,3,4], oldVideo = [5,6,7,8];
        File.WriteAllBytes(targetImage, oldImage); File.WriteAllBytes(targetVideo, oldVideo);
        var imageIdentity = LivePhotoBox.Media.Models.WindowsFileIdentity.Capture(targetImage);
        var videoIdentity = LivePhotoBox.Media.Models.WindowsFileIdentity.Capture(targetVideo);
        using var cancel = new CancellationTokenSource();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        WindowsSplitOutputPublisher.RecoveryRootForTests.Value = Path.Combine(root, "recovery");
        AppDomain.CurrentDomain.FirstChanceException += observer;
        WindowsSplitOutputPublisher.PublicationAttempt attempt;
        try
        {
            attempt = await WindowsSplitOutputPublisher.TryPublishAsync(image, video, targetImage, targetVideo, true,
                (trace, token) => { if (trace.Boundary == SplitPublicationBoundary.AfterTargetMutation) cancel.Cancel(); return Task.CompletedTask; }, cancel.Token);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; WindowsSplitOutputPublisher.RecoveryRootForTests.Value = null; }
        Assert.IsAssignableFrom<OperationCanceledException>(attempt.Failure);
        Assert.Empty(events);
        Assert.Equal(oldImage, File.ReadAllBytes(targetImage)); Assert.Equal(oldVideo, File.ReadAllBytes(targetVideo));
        Assert.Equal(imageIdentity, LivePhotoBox.Media.Models.WindowsFileIdentity.Capture(targetImage));
        Assert.Equal(videoIdentity, LivePhotoBox.Media.Models.WindowsFileIdentity.Capture(targetVideo));
        Assert.Empty(Directory.GetFiles(root, ".lpb-split-*.tmp"));
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "recovery")));
    }
}

// ==================== Merged from Media/NativeOutputResultTests.cs ====================

public sealed class NativeOutputResultTests
{
    [Theory]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("locked")]
    [InlineData("cancelled")]
    public async Task InspectedSourceBecomesUnavailable_ExtractionReturnsDataWithoutExceptions(string condition)
    {
        using var fixture = new TestFixtureWorkspace();
        using var workspace = new MediaWorkspace();
        string source = Path.Combine(fixture.RootDirectory, "source.jpg");
        File.WriteAllBytes(source, P9TargetTestInputs.Image);
        var inspection = await NativeMediaService.TryInspectMediaWithPlanAsync(source);
        Assert.Null(inspection.Failure);
        using var inspected = inspection.Source!;
        if (condition == "changed") File.AppendAllText(source, "changed after inspection");
        if (condition == "missing") File.Delete(source);
        using var held = condition == "locked" ? File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        using var cancellation = new CancellationTokenSource();
        if (condition == "cancelled") cancellation.Cancel();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        ExtractionProductAttempt attempt;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try { attempt = await new SourceExtractor().TryExtractAsync(inspected.ExtractionPlan, source, null, workspace, cancellation.Token); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.NotNull(attempt.Failure);
        Assert.Null(attempt.Bundle);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReassemblyMissingOrCancelledReturnsDataWithoutFirstChanceEvents(bool cancelled)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "missing.jpg");
        string output = Path.Combine(workspace.RootDirectory, "output.jpg");
        using var cancel = new CancellationTokenSource();
        if (cancelled) cancel.Cancel();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        AppDomain.CurrentDomain.FirstChanceException += observer;
        NativeMediaService.RegisteredOutputAttempt attempt;
        try { attempt = await NativeMediaService.TryReassembleJpegGainMapAsync(source, source, output, new string('0', 64), cancel.Token); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.NotNull(attempt.Failure);
        Assert.Null(attempt.Evidence);
        Assert.False(File.Exists(output));
        if (cancelled) Assert.IsAssignableFrom<OperationCanceledException>(attempt.Failure);
    }

    [Fact]
    public void MissingNativeReceiptCannotAdoptOrAlterExistingFile()
    {
        using var workspace = new TestFixtureWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "foreign.jpg");
        byte[] bytes = [1, 3, 5, 7];
        File.WriteAllBytes(output, bytes);
        using var context = NativeContext.Create(CancellationToken.None);
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        AppDomain.CurrentDomain.FirstChanceException += observer;
        NativeMediaService.RegisteredOutputAttempt attempt;
        try { attempt = NativeMediaService.TryCaptureRegisteredOutputEvidence(context, output, MediaArtifactKind.PrimaryImage); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.NotNull(attempt.Failure);
        Assert.Null(attempt.Evidence);
        Assert.Equal(bytes, File.ReadAllBytes(output));
    }
}
