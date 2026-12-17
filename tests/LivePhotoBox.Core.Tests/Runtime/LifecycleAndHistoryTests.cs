using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Text;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using ImageMagick;
using Xunit;

namespace LivePhotoBox.Core.Tests;

// ==================== Merged from ShutdownLifecycleTests.cs ====================

public sealed class ShutdownLifecycleTests
{
    [Fact]
    public async Task CancellationCompletionDoesNotReleaseAnActiveConsumer()
    {
        var lifetime = new WorkLifetime();
        var consumer = Assert.IsType<WorkLifetime.Lease>(lifetime.TryBegin("writer.finalize"));
        await lifetime.StopAsync();
        Assert.Null(lifetime.TryBegin("late.writer"));
        Assert.False(lifetime.WaitForIdleAsync().IsCompleted);
        Assert.Equal(new[] { "writer.finalize" }, lifetime.ActiveOperations);
        consumer.Dispose();
        consumer.Dispose();
        await lifetime.WaitForIdleAsync();
        Assert.Empty(lifetime.ActiveOperations);
        await lifetime.StopAsync();
    }

    [Fact]
    public async Task ShutdownWaitsForBothExportAndPreviewCleanup()
    {
        var lifetime = new WorkLifetime();
        using var export = Assert.IsType<WorkLifetime.Lease>(lifetime.TryBegin("EditSave"));
        using var preview = Assert.IsType<WorkLifetime.Lease>(lifetime.TryBegin("TimelinePreview"));
        await lifetime.StopAsync();

        Task draining = lifetime.WaitForIdleAsync();
        Assert.True(lifetime.Token.IsCancellationRequested);
        export.Dispose();
        Assert.False(draining.IsCompleted);
        Assert.Null(lifetime.TryBegin("LatePreview"));
        preview.Dispose();
        await draining.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void QueuedThumbnailIsInvalidAfterResetOrStop()
    {
        var lifetime = new UiCallbackLifetime();
        int generation = lifetime.Generation;
        Assert.True(lifetime.IsCurrent(generation));
        lifetime.Reset();
        Assert.False(lifetime.IsCurrent(generation));
        int next = lifetime.Generation;
        Assert.True(lifetime.IsCurrent(next));
        lifetime.Stop();
        lifetime.Stop();
        Assert.False(lifetime.IsCurrent(next));
        Assert.False(lifetime.IsCurrent(lifetime.Generation));
    }

    [Fact]
    public async Task RejectedCloseDoesNotExecuteOrReportCompletion()
    {
        bool closed = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            QueuedUiOperation.RunAsync(_ => false, () => closed = true));
        Assert.False(closed);
    }

    [Fact]
    public async Task QueuedCloseWaitsForExecutionAndPropagatesCallbackFailure()
    {
        Action? queued = null;
        var error = new InvalidOperationException("close failed");
        var operation = QueuedUiOperation.RunAsync(action => { queued = action; return true; }, () => throw error);
        Assert.False(operation.IsCompleted);
        queued!();
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
    }

    [Fact]
    public async Task SuccessfulCloseCompletesAfterTheCallback()
    {
        Action? queued = null;
        bool closed = false;
        var operation = QueuedUiOperation.RunAsync(action => { queued = action; return true; }, () => closed = true);
        Assert.False(closed);
        Assert.False(operation.IsCompleted);
        queued!();
        await operation;
        Assert.True(closed);
    }
}

// ==================== Merged from P0MaintenanceTests.cs ====================

public sealed class P0MaintenanceTests
{
    [Fact]
    public void ExifCopyRequest_IsExplicitlyRejected_AndCancellationIsNotSwallowed()
    {
        Assert.Throws<NotSupportedException>(() => EditExportMetadataPolicy.ValidateRequest(true));
        EditExportMetadataPolicy.ValidateRequest(false);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => EditExportMetadataPolicy.ValidateRequest(true, cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => EditExportMetadataPolicy.ValidateRequest(false, cancelled.Token));
    }

    [Theory]
    [InlineData(3, 0, 3)]
    [InlineData(3, 2, 1)]
    [InlineData(3, 2, 0)]
    public void IncompleteBatch_CannotReportSuccess(int expected, int succeeded, int failed)
    {
        Assert.Throws<InvalidOperationException>(() => EditExportMetadataPolicy.EnsureAllFramesSucceeded(expected, succeeded, failed));
    }

    [Fact]
    public void CompleteBatch_CanReportSuccess() => EditExportMetadataPolicy.EnsureAllFramesSucceeded(3, 3, 0);

    [Theory]
    [InlineData(0, LogLevel.Trace)]
    [InlineData(1, LogLevel.Debug)]
    [InlineData(2, LogLevel.Info)]
    [InlineData(3, LogLevel.Warning)]
    [InlineData(4, LogLevel.Error)]
    [InlineData(99, LogLevel.Error)]
    public unsafe void NativeLog_UsesExplicitUtf8LengthAndPreservesSeverity(int nativeLevel, LogLevel expected)
    {
        string marker = $"P0-{Guid.NewGuid():N}-原生日志";
        byte[] bytes = Encoding.UTF8.GetBytes(marker + "ignored");
        delegate* unmanaged[Cdecl]<nint, int, nint, nuint, void> callback = &NativeContext.LogCallback;
        fixed (byte* p = bytes) callback(0, nativeLevel, (nint)p, (nuint)Encoding.UTF8.GetByteCount(marker));
        var entry = Assert.Single(LogService.GetRecentEntries(1000), e => e.Message == marker);
        Assert.Equal(expected, entry.Level);
        Assert.Equal("LivePhotoBox.Native", entry.FilePath);
        Assert.Equal("lpb_log_callback", entry.OperationId);
    }

    [Fact]
    public unsafe void NativeLog_InvalidBufferDoesNotThrowAcrossAbi_AndIsObservable()
    {
        long before = NativeContext.LogCallbackFailures;
        delegate* unmanaged[Cdecl]<nint, int, nint, nuint, void> callback = &NativeContext.LogCallback;
        callback(0, 2, 0, 1);
        Assert.True(NativeContext.LogCallbackFailures > before);
    }

    [Fact]
    public unsafe void CancellationCallback_MissingOwnerFailsClosed()
    {
        delegate* unmanaged[Cdecl]<nint, int> callback = &NativeContext.CheckCancelledCallback;
        Assert.Equal(1, callback(0));
    }

    [Fact]
    public async Task NativeLog_RealContextCallbacksSurviveGcAndDeferredDispose()
    {
        Assert.True(NativeRuntime.Probe().IsAvailable);
        long failures = NativeContext.LogCallbackFailures;
        await Task.Run(() =>
        {
            var context = NativeContext.Create();
            using var lease = context.AcquireOperationLease();
            context.Dispose();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Assert.NotEqual(nint.Zero, context.Handle);
            lease.Dispose();
            Assert.Equal(nint.Zero, context.Handle);
            context.Dispose();
        });
        Assert.Contains(LogService.GetRecentEntries(1000), e => e.Message == "LivePhotoBox.Native context created.");
        Assert.Contains(LogService.GetRecentEntries(1000), e => e.Message == "LivePhotoBox.Native context destroyed.");
        Assert.Equal(failures, NativeContext.LogCallbackFailures);
    }

    [Theory]
    [InlineData("华为Mate80.heic")]
    [InlineData("三星.heic")]
    [Trait("Category", "RealSamples")]
    public async Task Thumbnail_InspectedExtractionDecodesRealHeicWithoutChangingSource(string sampleName)
    {
        string path = TestSampleResolver.ResolveSample(sampleName);
        byte[] before = SHA256.HashData(await File.ReadAllBytesAsync(path));
        byte[]? jpeg = await MagicScalerHeicThumbnailProvider.LoadInspectedPrimaryThumbnailAsync(path, 160);
        Assert.NotNull(jpeg);
        using var image = new MagickImage(jpeg);
        Assert.Equal(MagickFormat.Jpeg, image.Format);
        Assert.InRange(image.Width, 1U, 160U);
        Assert.InRange(image.Height, 1U, 160U);
        Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(path)));
    }

    [Fact]
    public async Task Thumbnail_MalformedSourceFailsClosed()
    {
        string root = Path.Combine(Path.GetTempPath(), "lpb-p0-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "bad.heic");
        try
        {
            await File.WriteAllTextAsync(path, "ftypheic LIVE_ Item:Semantic=\"MotionPhoto\" Item:Length=\"1024\"");
            await Assert.ThrowsAsync<LivePhotoBox.Media.Inspection.SourceInspectionException>(() =>
                MagicScalerHeicThumbnailProvider.LoadInspectedPrimaryThumbnailAsync(path, 160));
            Assert.Single(Directory.GetFiles(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task OriginalPhotoExport_UsesConfirmedAuxiliaryBytes_AndPreservesSource()
    {
        string path = TestSampleResolver.ResolveSample("一加-改了封面照片.jpg");
        byte[] source = await File.ReadAllBytesAsync(path);
        var facts = await new LivePhotoBox.Media.Inspection.SourceInspector().InspectAsync(path);
        var original = Assert.Single(facts.AuxiliaryItems, item => item.IsPresent && item.Semantic == "Original");
        byte[] data = Assert.IsType<byte[]>(EditTimingService.ReadOriginalPhotoBytes(path));
        Assert.Equal(source.AsSpan(checked((int)original.ByteOffset), checked((int)original.ByteLength)).ToArray(), data);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), original.Sha256, ignoreCase: true);
        using var decoded = new MagickImage(data);
        Assert.Equal(MagickFormat.Jpeg, decoded.Format);
        Assert.Equal(source, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public void OriginalPhotoExport_MissingSourceIsAnError() =>
        Assert.Throws<LivePhotoBox.Media.Inspection.SourceInspectionException>(() =>
            EditTimingService.ReadOriginalPhotoBytes(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.jpg")));
}

// ==================== Merged from P8ProductHistoryTests.cs ====================

public sealed class P8ProductHistoryTests
{
    [Fact]
    public void DiskRoundTripKeepsCompleteOutcomeAndIsIndependentOfPendingQueue()
    {
        using var files = new HistoryFiles();
        string path = Path.Combine(files.Root, "app-roundtrip.log");
        var outcome = Sample() with
        {
            Status = ProductOperationStatus.Success,
            CommittedOutputs = [new() { Role = "PrimaryImage", Path = "actual-suffixed-2.jpg", Sha256 = "observed", ByteLength = 42 },
                new() { Role = "MotionVideo", Path = "actual-suffixed-2.mp4" }],
            PreparationSemantics = NeutralMediaSemantics.Unknown,
            PreparationExecution = new()
            {
                Image = new()
                {
                    InputContainer = ImageContainer.Jpeg, OutputContainer = ImageContainer.Jpeg,
                    Truth = new() { BackendName = "observed-backend", FallbackOccurred = true, FallbackReason = "selected attempt", HdrGainMap = ConversionComponentOutcome.Degraded }
                }
            }
        };
        var currentPath = typeof(LogService).GetField("_currentLogPath", BindingFlags.Static | BindingFlags.NonPublic)!;
        var fileLock = typeof(LogService).GetField("_fileLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        lock (fileLock)
        {
            object? saved = currentPath.GetValue(null);
            try
            {
                currentPath.SetValue(null, path);
                Assert.True(LogService.RecordProductOutcome(outcome));
                for (int i = 0; i < 1100; i++) LogService.Info("queue pressure");
                LogService.ForceFlush();
                var read = Assert.Single(ProductOutcomeHistoryStore.Read(files.Root));
                Assert.Equal(outcome.OperationId, read.OperationId);
                Assert.Equal(2, read.CommittedOutputs.Count);
                Assert.Equal(2, read.CommittedOutputs.Select(x => x.Role).Distinct().Count());
                var imageOutput = Assert.Single(read.CommittedOutputs, x => x.Role == "PrimaryImage");
                Assert.Equal("actual-suffixed-2.jpg", imageOutput.Path);
                Assert.Equal(42, imageOutput.ByteLength);
                Assert.Equal("observed", imageOutput.Sha256);
                Assert.Equal("actual-suffixed-2.mp4", Assert.Single(read.CommittedOutputs, x => x.Role == "MotionVideo").Path);
                Assert.Equal("observed-backend", read.PreparationExecution!.Image!.Truth.BackendName);
                Assert.True(read.PreparationExecution.Image.Truth.FallbackOccurred);
                Assert.Equal(ConversionComponentOutcome.Degraded, read.PreparationExecution.Image.Truth.HdrGainMap);
                Assert.Equal(NeutralEvidenceState.Unknown, read.PreparationSemantics!.PrimaryImage.EvidenceState);
                Assert.Equal(ProductTargetPreservation.Unknown, read.FinalTargetPreservation);
                Assert.Equal(outcome.Diagnostic.Message, read.Diagnostic.Message);
            }
            finally { currentPath.SetValue(null, saved); }
        }
    }

    [Fact]
    public void ReaderIgnoresMalformedTruncatedNewerAndMissingSchemaRecords()
    {
        using var files = new HistoryFiles();
        string path = Path.Combine(files.Root, "app-invalid.log");
        var expected = Sample();
        Assert.True(ProductOutcomeHistoryStore.Append(path, expected));
        string validLine = File.ReadAllLines(path).Single(x => x.StartsWith(ProductOutcomeHistoryStore.Marker));
        string newer = validLine.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":2");
        string missing = validLine.Replace("\"SchemaVersion\":1,", "");
        string malformedSchema = validLine.Replace("\"SchemaVersion\":1", "\"SchemaVersion\":\"wrong\"");
        File.AppendAllText(path, $"human log\n{ProductOutcomeHistoryStore.Marker}{{broken}}\n{newer}\n{missing}\n{malformedSchema}\n{validLine[..^4]}", Encoding.UTF8);
        Assert.Equal(expected.OperationId, Assert.Single(ProductOutcomeHistoryStore.Read(files.Root)).OperationId);
    }

    [Theory]
    [InlineData((int)ProductOperationStatus.Failed)]
    [InlineData((int)ProductOperationStatus.Cancelled)]
    [InlineData((int)ProductOperationStatus.Unsupported)]
    public void NoOutputTerminalStatusesPersistWithoutOutputCards(int statusValue)
    {
        var status = (ProductOperationStatus)statusValue;
        using var files = new HistoryFiles();
        string path = Path.Combine(files.Root, "app-status.log");
        Assert.True(ProductOutcomeHistoryStore.Append(path, Sample() with { Status = status }));
        var read = Assert.Single(ProductOutcomeHistoryStore.Read(files.Root));
        Assert.Equal(status, read.Status);
        Assert.Empty(read.CommittedOutputs);
        Assert.False(ProductOutcomeHistoryStore.Append(path, read with { CommittedOutputs = [new() { Role = "foreign", Path = "old.jpg" }] }));
    }

    [Fact]
    public void OwnAppAndCliLogsAreDeduplicatedAndOtherDirectoriesIgnored()
    {
        using var files = new HistoryFiles();
        Directory.CreateDirectory(Path.Combine(files.Root, "CLI"));
        Directory.CreateDirectory(Path.Combine(files.Root, "unrelated"));
        var shared = Sample();
        Assert.True(ProductOutcomeHistoryStore.Append(Path.Combine(files.Root, "app-one.log"), shared));
        Assert.True(ProductOutcomeHistoryStore.Append(Path.Combine(files.Root, "CLI", "cli-two.log"), shared));
        Assert.True(ProductOutcomeHistoryStore.Append(Path.Combine(files.Root, "unrelated", "app-foreign.log"), Sample()));
        Assert.True(ProductOutcomeHistoryStore.Append(Path.Combine(files.Root, "arbitrary.log"), Sample()));
        Assert.Equal(shared.OperationId, Assert.Single(ProductOutcomeHistoryStore.Read(files.Root)).OperationId);
    }

    [Fact]
    public void StorageFailureIsNonfatalAndReadCountIsBounded()
    {
        using var files = new HistoryFiles();
        Assert.False(ProductOutcomeHistoryStore.Append(null, Sample()));
        Assert.False(ProductOutcomeHistoryStore.Append(files.Root, Sample()));
        Assert.False(ProductOutcomeHistoryStore.Append(Path.Combine(files.Root, "absent", "app-no.log"), Sample()));
        string path = Path.Combine(files.Root, "app-bounded.log");
        for (int i = 0; i < 4; i++) Assert.True(ProductOutcomeHistoryStore.Append(path, Sample()));
        Assert.Equal(2, ProductOutcomeHistoryStore.Read(files.Root, 2).Count);
        Assert.Empty(ProductOutcomeHistoryStore.Read(files.Root, 0));
        var successfulMedia = SuccessfulSplit();
        // A durable storage failure does not mutate the immutable media outcome.
        Assert.False(ProductOutcomeHistoryStore.Append(files.Root, successfulMedia));
        Assert.True(successfulMedia.IsSuccess);
    }

    [Theory]
    [InlineData("SplitEmpty")]
    [InlineData("SplitOne")]
    [InlineData("SplitWrongRole")]
    [InlineData("SplitDuplicateRole")]
    [InlineData("SplitDuplicatePath")]
    [InlineData("SplitEquivalentPath")]
    [InlineData("SplitBlankPath")]
    [InlineData("MergeEmpty")]
    [InlineData("MergeWrongRole")]
    [InlineData("MergeTwo")]
    public void MalformedSuccessShapeCannotReplaceEarlierValidRecord(string malformedShape)
    {
        using var files = new HistoryFiles();
        string path = Path.Combine(files.Root, "app-success-shape.log");
        var expected = SuccessfulSplit();
        Assert.True(ProductOutcomeHistoryStore.Append(path, expected));
        var malformed = malformedShape switch
        {
            "SplitEmpty" => expected with { CommittedOutputs = [] },
            "SplitOne" => expected with { CommittedOutputs = [expected.CommittedOutputs[0]] },
            "SplitWrongRole" => expected with { CommittedOutputs = [expected.CommittedOutputs[0], expected.CommittedOutputs[1] with { Role = "TargetLivePhoto" }] },
            "SplitDuplicateRole" => expected with { CommittedOutputs = [expected.CommittedOutputs[0], expected.CommittedOutputs[1] with { Role = "PrimaryImage" }] },
            "SplitDuplicatePath" => expected with { CommittedOutputs = [expected.CommittedOutputs[0], expected.CommittedOutputs[1] with { Path = expected.CommittedOutputs[0].Path }] },
            "SplitEquivalentPath" => expected with { CommittedOutputs = [expected.CommittedOutputs[0], expected.CommittedOutputs[1] with { Path = ".\\HISTORY-IMAGE.JPG" }] },
            "SplitBlankPath" => expected with { CommittedOutputs = [expected.CommittedOutputs[0], expected.CommittedOutputs[1] with { Path = " " }] },
            "MergeEmpty" => expected with { Operation = ProductOperationKind.Merge, CommittedOutputs = [] },
            "MergeWrongRole" => expected with { Operation = ProductOperationKind.Merge, CommittedOutputs = [expected.CommittedOutputs[0]] },
            "MergeTwo" => expected with { Operation = ProductOperationKind.Merge },
            _ => throw new ArgumentException(malformedShape)
        };
        Assert.False(ProductOutcomeHistoryStore.Append(path, malformed));
        // Bypass the writer with a complete, versioned JSON line to exercise the
        // reader's independent validation and newest-duplicate rejection.
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        File.AppendAllText(path, ProductOutcomeHistoryStore.Marker + JsonSerializer.Serialize(malformed, options) + "\n", Encoding.UTF8);
        var retained = Assert.Single(ProductOutcomeHistoryStore.Read(files.Root));
        Assert.Equal(expected.OperationId, retained.OperationId);
        Assert.Equal(ProductOperationKind.Split, retained.Operation);
        Assert.Equal(ProductOperationStatus.Success, retained.Status);
        Assert.Equal(expected.CommittedOutputs.ToArray(), retained.CommittedOutputs.ToArray());
    }

    [Fact]
    public void DualFileMergeHistoryRetainsLatestSourceActionResult()
    {
        using var files = new HistoryFiles();
        string path = Path.Combine(files.Root, "app-dual-source-action.log");
        var media = SuccessfulSplit() with { Operation = ProductOperationKind.Merge,
            RequestedSelection = new() { TargetProtocol = TargetProtocol.AppleLivePhoto } };
        Assert.True(ProductOutcomeHistoryStore.Append(path, media));
        var after = media with { SourcePostProcessing = new("move", "failed", "archive conflict", "archive") };
        Assert.True(ProductOutcomeHistoryStore.Append(path, after));
        var read = Assert.Single(ProductOutcomeHistoryStore.Read(files.Root));
        Assert.Equal(media.OperationId, read.OperationId);
        Assert.Equal(ProductOperationStatus.Success, read.Status);
        Assert.Equal("failed", read.SourcePostProcessing!.Status);
        Assert.Equal("archive conflict", read.SourcePostProcessing.Reason);
        Assert.Null(read.SourceActionGuard); // persisted history is never mutation authority
        Assert.Equal(2, read.CommittedOutputs.Count);
    }

    [Fact]
    public void NullWarningListAndMalformedSourceActionAreRejectedAsHistoryData()
    {
        using var files = new HistoryFiles();
        string path = Path.Combine(files.Root, "app-malformed-post-action.log");
        Assert.False(ProductOutcomeHistoryStore.Append(path, SuccessfulSplit() with { Warnings = null! }));
        Assert.False(ProductOutcomeHistoryStore.Append(path, SuccessfulSplit() with
            { SourcePostProcessing = new("permanent-delete", "completed", "", null) }));
        Assert.Empty(ProductOutcomeHistoryStore.Read(files.Root));
    }

    [Fact]
    public void ValidMergeRequiresOnlyHistoricalTargetRoleAndDoesNotInspectCurrentExistence()
    {
        using var files = new HistoryFiles();
        string absentPath = Path.Combine(files.Root, "historical-deleted-target.jpg");
        var outcome = Sample() with
        {
            Operation = ProductOperationKind.Merge, Status = ProductOperationStatus.Success,
            CommittedOutputs = [new() { Role = "TargetLivePhoto", Path = absentPath }]
        };
        Assert.False(File.Exists(absentPath));
        Assert.True(ProductOutcomeHistoryStore.Append(Path.Combine(files.Root, "app-merge.log"), outcome));
        var restored = Assert.Single(ProductOutcomeHistoryStore.Read(files.Root));
        Assert.Equal(absentPath, Assert.Single(restored.CommittedOutputs).Path);
        Assert.Equal(ProductTargetPreservation.Unknown, restored.FinalTargetPreservation);
    }

    private static ProductOperationOutcome SuccessfulSplit() => Sample() with
    {
        Status = ProductOperationStatus.Success,
        CommittedOutputs = [new() { Role = "PrimaryImage", Path = "history-image.jpg" }, new() { Role = "MotionVideo", Path = "history-video.mp4" }]
    };

    private static ProductOperationOutcome Sample() => new()
    {
        OperationId = Guid.NewGuid(), StartedUtc = DateTimeOffset.UtcNow.AddSeconds(-1), CompletedUtc = DateTimeOffset.UtcNow,
        Operation = ProductOperationKind.Split, Status = ProductOperationStatus.Failed,
        Inputs = ["input.jpg"], Diagnostic = new() { Stage = ProductOperationStage.Publication, Category = ProductFailureCategory.Io, Message = "line one\nline two" }
    };

    private sealed class HistoryFiles : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "lpb-p8-history-" + Guid.NewGuid().ToString("N"));
        public HistoryFiles() => Directory.CreateDirectory(Root);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
