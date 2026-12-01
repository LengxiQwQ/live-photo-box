using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/P8MergeQueueTests.cs ====================

public sealed class P8MergeQueueTests
{
    [Theory]
    [InlineData(-1L)]
    [InlineData(4294967295L)]
    public async Task InvalidInterval_RejectsBeforeOutputCreation(long milliseconds)
    {
        using var workspace = new TestFixtureWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "not-created");
        using var pause = new ManualResetEventSlim(true);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LivePhotoMergeRunnerService.RunAsync(
            [], Options(output, TimeSpan.FromMilliseconds(milliseconds)), pause, CancellationToken.None, null, null));
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task BatchInterval_DelaysNextBatchStartAndCountsEveryFailureOnce()
    {
        using var workspace = new TestFixtureWorkspace();
        using var pause = new ManualResetEventSlim(true);
        var elapsed = Stopwatch.StartNew();
        var starts = new ConcurrentQueue<(int Index, TimeSpan Elapsed)>();
        var completions = new ConcurrentQueue<(int Index, bool Success, int Count)>();
        TimeSpan interval = TimeSpan.FromMilliseconds(400);
        await LivePhotoMergeRunnerService.RunAsync(MissingTasks(workspace.RootDirectory, 2),
            Options(workspace.RootDirectory, interval), pause, CancellationToken.None,
            task => starts.Enqueue((task.Index, elapsed.Elapsed)),
            (task, success, _, count) => completions.Enqueue((task.Index, success, count)));
        Assert.Equal(new[] { 1, 2 }, starts.Select(row => row.Index));
        // Compare actual callbacks so Native startup time cannot accidentally
        // satisfy the interval. Allow only a small timer/callback observation gap.
        Assert.True(starts.Last().Elapsed - starts.First().Elapsed >= interval - TimeSpan.FromMilliseconds(10));
        Assert.Equal(new[] { 1, 2 }, completions.Select(row => row.Count));
        Assert.All(completions, row => Assert.False(row.Success));
    }

    [Fact]
    public async Task PauseAfterFirstBatch_ResumesWithoutDuplicateCallbacks()
    {
        using var workspace = new TestFixtureWorkspace();
        using var pause = new ManualResetEventSlim(true);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new ConcurrentQueue<int>();
        var completions = new ConcurrentQueue<int>();
        Task run = LivePhotoMergeRunnerService.RunAsync(MissingTasks(workspace.RootDirectory, 2),
            Options(workspace.RootDirectory, TimeSpan.Zero), pause, CancellationToken.None,
            task => starts.Enqueue(task.Index), (_, _, _, count) =>
            {
                completions.Enqueue(count);
                if (count == 1) { pause.Reset(); paused.TrySetResult(); }
            });
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.Equal(new[] { 1 }, starts);
        Assert.Equal(new[] { 1 }, completions);
        pause.Set();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { 1, 2 }, starts);
        Assert.Equal(new[] { 1, 2 }, completions);
    }

    [Fact]
    public async Task CancelDuringInterval_RetiresQueueWithoutStartingNextBatch()
    {
        using var workspace = new TestFixtureWorkspace();
        using var pause = new ManualResetEventSlim(true);
        using var cancellation = new CancellationTokenSource();
        var firstDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = new ConcurrentQueue<int>();
        var completions = new ConcurrentQueue<int>();
        Task run = LivePhotoMergeRunnerService.RunAsync(MissingTasks(workspace.RootDirectory, 2),
            Options(workspace.RootDirectory, TimeSpan.FromSeconds(10)), pause, cancellation.Token,
            task => starts.Enqueue(task.Index), (_, _, _, count) =>
            { completions.Enqueue(count); firstDone.TrySetResult(); });
        await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        await Task.Delay(50);
        Assert.Equal(new[] { 1 }, starts);
        Assert.Equal(new[] { 1 }, completions);
    }

    [Fact]
    public async Task CancelWhileInitiallyPaused_ProducesNoTaskCallbacks()
    {
        using var workspace = new TestFixtureWorkspace();
        using var pause = new ManualResetEventSlim(false);
        using var cancellation = new CancellationTokenSource();
        int starts = 0, completions = 0;
        Task run = LivePhotoMergeRunnerService.RunAsync(MissingTasks(workspace.RootDirectory, 2),
            Options(workspace.RootDirectory, TimeSpan.Zero), pause, cancellation.Token,
            _ => Interlocked.Increment(ref starts), (_, _, _, _) => Interlocked.Increment(ref completions));
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        pause.Set();
        await Task.Delay(50);
        Assert.Equal(0, starts);
        Assert.Equal(0, completions);
    }

    [Fact]
    public async Task ParallelFailures_CompleteEachTaskOnceWithUniqueProgressCounts()
    {
        using var workspace = new TestFixtureWorkspace();
        using var pause = new ManualResetEventSlim(true);
        var starts = new ConcurrentQueue<int>();
        var completions = new ConcurrentQueue<(int Index, int Count, bool Success)>();
        await LivePhotoMergeRunnerService.RunAsync(MissingTasks(workspace.RootDirectory, 4),
            Options(workspace.RootDirectory, TimeSpan.Zero, parallel: 2), pause, CancellationToken.None,
            task => starts.Enqueue(task.Index),
            (task, success, _, count) => completions.Enqueue((task.Index, count, success)));
        Assert.Equal(new[] { 1, 2, 3, 4 }, starts.Order());
        Assert.Equal(new[] { 1, 2, 3, 4 }, completions.Select(row => row.Index).Order());
        Assert.Equal(new[] { 1, 2, 3, 4 }, completions.Select(row => row.Count).Order());
        Assert.All(completions, row => Assert.False(row.Success));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DerivedRealSamples")]
    public async Task ExplicitOutputPath_UsesOnlyExplicitOverwriteAuthority(bool overwrite)
    {
        string inputs = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT")
            ?? throw new InvalidOperationException("Frozen derived ordinary media inputs are required.");
        using var workspace = new TestFixtureWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "foreign.jpg");
        byte[] foreign = [0x50, 0x38, 0x2D, 0x66, 0x6F, 0x72, 0x65, 0x69, 0x67, 0x6E];
        await File.WriteAllBytesAsync(output, foreign);
        var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            Path.Combine(inputs, "image.jpg"), Path.Combine(inputs, "video.mp4"), "authority", 1,
            new LivePhotoMergeRunOptions { OutputDirectory = workspace.RootDirectory,
                OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
                OutputFilePath = output, OverwriteExisting = overwrite, KeyPhotoTimestampUs = 0 }, CancellationToken.None);
        Assert.Equal(overwrite, result.IsSuccess);
        byte[] after = await File.ReadAllBytesAsync(output);
        if (overwrite) Assert.True(after.Length > foreign.Length, result.Details);
        else Assert.Equal(foreign, after);
        if (overwrite)
            Assert.Equal(new[] { output }, Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories));
        else
        {
            Assert.Equal(ProductCompletionKind.RecoveredMedia, result.CompletionKind);
            Assert.Equal(2, result.CommittedOutputs.Count);
            Assert.Null(result.SourceActionGuard);
            Assert.NotNull(result.IsolationDirectory);
            Assert.All(result.CommittedOutputs, artifact =>
                Assert.StartsWith(Path.GetFullPath(result.IsolationDirectory!) + Path.DirectorySeparatorChar,
                    Path.GetFullPath(artifact.Path), StringComparison.OrdinalIgnoreCase));
            Assert.Equal(3,Directory.GetFiles(workspace.RootDirectory,"*",SearchOption.AllDirectories).Length);
        }
    }

    private static LivePhotoMergeRunOptions Options(string output, TimeSpan interval, int parallel = 1) => new()
    {
        OutputDirectory = output,
        OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4),
        TaskStartInterval = interval,
        MaxDegreeOfParallelism = parallel
    };

    private static IMergeTaskInfo[] MissingTasks(string root, int count) => Enumerable.Range(1, count)
        .Select(index => (IMergeTaskInfo)new QueueTask(index, Path.Combine(root, $"missing-{index}.jpg"),
            Path.Combine(root, $"missing-{index}.mp4"))).ToArray();

    private sealed record QueueTask(int Index, string ImagePath, string VideoPath) : IMergeTaskInfo
    {
        public string BaseName => $"task-{Index}";
        public ProcessStatus Status { get; set; }
        public string Details { get; set; } = string.Empty;
    }
}

// ==================== Merged from Media/PhoneMediaRecoveryTests.cs ====================

public sealed class PhoneMediaRecoveryTests
{
    private static readonly Lazy<byte[]> s_sampleImage = new(CreateSampleJpeg);
    private static readonly Lazy<byte[]> s_sampleVideo = new(() =>
        File.ReadAllBytes(TestSampleResolver.ResolveSyntheticFixture("bframes-silent-cfr.mp4")));

    private static byte[] CreateSampleJpeg()
    {
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 128, 96);
        var exif = new ImageMagick.ExifProfile();
        exif.SetValue(ImageMagick.ExifTag.Orientation, (ushort)1);
        image.SetProfile(exif);
        image.Orientation = ImageMagick.OrientationType.TopLeft;
        image.Format = ImageMagick.MagickFormat.Jpeg;
        return image.ToByteArray();
    }

    [Fact]
    public async Task UnreadableStillDoesNotHideReadableExplicitMovie()
    {
        using var folder = new TestFixtureWorkspace();
        string image = Path.Combine(folder.RootDirectory, "bad.jpg"), video = Path.Combine(folder.RootDirectory, "good.mp4");
        File.WriteAllBytes(image, new byte[32]);
        File.WriteAllBytes(video, s_sampleVideo.Value);
        byte[] imageHash = SHA256.HashData(File.ReadAllBytes(image)), videoHash = SHA256.HashData(File.ReadAllBytes(video));
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        ProductOperationOutcome result;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(image, video, "recovery", 0,
                new LivePhotoMergeRunOptions { OutputDirectory = Path.Combine(folder.RootDirectory, "output"),
                    OutputProfile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4) }, default);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.Equal(ProductCompletionKind.NoOutput, result.CompletionKind);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Null(result.SourceActionGuard);
        Assert.Empty(result.CommittedOutputs);
        Assert.Equal(imageHash, SHA256.HashData(File.ReadAllBytes(image)));
        Assert.Equal(videoHash, SHA256.HashData(File.ReadAllBytes(video)));
    }

    private sealed record QueueTask(int Index, string ImagePath, string VideoPath) : LivePhotoBox.Models.IMergeTaskInfo
    {
        public string BaseName => "item-" + Index;
        public LivePhotoBox.Models.ProcessStatus Status { get; set; }
        public string Details { get; set; } = string.Empty;
    }

    [Fact]
    public async Task LockedItemDoesNotBlockIndependentPairOrChangeOriginals()
    {
        using var folder = new TestFixtureWorkspace();
        string blocked = Path.Combine(folder.RootDirectory, "blocked.jpg"), good = Path.Combine(folder.RootDirectory, "good.jpg"), video = Path.Combine(folder.RootDirectory, "video.mp4");
        File.WriteAllBytes(blocked, s_sampleImage.Value);
        File.WriteAllBytes(good, s_sampleImage.Value);
        File.WriteAllBytes(video, s_sampleVideo.Value);
        byte[] before = SHA256.HashData(File.ReadAllBytes(good));
        using var locked = new FileStream(blocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var pause = new ManualResetEventSlim(true);
        var outcomes = new Dictionary<int, ProductOperationOutcome>();
        var counts = new List<int>();
        await LivePhotoMergeRunnerService.RunWithOutcomesAsync(
            [new QueueTask(1, blocked, video), new QueueTask(2, good, video)],
            new LivePhotoMergeRunOptions { OutputDirectory = Path.Combine(folder.RootDirectory, "output"),
                OutputProfile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4),
                MaxDegreeOfParallelism = 1, TaskStartInterval = TimeSpan.Zero }, pause, default, null,
            (task, outcome, count) => { outcomes.Add(task.Index, outcome); counts.Add(count); });
        Assert.Equal(ProductCompletionKind.NoOutput, outcomes[1].CompletionKind);
        Assert.Empty(outcomes[1].CommittedOutputs);
        Assert.Contains(outcomes[2].CompletionKind!.Value, new[] { ProductCompletionKind.TargetCompleted, ProductCompletionKind.CompatibleCompleted });
        Assert.Contains(outcomes[2].CommittedOutputs, x => x.Role == "TargetLivePhoto");
        Assert.Equal(new[] { 1, 2 }, counts);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(good)));
    }

    [Fact]
    public async Task MalformedExplicitVideoSavesOriginalsWithoutExpectedException()
    {
        using var folder = new TestFixtureWorkspace();
        string image = Path.Combine(folder.RootDirectory, "input.jpg"), video = Path.Combine(folder.RootDirectory, "input.mov");
        File.WriteAllBytes(image, s_sampleImage.Value);
        File.WriteAllBytes(video, new byte[32]);
        var before = new[] { image, video }.Select(p => SHA256.HashData(File.ReadAllBytes(p))).ToArray();
        var firstChance = new ConcurrentQueue<string>();
        EventHandler<FirstChanceExceptionEventArgs> observe = (_, e) =>
        {
            if (e.Exception.StackTrace?.Contains("LivePhotoBox.", StringComparison.Ordinal) == true)
                firstChance.Enqueue(e.Exception.ToString());
        };
        AppDomain.CurrentDomain.FirstChanceException += observe;
        ProductOperationOutcome result;
        try
        {
            result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(image, video, "input", 0,
                new LivePhotoMergeRunOptions { OutputDirectory = Path.Combine(folder.RootDirectory, "out"),
                    OutputProfile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4) }, default);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observe; }
        Assert.Empty(firstChance);
        Assert.Equal(ProductOperationStatus.Failed, result.Status);
        Assert.Equal(ProductCompletionKind.NoOutput, result.CompletionKind);
        Assert.Empty(result.CommittedOutputs);
        Assert.Null(result.SourceActionGuard);
        Assert.Null(result.IsolationDirectory);
        for (int i = 0; i < 2; i++) Assert.Equal(before[i], SHA256.HashData(File.ReadAllBytes(new[] { image, video }[i])));
    }

    [Fact]
    public async Task MissingSourceReturnsNoOutputWithoutThrowing()
    {
        using var folder = new TestFixtureWorkspace();
        var result = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            Path.Combine(folder.RootDirectory, "absent.jpg"), Path.Combine(folder.RootDirectory, "absent.mov"), "absent", 0,
            new LivePhotoMergeRunOptions { OutputDirectory = Path.Combine(folder.RootDirectory, "out"),
                OutputProfile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4) }, default);
        Assert.Equal(ProductCompletionKind.NoOutput, result.CompletionKind);
        Assert.Empty(result.CommittedOutputs);
    }

    [Fact]
    public async Task UnalignedJpegCanNormalizeWithoutCropping()
    {
        using var folder = new TestFixtureWorkspace();
        string source = Path.Combine(folder.RootDirectory, "unaligned.jpg"), output = Path.Combine(folder.RootDirectory, "normalized.jpg");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 33, 17))
        {
            var exif = new ImageMagick.ExifProfile();
            exif.SetValue(ImageMagick.ExifTag.Orientation, (ushort)6);
            image.SetProfile(exif);
            image.Orientation = ImageMagick.OrientationType.RightTop;
            image.Write(source, ImageMagick.MagickFormat.Jpeg);
        }
        if (File.Exists(output)) File.Delete(output);
        var result = await LivePhotoBox.Interop.NativeMediaService.TransformJpegLosslesslyWithOutputEvidenceAsync(
            source, output, 7, default, allowReencode: true);
        Assert.Equal(LivePhotoBox.Interop.NativeResult.Ok, result.ResultCode);
        Assert.True(result.Reencoded);
        Assert.NotNull(result.OutputEvidence);
        using var actual = new ImageMagick.MagickImage(output);
        Assert.Equal(17u, actual.Width);
        Assert.Equal(33u, actual.Height);
        Assert.Equal((ushort)1, actual.GetExifProfile()!.GetValue(ImageMagick.ExifTag.Orientation)!.Value);
        var repaired = await LivePhotoRepairService.RepairImageFileAsync(source, Path.Combine(folder.RootDirectory, "repair-out"),
            allDevices: true, dryRun: false, new LivePhotoBox.Models.RepairOptions {
                FixImageRotation = true, StripImageThumbnail = false, FixHeicOrientation = false, FixVideoRotation = false }, default);
        Assert.Equal("warning", repaired.Status);
        Assert.Equal("warning", repaired.ImageStatus);
        Assert.NotNull(repaired.Image);
        Assert.NotEqual(Path.Combine(folder.RootDirectory, "repair-out"), Path.GetDirectoryName(repaired.Image!));
        Assert.True(Path.GetFullPath(repaired.Image!).StartsWith(
            Path.GetFullPath(Path.Combine(folder.RootDirectory, "repair-out")) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }
}
