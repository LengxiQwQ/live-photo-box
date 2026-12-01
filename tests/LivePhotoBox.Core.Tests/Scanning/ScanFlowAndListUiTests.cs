using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Collections;
using LivePhotoBox.Controls;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Helpers;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/ScanExpectedResultTests.cs ====================

public sealed class ScanExpectedResultTests
{
    [Theory]
    [InlineData("merge", "cancelled")]
    [InlineData("discovery", "cancelled")]
    [InlineData("merge", "mid-cancel")]
    [InlineData("discovery", "mid-cancel")]
    [InlineData("merge", "missing-directory")]
    [InlineData("discovery", "missing-directory")]
    [InlineData("index", "missing")]
    [InlineData("index", "cancelled")]
    public async Task ExpectedScanOutcomesDoNotRaiseFirstChanceEvents(string route, string condition)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "source.jpg");
        File.WriteAllBytes(source, new byte[32]);
        using var cancellation = new CancellationTokenSource();
        if (condition == "cancelled") cancellation.Cancel();
        var progress = new CallbackProgress<WorkProgressSnapshot>(_ =>
        {
            if (condition == "mid-cancel") cancellation.Cancel();
        });
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        ScanOperationStatus? status = null;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            if (route == "index")
            {
                var result = await new FileIndexService().GetAsync(Path.Combine(workspace.RootDirectory, "missing.jpg"),
                    DiscoveryCapability.AppleId, cancellation.Token);
                if (condition == "cancelled") Assert.Null(result);
                else Assert.Equal(FactState.ReadFailed, result!.State);
            }
            else if (route == "merge")
            {
                var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions {
                    InputDirectory = condition == "missing-directory" ? Path.Combine(workspace.RootDirectory, "missing") : workspace.RootDirectory
                }, cancellation.Token, progress);
                status = result.Status;
                Assert.Empty(result.Pairs);
                if (condition != "missing-directory") { Assert.Empty(result.StandaloneImagePaths); Assert.Empty(result.StandaloneVideoPaths); }
            }
            else
            {
                var result = await LivePhotoDiscoveryService.ScanAsync(condition == "missing-directory"
                    ? Path.Combine(workspace.RootDirectory, "missing") : workspace.RootDirectory,
                    DiscoveryScanMode.All, cancellation.Token, progress);
                status = result.Status;
            }
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        if (route != "index") Assert.Equal(condition == "missing-directory" ? ScanOperationStatus.Failed : ScanOperationStatus.Cancelled, status);
        Assert.Equal(new byte[32], File.ReadAllBytes(source));
    }
}

// ==================== Merged from Media/ScanFlowLifecycleTests.cs ====================

public sealed class ScanFlowLifecycleTests
{
    [Fact]
    public async Task RapidReplacement_ClearsImmediately_DrainsOldRun_AndOnlyLatestStarts()
    {
        var queue = new ScanRequestQueue();
        var rows = new List<string>();
        var history = new List<string>();
        var release = NewSignal();
        ScanRequestQueue.Request? first = null;
        var a = queue.RunAsync(true, rows.Clear, async request =>
        {
            first = request;
            history.Add("A-start");
            rows.Add("A");
            await release.Task;
            if (request.IsCurrent) rows.Add("late-A");
            history.Add("A-end");
        });
        Assert.Equal(new[] { "A" }, rows);
        var b = queue.RunAsync(true, rows.Clear, request => { history.Add("B"); rows.Add("B"); return Task.CompletedTask; });
        Assert.Empty(rows);
        Assert.NotNull(first);
        Assert.True(first.Token.IsCancellationRequested);
        Assert.False(first.IsCurrent);
        var c = queue.RunAsync(true, rows.Clear, request => { history.Add("C"); rows.Add("C"); return Task.CompletedTask; });
        Assert.True(queue.IsBusy);
        Assert.Empty(rows);
        release.SetResult();
        await Task.WhenAll(a, b, c);
        Assert.Equal(new[] { "A-start", "A-end", "C" }, history);
        Assert.Equal(new[] { "C" }, rows);
        Assert.False(queue.IsBusy);
    }

    [Fact]
    public async Task Append_RetainsExistingRows_WhileReplacementDropsQueuedAppends()
    {
        var queue = new ScanRequestQueue();
        var rows = new List<string> { "existing" };
        var release = NewSignal();
        var a = queue.RunAsync(false, () => throw new Exception("append must not reset"), async request =>
        {
            await release.Task;
            if (request.IsCurrent) rows.Add("append-A");
        });
        var b = queue.RunAsync(false, rows.Clear, request => { rows.Add("append-B"); return Task.CompletedTask; });
        Assert.Equal(new[] { "existing" }, rows);
        var replace = queue.RunAsync(true, rows.Clear, request => { rows.Add("replacement"); return Task.CompletedTask; });
        Assert.Empty(rows);
        release.SetResult();
        await Task.WhenAll(a, b, replace);
        Assert.Equal(new[] { "replacement" }, rows);
    }

    [Fact]
    public async Task SequentialAppends_RunInOrderWithoutClearingOrCancellingEachOther()
    {
        var queue = new ScanRequestQueue();
        var rows = new List<string> { "existing" };
        var release = NewSignal();
        var a = queue.RunAsync(false, rows.Clear, async request => { await release.Task; request.Token.ThrowIfCancellationRequested(); rows.Add("A"); });
        var b = queue.RunAsync(false, rows.Clear, request => { rows.Add("B"); return Task.CompletedTask; });
        release.SetResult();
        await Task.WhenAll(a, b);
        Assert.Equal(new[] { "existing", "A", "B" }, rows);
    }

    [Fact]
    public async Task CancelPendingReplacement_DoesNotStartIt_AndRetryCanRun()
    {
        var queue = new ScanRequestQueue();
        var release = NewSignal();
        var history = new List<string>();
        var first = queue.RunAsync(true, history.Clear, async request => await release.Task);
        var pending = queue.RunAsync(true, history.Clear, request => { history.Add("must-not-run"); return Task.CompletedTask; });
        queue.Cancel();
        release.SetResult();
        await Task.WhenAll(first, pending);
        Assert.Empty(history);
        Assert.False(queue.IsBusy);
        await queue.RunAsync(true, history.Clear, request => { history.Add("retry"); return Task.CompletedTask; });
        Assert.Equal(new[] { "retry" }, history);
    }

    [Fact]
    public async Task FailureThenReplacement_StillRunsAndReleasesBusyState()
    {
        var queue = new ScanRequestQueue();
        var failed = queue.RunAsync(true, () => { }, _ => Task.FromException(new IOException("test failure")));
        await Assert.ThrowsAsync<IOException>(() => failed);
        bool ran = false;
        await queue.RunAsync(true, () => { }, _ => { ran = true; return Task.CompletedTask; });
        Assert.True(ran);
        Assert.False(queue.IsBusy);
    }

    [Fact]
    public async Task Invalidate_ClearPreventsCapturedOldCallbackFromRestoringRows()
    {
        var queue = new ScanRequestQueue();
        var rows = new List<string>();
        Action? late = null;
        var release = NewSignal();
        var work = queue.RunAsync(true, rows.Clear, async request =>
        {
            late = () => { if (request.IsCurrent) rows.Add("late"); };
            await release.Task;
        });
        queue.Invalidate();
        rows.Clear();
        late!();
        release.SetResult();
        await work;
        Assert.Empty(rows);
        Assert.False(queue.IsBusy);
    }

    [Fact]
    public void AppendedRows_AreNumberedBeforeObserversReceiveOneBatch()
    {
        var source = new BulkObservableCollection<Row>();
        source.AppendNumberedBatch(new[] { new Row() }, (row, index) => row.Index = index);
        int batches = 0;
        source.CollectionChanged += (_, args) =>
        {
            batches++;
            Assert.Equal(NotifyCollectionChangedAction.Add, args.Action);
            Assert.Equal(128, args.NewItems!.Count);
            var added = args.NewItems.Cast<Row>().ToArray();
            Assert.Equal(Enumerable.Range(2, 128), added.Select(row => row.Index));
        };
        source.AppendNumberedBatch(Enumerable.Range(0, 128).Select(_ => new Row()).ToArray(), (row, index) => row.Index = index);
        Assert.Equal(1, batches);
    }

    [Fact]
    public async Task AppendingSmallTail_DoesNotQueueBatchesForUnchangedPrefix()
    {
        var rows = Enumerable.Range(0, 5000).Select(_ => new object()).ToArray();
        var target = new ObservableCollection<object>(rows);
        var dispatch = new Queue<Action>();
        var updater = new CollectionViewUpdater<object>(target, action => { dispatch.Enqueue(action); return true; });
        var desired = rows.Concat(new[] { new object(), new object(), new object() }).ToArray();
        updater.Request(() => desired);
        dispatch.Dequeue()();
        Assert.True(target.Count > rows.Length); // Old implementation spent this turn on 128 unchanged rows.
        while (dispatch.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(desired, target);
    }

    [Fact]
    public async Task ColumnWork_IsBoundedAndCancellationStopsFurtherMeasurements()
    {
        var dispatch = new Queue<Action>();
        using var cancellation = new CancellationTokenSource();
        int processed = 0;
        var work = UiBatchProcessor.RunAsync(1000, _ => processed++, action => { dispatch.Enqueue(action); return true; }, cancellation.Token);
        dispatch.Dequeue()();
        Assert.InRange(processed, 1, 128);
        int beforeCancel = processed;
        cancellation.Cancel();
        while (dispatch.TryDequeue(out var apply)) apply();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Equal(beforeCancel, processed);
    }

    [Fact]
    public async Task ProductionFilenameScanner_SwitchWhileOldBatchBlocked_OnlyPublishesNewDirectory()
    {
        using var workspace = new TestFixtureWorkspace();
        string oldDirectory = Directory.CreateDirectory(Path.Combine(workspace.RootDirectory, "old")).FullName;
        string newDirectory = Directory.CreateDirectory(Path.Combine(workspace.RootDirectory, "new")).FullName;
        foreach (string directory in new[] { oldDirectory, newDirectory })
            for (int i = 0; i < 3; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(directory, $"image-{i}.jpg"), "attributes only");
                await File.WriteAllTextAsync(Path.Combine(directory, $"image-{i}.mp4"), "attributes only");
            }
        var queue = new ScanRequestQueue();
        var rows = new BulkObservableCollection<Row>();
        var oldBatchReady = NewSignal();
        var releaseOld = NewSignal();
        var first = queue.RunAsync(true, rows.Clear, async request =>
        {
            await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = oldDirectory, Mode = PairingMode.Name },
                request.Token, candidateBatch: async (pairs, token) =>
                {
                    oldBatchReady.SetResult();
                    await releaseOld.Task;
                    if (request.IsCurrent)
                        rows.AppendNumberedBatch(pairs.Select(pair => new Row { Path = pair.ImagePath }).ToArray(), (row, index) => row.Index = index);
                });
        });
        await oldBatchReady.Task;
        var second = queue.RunAsync(true, rows.Clear, async request =>
        {
            var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = newDirectory, Mode = PairingMode.Name },
                request.Token, candidateBatch: (pairs, token) =>
                {
                    if (request.IsCurrent)
                        rows.AppendNumberedBatch(pairs.Select(pair => new Row { Path = pair.ImagePath }).ToArray(), (row, index) => row.Index = index);
                    return Task.CompletedTask;
                });
            Assert.Equal(ScanOperationStatus.Completed, result.Status);
        });
        Assert.Empty(rows);
        releaseOld.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(row => row.Index));
        Assert.All(rows, row => Assert.StartsWith(newDirectory, row.Path, StringComparison.OrdinalIgnoreCase));
        Assert.False(queue.IsBusy);
    }

    [Fact]
    public async Task ManualRescan_RetainsPreviousSnapshotUntilNewSnapshotOverwritesIt()
    {
        using var workspace = new TestFixtureWorkspace();
        for (int i = 0; i < 3; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(workspace.RootDirectory, $"new-{i}.jpg"), "attributes only");
            await File.WriteAllTextAsync(Path.Combine(workspace.RootDirectory, $"new-{i}.mp4"), "attributes only");
        }
        var queue = new ScanRequestQueue();
        var previous = new Row { Index = 1, Path = "previous snapshot" };
        var rows = new BulkObservableCollection<Row> { previous };
        var ready = NewSignal();
        var release = NewSignal();
        int changes = 0;
        rows.CollectionChanged += (_, args) =>
        {
            changes++;
            Assert.Equal(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.Equal(3, rows.Count);
        };
        var scan = queue.RunAsync(true, () => { }, async request =>
        {
            var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
                { InputDirectory = workspace.RootDirectory, Mode = PairingMode.Name }, request.Token);
            ready.SetResult();
            await release.Task;
            if (request.IsCurrent)
                rows.ReplaceRange(result.Pairs.Select((pair, index) => new Row { Index = index + 1, Path = pair.ImagePath }));
        });
        await ready.Task;
        Assert.Same(previous, Assert.Single(rows));
        Assert.Equal(0, changes);
        release.SetResult();
        await scan;
        Assert.Equal(1, changes);
        Assert.DoesNotContain(previous, rows);
        Assert.Equal(new[] { 1, 2, 3 }, rows.Select(row => row.Index));
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Row { public int Index { get; set; } public string Path { get; set; } = ""; }
}

// ==================== Merged from Media/ScanListUpdateTests.cs ====================

public sealed class ScanListUpdateTests
{
    [Fact]
    public async Task CompletedSnapshot_PublishesAllRowsInOneNotification()
    {
        var target = new BulkObservableCollection<object>();
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<object>(target, action => { queue.Enqueue(action); return true; });
        var rows = Enumerable.Range(0, 5000).Select(_ => new object()).ToArray();
        int notifications = 0;
        target.CollectionChanged += (_, args) =>
        {
            notifications++;
            Assert.Equal(NotifyCollectionChangedAction.Reset, args.Action);
            Assert.Equal(5000, target.Count);
        };
        updater.Request(() => rows, publishAtomically: true);
        Assert.Empty(target);
        Assert.False(updater.Completion.IsCompleted);
        queue.Dequeue()();
        await updater.Completion;
        Assert.Empty(queue);
        Assert.Equal(1, notifications);
        Assert.Equal(rows, target);
    }

    [Fact]
    public async Task CompletedSnapshot_ReplacesPendingIncrementalWorkWithoutPartialRows()
    {
        var target = new BulkObservableCollection<int>();
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<int>(target, action => { queue.Enqueue(action); return true; });
        updater.Request(() => Enumerable.Range(0, 3000).ToArray());
        updater.Request(() => [9, 8, 7], publishAtomically: true);
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(new[] { 9, 8, 7 }, target);
    }

    [Fact]
    public async Task ReorderingUniqueRows_NeverTemporarilyDuplicatesTheirIdentity()
    {
        var rows = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
        var target = new ObservableCollection<object>(rows);
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<object>(target, action => { queue.Enqueue(action); return true; });
        target.CollectionChanged += (_, _) => Assert.Equal(target.Count, target.Distinct().Count());
        updater.Request(() => rows.Reverse().ToArray());
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(rows.Reverse(), target);
    }

    [Fact]
    public async Task MixedReorderNewAndFilteredRows_KeepUniqueIdentityAtEveryNotification()
    {
        var rows = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
        var desired = new[] { rows[51], new object(), rows[2], rows[40], rows[1] };
        var target = new ObservableCollection<object>(rows);
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<object>(target, action => { queue.Enqueue(action); return true; });
        target.CollectionChanged += (_, _) => Assert.Equal(target.Count, target.Distinct().Count());
        updater.Request(() => desired);
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(desired, target);
    }

    [Fact]
    public async Task ExplicitDuplicateValues_ArePreservedWhenTheyAreActuallyRequested()
    {
        var target = new ObservableCollection<int>([1, 2]);
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<int>(target, action => { queue.Enqueue(action); return true; });
        updater.Request(() => [2, 1, 2]);
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(new[] { 2, 1, 2 }, target);
    }

    [Fact]
    public async Task ExplicitClear_IsImmediateOneReset_AndOldBatchesCannotRestoreRows()
    {
        var rows = Enumerable.Range(0, 3000).Select(_ => new object()).ToArray();
        var target = new ObservableCollection<object>(rows);
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<object>(target, action => { queue.Enqueue(action); return true; });
        updater.Request(() => rows.Reverse().ToArray());
        queue.Dequeue()();
        Assert.Single(queue);
        int resets = 0, removals = 0;
        target.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Reset) resets++;
            if (args.Action == NotifyCollectionChangedAction.Remove) removals++;
        };
        updater.ClearImmediately();
        Assert.Empty(target);
        Assert.True(updater.Completion.IsCompletedSuccessfully);
        while (queue.TryDequeue(out var apply)) apply();
        Assert.Empty(target);
        Assert.Equal(1, resets);
        Assert.Equal(0, removals);

        updater.Request(() => rows.Take(3).ToArray());
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(rows.Take(3), target);
    }

    [Fact]
    public async Task EmptySnapshot_ClearsOnceRatherThanRemovingEachRow()
    {
        var target = new ObservableCollection<int>(Enumerable.Range(0, 3000));
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<int>(target, action => { queue.Enqueue(action); return true; });
        var notifications = new List<NotifyCollectionChangedAction>();
        target.CollectionChanged += (_, args) => notifications.Add(args.Action);
        updater.Request(() => Array.Empty<int>());
        queue.Dequeue()();
        await updater.Completion;
        Assert.Empty(target);
        Assert.Empty(queue);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Reset }, notifications);
    }

    [Fact]
    public async Task ScanCompletion_WaitsForCollectionSubmissionThenVisibleLayout()
    {
        var submit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var layoutStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var layout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool presentationRequested = false;
        var ready = ScanCompletionSequence.WaitAsync(() => submit.Task, token =>
        {
            presentationRequested = true;
            layoutStarted.SetResult();
            return layout.Task;
        }, CancellationToken.None);
        Assert.False(presentationRequested);
        Assert.False(ready.IsCompleted);
        submit.SetResult();
        await layoutStarted.Task;
        Assert.False(ready.IsCompleted);
        layout.SetResult();
        await ready;
    }

    [Fact]
    public async Task ScanCompletion_CancelledSubmissionCannotReportReady()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool presentationRequested = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScanCompletionSequence.WaitAsync(() => Task.CompletedTask,
            token => { presentationRequested = true; return Task.CompletedTask; }, cancellation.Token));
        Assert.False(presentationRequested);
    }

    [Fact]
    public async Task ScanCompletion_LayoutFailureCannotReportReady()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => ScanCompletionSequence.WaitAsync(() => Task.CompletedTask,
            _ => Task.FromException(new InvalidOperationException("layout failed")), CancellationToken.None));
    }

    [Fact]
    public async Task RepeatSnapshot_KeepsRowsAndProducesNoCollectionNotifications()
    {
        var rows = Enumerable.Range(0, 3000).Select(_ => new object()).ToArray();
        var target = new ObservableCollection<object>();
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<object>(target, action => { queue.Enqueue(action); return true; });
        int notifications = 0;
        target.CollectionChanged += (_, args) => { Assert.NotEqual(NotifyCollectionChangedAction.Reset, args.Action); notifications++; };
        updater.Request(() => rows);
        Assert.False(updater.Completion.IsCompleted);
        Assert.True(queue.TryDequeue(out var first));
        first();
        Assert.InRange(target.Count, 1, 128); // 128 mutations or the 4ms UI budget.
        Assert.False(updater.Completion.IsCompleted);
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(rows.Length, notifications);
        notifications = 0;
        updater.Request(() => rows);
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(0, notifications);
        Assert.Equal(rows, target);
    }

    [Fact]
    public async Task SortingFilteringAndNewRows_NeverClearOrResetTheVisibleList()
    {
        var rows = Enumerable.Range(0, 3000).Select(_ => new object()).ToArray();
        var target = new ObservableCollection<object>(rows);
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<object>(target, action => { queue.Enqueue(action); return true; });
        int minimumCount = target.Count;
        target.CollectionChanged += (_, args) =>
        {
            Assert.NotEqual(NotifyCollectionChangedAction.Reset, args.Action);
            minimumCount = Math.Min(minimumCount, target.Count);
        };
        var desired = rows.Reverse().Skip(500).Concat([new object()]).ToArray();
        updater.Request(() => desired);
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(desired, target);
        Assert.Equal(desired.Length, minimumCount);
    }

    [Fact]
    public async Task FrequentRefreshes_CoalesceProjectionAndSupersedeAlreadyQueuedBatches()
    {
        var target = new ObservableCollection<int>();
        var queue = new Queue<Action>();
        var updater = new CollectionViewUpdater<int>(target, action => { queue.Enqueue(action); return true; });
        int projections = 0;
        for (int i = 0; i < 30; i++) updater.Request(() => { projections++; return Enumerable.Range(0, 1000).ToArray(); });
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal(1, projections);
        Assert.InRange(target.Count, 1, 128);
        updater.Request(() => [9, 8, 7]);
        while (queue.TryDequeue(out var apply)) apply();
        await updater.Completion;
        Assert.Equal(new[] { 9, 8, 7 }, target);
    }

    [Fact]
    public async Task UnavailableDispatcher_DoesNotLeaveCompletionPending()
    {
        var updater = new CollectionViewUpdater<int>(new(), _ => false);
        updater.Request(() => [1]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => updater.Completion);
    }

    [Fact]
    public void UnchangedSourceSnapshot_DoesNotResetSubscribers()
    {
        var rows = Enumerable.Range(0, 3000).Select(_ => new object()).ToArray();
        var target = new BulkObservableCollection<object>();
        target.ReplaceRange(rows);
        int resets = 0;
        target.CollectionChanged += (_, _) => resets++;
        target.ReplaceRangeIfChanged(rows);
        target.ReplaceRangeIfChanged(target);
        Assert.Equal(0, resets);
        target.ReplaceRangeIfChanged(rows.Skip(1));
        Assert.Equal(1, resets);
        Assert.Equal(rows.Skip(1), target);
    }
}

// ==================== Merged from Media/ScanPairingIsolationTests.cs ====================

public sealed class ScanPairingIsolationTests
{
    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task StrictNameAndSplitName_RejectOrdinaryCompositionWithoutChangingDefaultNameMode()
    {
        using var ws = new TestFixtureWorkspace();
        PlainPair(ws, "ordinary");
        var ordinary = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory });
        Assert.Equal(PairingKind.FilenameCompositionRequest, Assert.Single(ordinary.Pairs).PairingKind);
        var strict = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory, RequireSourcePair = true });
        Assert.Empty(strict.Pairs);
        Assert.Contains(strict.Diagnostics, d => d.DiagnosticCode == "NotSelected");
        var split = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.FilenamePair);
        Assert.Empty(split.DualFilePairs);
        Assert.DoesNotContain(split.Items, i => i.IsLivePhoto);
        Assert.Contains(split.Diagnostics, d => d.DiagnosticCode == "NotSelected");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SplitName_UsesOnlySameNamesAndRetainsProtocolProof()
    {
        using var ws = new TestFixtureWorkspace();
        Copy(ws, "vivo双文件.jpg", "pair.jpg");
        string video = Copy(ws, "vivo双文件.mp4", "pair.mp4");
        var split = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.FilenamePair);
        var pair = Assert.Single(split.DualFilePairs);
        Assert.Equal(SourceProtocol.VivoLegacyDualFile, pair.Image.Protocol);
        File.Move(video, Path.Combine(ws.RootDirectory, "different.mp4"));
        var renamed = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.FilenamePair);
        Assert.Empty(renamed.DualFilePairs);
        // cb1235df defines SplitOnly as single-file markers (JpegMarkers | HeicTrack);
        // dual-file Vivo protocol pairing is discovered via DiscoveryScanMode.VivoMatch.
        var splitOnly = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.SplitOnly);
        Assert.Empty(splitOnly.DualFilePairs);
        var protocol = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.VivoMatch);
        var matched = Assert.Single(protocol.DualFilePairs);
        Assert.Equal(SourceProtocol.VivoLegacyDualFile, matched.Image.Protocol);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task MixedCameraDirectory_ExpectedRefusalsNeverRaiseInspectionExceptions()
    {
        string root = Environment.GetEnvironmentVariable("LPB_SCAN_REFUSAL_INPUT_ROOT")
            ?? throw new InvalidOperationException("Set LPB_SCAN_REFUSAL_INPUT_ROOT to the cached camera directory.");
        Assert.True(Directory.Exists(root));
        Assert.True(File.Exists(Path.Combine(root, "三星.heic")));
        Assert.True(File.Exists(Path.Combine(root, "vivo双文件.jpg")));
        var raised = new System.Collections.Concurrent.ConcurrentQueue<string>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observe = (_, args) =>
        {
            if (args.Exception is SourceInspectionException) raised.Enqueue(args.Exception.Message);
        };
        AppDomain.CurrentDomain.FirstChanceException += observe;
        try
        {
            var name = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = root });
            Assert.Equal(ScanOperationStatus.Completed, name.Status);
            Assert.Contains(name.Diagnostics, d => d.DiagnosticCode == "ConflictMultipleMedia" && d.RelatedPaths.Any(p => p.EndsWith("三星.heic")));
            Assert.Contains(name.Pairs, p => p.Protocol == LivePhotoProtocolType.Vivo);
            foreach (var mode in new[] { PairingMode.Cid, PairingMode.Vivo })
            {
                var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = root, Mode = mode });
                Assert.Equal(ScanOperationStatus.Completed, result.Status);
                Assert.NotEmpty(result.Pairs);
            }
            var split = await LivePhotoDiscoveryService.ScanAsync(root, DiscoveryScanMode.SplitOnly);
            Assert.Equal(ScanOperationStatus.Completed, split.Status);
            Assert.Contains(split.Items, i => i.FilePath.EndsWith("oppo.jpg") && i.IsLivePhoto);
            Assert.Contains(split.DualFilePairs, p => p.Image.FilePath.EndsWith("vivo双文件.jpg"));
            Assert.DoesNotContain(split.Diagnostics, d => d.PrimaryPath.EndsWith("vivo双文件.jpg"));
            var single = await LivePhotoDiscoveryService.DetectSingleFileWithDiagnosticAsync(Path.Combine(root, "vivo双文件.jpg"));
            Assert.NotNull(single.Diagnostic);
            using var ws = new TestFixtureWorkspace();
            PlainPair(ws, "good");
            File.WriteAllText(Path.Combine(ws.RootDirectory, "broken.jpg"), "truncated JPEG");
            File.WriteAllText(Path.Combine(ws.RootDirectory, "broken.mp4"), "truncated MP4");
            string locked = Path.Combine(ws.RootDirectory, "locked.jpg");
            File.Copy(Path.Combine(ws.RootDirectory, "good.jpg"), locked);
            using var lease = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
            var mixedFailure = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory });
            Assert.Single(mixedFailure.Pairs);
            Assert.Contains(mixedFailure.Diagnostics, d => d.PrimaryPath == locked && d.Severity == ScanDiagnosticSeverity.Error);
            Assert.Contains(mixedFailure.Diagnostics, d => d.PrimaryPath.EndsWith("broken.jpg") && d.Severity == ScanDiagnosticSeverity.Error);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observe; }
        Assert.Empty(raised);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task DiscoveryRefusalHasNoFactsAndStrictInspectorStillRejects()
    {
        using var ws = new TestFixtureWorkspace();
        string path = Copy(ws, "vivo双文件.jpg", "orphan.jpg");
        var inspector = new SourceInspector();
        var result = await inspector.InspectForDiscoveryAsync(path);
        Assert.Null(result.Facts);
        Assert.NotNull(result.Failure);
        Assert.Equal(SourceInspectionFailureCategory.Ambiguous, result.Failure.Category);
        Assert.Equal(SourceInspectionStage.Pairing, result.Failure.Stage);
        var strict = await Assert.ThrowsAsync<SourceInspectionException>(() => inspector.InspectAsync(path));
        Assert.Equal(strict.Category, result.Failure.Category);
        Assert.Equal(strict.Stage, result.Failure.Stage);
        Assert.Equal(strict.Capability, result.Failure.Capability);
        Assert.Equal(strict.Reason, result.Failure.Reason);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Name_ConfirmsLegacyVivoWithoutRelaxingSoloRefusal()
    {
        using var ws = new TestFixtureWorkspace();
        string image = Copy(ws, "vivo双文件.jpg", "pair.jpg");
        string video = Copy(ws, "vivo双文件.mp4", "pair.mp4");
        await Assert.ThrowsAsync<SourceInspectionException>(() => new SourceInspector().InspectAsync(image));
        // cb1235df fast PairingMode.Name defers full Native inspection to execution time (FilenameCompositionRequest),
        // while PairingMode.Vivo performs lightweight identity matching without relaxing solo refusal.
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory });
        var pair = Assert.Single(result.Pairs);
        Assert.Equal(PairingKind.FilenameCompositionRequest, pair.PairingKind);
        Assert.Equal(LivePhotoProtocolType.Unknown, pair.Protocol);
        Assert.Equal(video, pair.VideoPath);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);
        var vivoScan = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory, Mode = PairingMode.Vivo });
        var vivoPair = Assert.Single(vivoScan.Pairs);
        Assert.Equal(PairingKind.IdentityCandidate, vivoPair.PairingKind);
        Assert.Equal(LivePhotoProtocolType.Vivo, vivoPair.Protocol);
        Assert.Equal(video, vivoPair.VideoPath);
        Assert.DoesNotContain(vivoScan.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task Name_MultipleGroupsBadOrphansAndConflicts_PreservesIndependentRequests()
    {
        using var ws = new TestFixtureWorkspace();
        PlainPair(ws, "a");
        PlainPair(ws, "b");
        PlainPair(ws, "conflict");
        File.Copy(Path.Combine(ws.RootDirectory, "conflict.jpg"), Path.Combine(ws.RootDirectory, "conflict.jpeg"));
        string broken = Path.Combine(ws.RootDirectory, "broken.heic");
        File.WriteAllText(broken, "truncated HEIF");
        File.WriteAllText(Path.Combine(ws.RootDirectory, "broken-video.mp4"), "truncated MP4");
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory });
        Assert.Equal(ScanOperationStatus.Completed, result.Status);
        Assert.Equal(new[] { "a", "b" }, result.Pairs.Select(p => p.BaseName));
        Assert.All(result.Pairs, p => { Assert.Equal(PairingKind.FilenameCompositionRequest, p.PairingKind); Assert.Null(p.PairingIdentifier); });
        Assert.Contains(result.Diagnostics, d => d.PrimaryPath == broken && d.Severity == ScanDiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, d => d.DiagnosticCode == "ConflictMultipleMedia");
        Assert.DoesNotContain(broken, result.StandaloneImagePaths);
    }

    [Theory]
    [InlineData(PairingMode.Cid)]
    [InlineData(PairingMode.Vivo)]
    [Trait("Category", "DerivedRealSamples")]
    public async Task IdentityModes_DoNotFallbackToOrdinaryNames(PairingMode mode)
    {
        using var ws = new TestFixtureWorkspace();
        PlainPair(ws, "ordinary");
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory, Mode = mode });
        Assert.Empty(result.Pairs);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);
        Assert.Equal(1, result.StandaloneImagesCount);
        Assert.Equal(1, result.StandaloneVideosCount);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Cid_DuplicateIdentityBlocksWholeGroupButKeepsIndependentApplePair()
    {
        using var ws = new TestFixtureWorkspace();
        string image = Copy(ws, "苹果双文件.HEIC", "one.heic");
        string video = Copy(ws, "苹果双文件.MOV", "renamed.mov");
        string duplicate = Path.Combine(ws.RootDirectory, "duplicate.heic");
        File.Copy(image, duplicate);
        string good = Copy(ws, "苹果-双文件.JPG", "good.jpg");
        Copy(ws, "苹果-双文件.MOV", "good-renamed.mov");
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory, Mode = PairingMode.Cid });
        Assert.Equal(good, Assert.Single(result.Pairs).ImagePath);
        Assert.Contains(result.Diagnostics, d => d.DiagnosticCode == "ConflictDuplicateIdentity" &&
            d.RelatedPaths.Contains(image) && d.RelatedPaths.Contains(video) && d.RelatedPaths.Contains(duplicate));
        Assert.DoesNotContain(image, result.StandaloneImagePaths);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task CombinedRootsAndFiles_DeduplicateAndHaveOrderIndependentResults()
    {
        using var ws = new TestFixtureWorkspace();
        PlainPair(ws, "good");
        var files = Directory.GetFiles(ws.RootDirectory);
        var first = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectories = [ws.RootDirectory], ExplicitFiles = files.Reverse().ToArray() });
        var second = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { ExplicitFiles = files.Concat(files).ToArray() });
        Assert.Single(first.Pairs);
        Assert.Equal(first.Pairs.Select(p => (p.ImagePath, p.VideoPath)), second.Pairs.Select(p => (p.ImagePath, p.VideoPath)));
        Assert.Empty(first.Diagnostics);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Split_BadAndOrdinaryFilesDoNotHideGoodLiveOrReasons()
    {
        using var ws = new TestFixtureWorkspace();
        string good = Copy(ws, "oppo.jpg", "live.jpg");
        string broken = Path.Combine(ws.RootDirectory, "broken.jpg");
        File.WriteAllText(broken, "truncated JPEG");
        string ordinary = Path.Combine(ws.RootDirectory, "ordinary.jpg");
        File.WriteAllBytes(ordinary, SyntheticProtocolFixtures.CreateMinimalJpeg());
        var result = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.SplitOnly);
        Assert.Equal(LivePhotoType.SingleFileJpeg, result.Items.Single(i => i.FilePath == good).LivePhotoType);
        Assert.Equal(LivePhotoType.None, result.Items.Single(i => i.FilePath == ordinary).LivePhotoType);
        Assert.Equal(LivePhotoType.None, result.Items.Single(i => i.FilePath == broken).LivePhotoType);
        // cb1235df fast marker scan (LivePhotoDiscoveryService.cs:65-68) reports broken files as
        // Info("DiscoveryIncomplete") with IsPartial=true and omits per-file NotSelected noise for ordinary photos.
        Assert.True(result.IsPartial);
        Assert.Contains(result.Diagnostics, d => d.PrimaryPath == broken &&
            d.DiagnosticCode == "DiscoveryIncomplete" && d.Severity == ScanDiagnosticSeverity.Info);
        var compatibility = LivePhotoSplitScanService.Scan(ws.RootDirectory);
        Assert.Equal(good, Assert.Single(compatibility.Files).SourcePath);
        Assert.Contains(compatibility.Diagnostics, d => d.PrimaryPath == broken);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task ActualShareLockIsIsolatedAndDoesNotBecomeOrdinaryUnmatched()
    {
        using var ws = new TestFixtureWorkspace();
        PlainPair(ws, "good");
        string locked = Path.Combine(ws.RootDirectory, "locked.jpg");
        File.Copy(Path.Combine(ws.RootDirectory, "good.jpg"), locked);
        using var lease = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory });
        Assert.Single(result.Pairs);
        Assert.Contains(result.Diagnostics, d => d.PrimaryPath == locked && d.Severity == ScanDiagnosticSeverity.Error);
        Assert.DoesNotContain(locked, result.StandaloneImagePaths);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task Vivo_UnresolvedImageDoesNotRejectAnUnrelatedVideo()
    {
        using var ws = new TestFixtureWorkspace();
        string image = Copy(ws, "vivo双文件.jpg", "orphan.jpg");
        PlainPair(ws, "ordinary");
        string video = Path.Combine(ws.RootDirectory, "ordinary.mp4");
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions
        {
            InputDirectory = ws.RootDirectory, Mode = PairingMode.Vivo
        });
        Assert.Empty(result.Pairs);
        Assert.Contains(result.Diagnostics, d => d.PrimaryPath == image && d.DiagnosticCode == "UnresolvedBinding");
        Assert.Contains(video, result.StandaloneVideoPaths);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error && d.RelatedPaths.Contains(video));
    }

    [Fact]
    public async Task CancellationDoesNotPublishIncompleteRelationships()
    {
        using var ws = new TestFixtureWorkspace();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var merge = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory }, cts.Token);
        Assert.Equal(ScanOperationStatus.Cancelled, merge.Status);
        Assert.Empty(merge.Pairs);
        var split = await LivePhotoDiscoveryService.ScanAsync(ws.RootDirectory, DiscoveryScanMode.SplitOnly, cts.Token);
        Assert.Equal(ScanOperationStatus.Cancelled, split.Status);
        Assert.Empty(split.Items);
        Assert.DoesNotContain(merge.Diagnostics, d => d.Severity == ScanDiagnosticSeverity.Error);
    }

    [Fact]
    public async Task MissingRootIsFailedNotSuccessfulEmptyScan()
    {
        using var ws = new TestFixtureWorkspace();
        var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = Path.Combine(ws.RootDirectory, "missing") });
        Assert.Equal(ScanOperationStatus.Failed, result.Status);
        Assert.True(result.IsPartial);
        Assert.Contains(result.Diagnostics, d => d.Stage == ScanDiagnosticStage.Enumeration && d.Severity == ScanDiagnosticSeverity.Error);
    }

    [Fact]
    [Trait("Category", "DerivedRealSamples")]
    public async Task RecursiveScanDoesNotFollowDirectoryLinkBackToRoot()
    {
        using var ws = new TestFixtureWorkspace();
        PlainPair(ws, "good");
        string link = Path.Combine(ws.RootDirectory, "loop");
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, ws.RootDirectory },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!)
        {
            Assert.True(process.WaitForExit(5000));
            Assert.Equal(0, process.ExitCode);
        }
        try
        {
            var result = await LivePhotoMergeScanService.ScanAsync(new MergeScanOptions { InputDirectory = ws.RootDirectory, Recursive = true });
            Assert.Single(result.Pairs);
            Assert.Contains(result.Diagnostics, d => d.DiagnosticCode == "ReparsePointSkipped" && d.PrimaryPath == link);
        }
        finally { Directory.Delete(link); }
    }

    private static string Copy(TestFixtureWorkspace ws, string sample, string name)
    {
        string path = Path.Combine(ws.RootDirectory, name);
        File.Copy(TestSampleResolver.ResolveSample(sample), path);
        return path;
    }

    private static void PlainPair(TestFixtureWorkspace ws, string name)
    {
        string inputs = Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P8_PLAIN_PAIR_ROOT")
            ?? throw new InvalidOperationException("Required frozen derived plain image/video fixtures are missing.");
        File.Copy(Path.Combine(inputs, "image.jpg"), Path.Combine(ws.RootDirectory, name + ".jpg"));
        File.Copy(Path.Combine(inputs, "video.mp4"), Path.Combine(ws.RootDirectory, name + ".mp4"));
    }
}

// ==================== Merged from Media/ScrollPresentationTests.cs ====================

public sealed class ScrollPresentationTests
{
    [Fact]
    public void ScanFollow_NoTargetsDuringScanOrCompletion()
    {
        var follow = new ScanFollowPolicy();
        Assert.False(follow.TryGetTarget(500, false, out _));
        follow.Begin(0);
        Assert.False(follow.TryGetTarget(0, false, out _));
        Assert.False(follow.TryGetTarget(128, false, out int first));
        Assert.Equal(-1, first);
        Assert.False(follow.TryGetTarget(256, false, out int next));
        Assert.Equal(-1, next);
        follow.End();
        Assert.False(follow.TryGetTarget(5000, false, out _));
    }

    [Fact]
    public void ScanFollow_RespectsManualPauseAndAppendPosition()
    {
        var follow = new ScanFollowPolicy();
        follow.Begin(0);
        Assert.False(follow.TryGetTarget(128, true, out _));
        Assert.False(follow.TryGetTarget(128, false, out _));
        follow.Begin(128);
        Assert.False(follow.TryGetTarget(256, false, out _));
        follow.Begin(0);
        Assert.False(follow.TryGetTarget(64, false, out _));
    }

    [Fact]
    public void FileNameFit_ReusesOnlyIdenticalTextAndRenderingInputs()
    {
        var cache = new FileNameFitCache(32);
        var key = Key("IMG_123456789.JPG");
        cache.Store(key, "IMG_…6789.JPG");
        Assert.True(cache.TryGet(key, out string text));
        Assert.Equal("IMG_…6789.JPG", text);
        foreach (var changed in new[]
        {
            key with { Text = "other.JPG" }, key with { Width = 220 },
            key with { FontFamily = "other" }, key with { FontSize = 12 },
            key with { Weight = 700 }, key with { Style = 1 }, key with { Stretch = 1 },
            key with { Spacing = 10 }, key with { Language = "zh-CN" },
            key with { FlowDirection = 1 }, key with { ScaleEnabled = false },
            key with { TextScale = 1.5 }, key with { RasterizationScale = 2 }
        }) Assert.False(cache.TryGet(changed, out _));
    }

    [Fact]
    public void FileNameFitCache_IsBoundedAndEvictsLeastRecentlyUsedText()
    {
        var cache = new FileNameFitCache(2);
        cache.Store(Key("A"), "A"); cache.Store(Key("B"), "B");
        Assert.True(cache.TryGet(Key("A"), out _));
        cache.Store(Key("C"), "C");
        Assert.Equal(2, cache.Count);
        Assert.True(cache.TryGet(Key("A"), out _));
        Assert.False(cache.TryGet(Key("B"), out _));
        cache.Store(Key("A"), "new-A");
        Assert.Equal(2, cache.Count);
        Assert.True(cache.TryGet(Key("A"), out string updated));
        Assert.Equal("new-A", updated);
    }

    [Fact]
    public void FileNameFitCache_ZeroCapacityDoesNotRetainEntries()
    {
        var cache = new FileNameFitCache(0);
        cache.Store(Key("A"), "A");
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(Key("A"), out _));
    }

    private static FileNameFitKey Key(string text) => new(text, 180, "Segoe UI", 11, 400, 0, 0, 0, "en-US", 0, true, 1, 1);
}
