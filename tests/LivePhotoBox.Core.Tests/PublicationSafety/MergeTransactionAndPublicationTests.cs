using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Core.Tests.Protocols;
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

// ==================== Merged from Media/P7R2MergeTransactionTests.cs ====================

public sealed class P7R2MergeTransactionTests
{
    [Fact]
    [Trait("Category", "R2")]
    public async Task WriteLivePhotoAsync_WritesCompleteOutputToHeldStageBeforePublication()
    {
        using var directory = new TemporaryDirectory();
        (string imagePath, string videoPath, byte[] videoBytes) = CreateInputs(directory.Path);
        directory.TrackFile("input-image", imagePath);
        directory.TrackFile("input-video", videoPath);
        string outputPath = Path.Combine(directory.Path, "merged.jpg");
        directory.TrackFile("output", outputPath);
        SplitPublicationTargetEvidence? beforePublish = null;
        using var trace = directory.CapturePublisherTrace((publication, _) =>
        {
            if (publication.Boundary == SplitPublicationBoundary.BeforeMissingTargetPublication)
            {
                Assert.False(File.Exists(outputPath));
                beforePublish = publication.Evidence;
            }
            return Task.CompletedTask;
        });

        await directory.ObserveOperationAsync("WriteLivePhotoAsync", () => LivePhotoMergeService.WriteLivePhotoAsync(
            imagePath,
            videoPath,
            outputPath,
            selectedModeIndex: 2,
            token: CancellationToken.None,
            outputFormatIndex: 0));

        Assert.NotNull(beforePublish);
        Assert.True(beforePublish.StageLength > videoBytes.Length);
        Assert.False(string.IsNullOrWhiteSpace(beforePublish.StageSha256));
        byte[] output = await File.ReadAllBytesAsync(outputPath);
        using (var reader = File.OpenRead(outputPath))
        {
            var report = NativeTargetValidator.Observe(reader, new TargetValidationExpectations(2, 0, 2, 0) { UseV2 = true }, CancellationToken.None);
            Assert.True(report.CanPublish, report.ErrorDetail);
            var media = output.AsSpan(checked((int)report.Observed.VideoOffset), checked((int)report.Observed.VideoLength));
            Assert.Equal(Mp4MediaPayload(videoBytes), Mp4MediaPayload(media));
        }
        Assert.Equal(beforePublish.StageLength, output.LongLength);
        Assert.Equal(beforePublish.StageSha256, Convert.ToHexString(SHA256.HashData(output)));
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    public async Task WriteLivePhotoRebuiltAsync_CancellationBeforePublishRemovesStageAndLeavesNoFinal()
    {
        using var directory = new TemporaryDirectory();
        (string imagePath, string videoPath, _) = CreateInputs(directory.Path);
        directory.TrackFile("input-image", imagePath);
        directory.TrackFile("input-video", videoPath);
        string outputPath = Path.Combine(directory.Path, "cancelled.jpg");
        directory.TrackFile("output", outputPath);
        using var cancellation = new CancellationTokenSource();
        using var trace = directory.CapturePublisherTrace((publication, _) =>
        {
            if (publication.Boundary == SplitPublicationBoundary.BeforeMissingTargetPublication)
            {
                cancellation.Cancel();
                return Task.FromException(new OperationCanceledException(cancellation.Token));
            }
            return Task.CompletedTask;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => directory.ObserveOperationAsync(
            "WriteLivePhotoRebuiltAsync", () => LivePhotoMergeService.WriteLivePhotoRebuiltAsync(
                imagePath,
                videoPath,
                outputPath,
                selectedModeIndex: 2,
                token: cancellation.Token,
                presentationTimestampUs: 0,
                outputFormatIndex: 0,
                overwriteExisting: false,
                testHook: null)));

        Assert.False(File.Exists(outputPath));
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    public async Task WriteLivePhotoRebuiltAsync_NoOverwriteCollisionLeavesExistingTargetUntouched()
    {
        using var directory = new TemporaryDirectory();
        (string imagePath, string videoPath, _) = CreateInputs(directory.Path);
        directory.TrackFile("input-image", imagePath);
        directory.TrackFile("input-video", videoPath);
        string outputPath = Path.Combine(directory.Path, "no-overwrite.jpg");
        byte[] original = [0x41, 0x42, 0x43, 0x44];
        await File.WriteAllBytesAsync(outputPath, original);
        FileSnapshot originalTarget = directory.TrackFile("preexisting-output", outputPath);
        using var trace = directory.CapturePublisherTrace();

        await Assert.ThrowsAsync<IOException>(() => directory.ObserveOperationAsync(
            "WriteLivePhotoRebuiltAsync(overwriteExisting:false)", () => LivePhotoMergeService.WriteLivePhotoRebuiltAsync(
                imagePath,
                videoPath,
                outputPath,
                selectedModeIndex: 2,
                token: CancellationToken.None,
                presentationTimestampUs: 0,
                outputFormatIndex: 0,
                overwriteExisting: false,
                testHook: null)));

        FileSnapshot after = CaptureFile(outputPath);
        Assert.Equal(original, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(originalTarget.Sha256, after.Sha256);
        Assert.Equal(originalTarget.Identity, after.Identity);
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    public async Task WriteLivePhotoAsync_LockedExistingOutputRemainsUntouched()
    {
        using var directory = new TemporaryDirectory();
        (string imagePath, string videoPath, _) = CreateInputs(directory.Path);
        directory.TrackFile("input-image", imagePath);
        directory.TrackFile("input-video", videoPath);
        string outputPath = Path.Combine(directory.Path, "locked.jpg");
        byte[] original = [0xD1, 0xD2, 0xD3, 0xD4];
        await File.WriteAllBytesAsync(outputPath, original);
        FileSnapshot originalTarget = directory.TrackFile("locked-output", outputPath);
        using var trace = directory.CapturePublisherTrace();

        Exception? failure;
        using (new FileStream(outputPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            failure = await Record.ExceptionAsync(() => directory.ObserveOperationAsync(
                "WriteLivePhotoAsync(locked-output)", () => LivePhotoMergeService.WriteLivePhotoAsync(
                    imagePath,
                    videoPath,
                    outputPath,
                    selectedModeIndex: 2,
                    token: CancellationToken.None,
                    outputFormatIndex: 0)));
        }

        Assert.IsType<IOException>(failure);
        FileSnapshot after = CaptureFile(outputPath);
        Assert.Equal(original, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(originalTarget.Sha256, after.Sha256);
        Assert.Equal(originalTarget.Identity, after.Identity);
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    public async Task WriteLivePhotoRebuiltAsync_FailureAfterExistingTargetMutationRestoresExactOriginal()
    {
        using var directory = new TemporaryDirectory();
        (string imagePath, string videoPath, _) = CreateInputs(directory.Path);
        directory.TrackFile("input-image", imagePath);
        directory.TrackFile("input-video", videoPath);
        string outputPath = Path.Combine(directory.Path, "rollback.jpg");
        byte[] original = [0xA1, 0xA2, 0xA3, 0xA4, 0xA5];
        await File.WriteAllBytesAsync(outputPath, original);
        FileSnapshot originalTarget = directory.TrackFile("rollback-output-before", outputPath);
        using var trace = directory.CapturePublisherTrace((publication, _) =>
            publication.Boundary == SplitPublicationBoundary.AfterTargetMutation
                ? Task.FromException(new IOException("Injected post-mutation interruption."))
                : Task.CompletedTask);

        await Assert.ThrowsAsync<IOException>(() => directory.ObserveOperationAsync(
            "WriteLivePhotoRebuiltAsync(post-mutation-failure)", () => LivePhotoMergeService.WriteLivePhotoRebuiltAsync(
                imagePath,
                videoPath,
                outputPath,
                selectedModeIndex: 2,
                token: CancellationToken.None,
                presentationTimestampUs: 0,
                outputFormatIndex: 0,
                overwriteExisting: true,
                testHook: null)));

        FileSnapshot after = CaptureFile(outputPath);
        Assert.Equal(original, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(originalTarget.Sha256, after.Sha256);
        Assert.Equal(originalTarget.Identity, after.Identity);
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    public async Task WriteLivePhotoRebuiltAsync_LateForeignReplacementIsNotMutatedOrDeleted()
    {
        using var directory = new TemporaryDirectory();
        (string imagePath, string videoPath, _) = CreateInputs(directory.Path);
        directory.TrackFile("input-image", imagePath);
        directory.TrackFile("input-video", videoPath);
        string outputPath = Path.Combine(directory.Path, "replaced.jpg");
        string retainedOriginalPath = Path.Combine(directory.Path, "retained-original.jpg");
        byte[] original = [0x91, 0x92, 0x93];
        byte[] foreign = [0xE1, 0xE2, 0xE3, 0xE4];
        await File.WriteAllBytesAsync(outputPath, original);
        FileSnapshot originalTarget = directory.TrackFile("original-output-before-replacement", outputPath);
        directory.TrackFile("retained-original-path", retainedOriginalPath);
        FileSnapshot? foreignAtReplacement = null;
        bool replaced = false;
        using var trace = directory.CapturePublisherTrace((publication, _) =>
        {
            if (publication.Boundary == SplitPublicationBoundary.BeforeMutationRevalidation && !replaced)
            {
                File.Move(outputPath, retainedOriginalPath);
                File.WriteAllBytes(outputPath, foreign);
                foreignAtReplacement = CaptureFile(outputPath);
                replaced = true;
            }
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<IOException>(() => directory.ObserveOperationAsync(
            "WriteLivePhotoRebuiltAsync(late-foreign-replacement)", () => LivePhotoMergeService.WriteLivePhotoRebuiltAsync(
                imagePath,
                videoPath,
                outputPath,
                selectedModeIndex: 2,
                token: CancellationToken.None,
                presentationTimestampUs: 0,
                outputFormatIndex: 0,
                overwriteExisting: true,
                testHook: null)));

        Assert.True(replaced);
        FileSnapshot foreignAfter = CaptureFile(outputPath);
        FileSnapshot retainedAfter = CaptureFile(retainedOriginalPath);
        Assert.Equal(foreign, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(foreignAtReplacement?.Sha256, foreignAfter.Sha256);
        Assert.Equal(foreignAtReplacement?.Identity, foreignAfter.Identity);
        Assert.Equal(original, await File.ReadAllBytesAsync(retainedOriginalPath));
        Assert.Equal(originalTarget.Sha256, retainedAfter.Sha256);
        Assert.Equal(originalTarget.Identity, retainedAfter.Identity);
        directory.SetContext(new
        {
            originalTargetBeforeReplacement = originalTarget,
            foreignReplacementBaseline = foreignAtReplacement,
            foreignReplacementAfter = foreignAfter,
            retainedOriginalAfter = retainedAfter
        });
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    public async Task RunnerFailureBeforeWriterLeavesExplicitForeignOutputUntouched()
    {
        using var directory = new TemporaryDirectory();
        string outputPath = Path.Combine(directory.Path, "foreign-output.jpg");
        byte[] foreign = [0xF1, 0xF2, 0xF3, 0xF4];
        await File.WriteAllBytesAsync(outputPath, foreign);
        FileSnapshot originalTarget = directory.TrackFile("foreign-output-before", outputPath);
        using var trace = directory.CapturePublisherTrace();
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = directory.Path,
            OutputProfile = LivePhotoBox.Services.ProductSelectionAdapter.Merge(2, 0),
            OutputFilePath = outputPath,
            MaxDegreeOfParallelism = 1,
            TaskStartInterval = TimeSpan.Zero,
            OverwriteExisting = false
        };

        (bool IsSuccess, string Details) result = default;
        bool resultCaptured = false;
        await directory.ObserveOperationAsync("ProcessSinglePairAsync(missing-sources)", async () =>
        {
            result = await LivePhotoMergeRunnerService.ProcessSinglePairAsync(
                Path.Combine(directory.Path, "missing.jpg"),
                Path.Combine(directory.Path, "missing.mp4"),
                "missing",
                taskIndex: 1,
                options: options,
                tempDir: directory.Path,
                token: CancellationToken.None);
            resultCaptured = true;
        });

        Assert.True(resultCaptured);
        Assert.False(result.IsSuccess);
        FileSnapshot after = CaptureFile(outputPath);
        Assert.Equal(foreign, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(originalTarget.Sha256, after.Sha256);
        Assert.Equal(originalTarget.Identity, after.Identity);
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "RealSamples")]
    [Trait("P7", "R2-Merge-Runner-TempOwnership")]
    public async Task Runner_RunAsyncSuccessPreservesPreexistingTempTree()
    {
        using var directory = new TemporaryDirectory("runner-runasync-success-preserves-temp");
        string imagePath = TestSampleResolver.ResolveSample("苹果-双文件.JPG");
        string videoPath = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        FileSnapshot imageBefore = directory.TrackFile("real-apple-source-image-before", imagePath);
        FileSnapshot videoBefore = directory.TrackFile("real-apple-source-video-before", videoPath);
        string outputDirectory = Path.Combine(directory.Path, "runner-output");
        Directory.CreateDirectory(outputDirectory);
        PreexistingRunnerTempTree tempTree = CreatePreexistingRunnerTempTree(directory, outputDirectory);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.RunAsync",
            outcome = "real Apple pair reaches normal merge publication",
            sourceImage = imagePath,
            sourceVideo = videoPath,
            imageBefore,
            videoBefore,
            preexistingTempTree = tempTree
        });

        var options = CreateTopLevelRunnerOptions(outputDirectory);
        var task = CreateRunnerTask(imagePath, videoPath, "runner-temp-success");
        bool? completedSuccess = null;
        string? completedDetails = null;
        int completedCount = 0;
        string? publishedPath = null;
        FileSnapshot? outputBefore = null;
        using var pauseEvent = new ManualResetEventSlim(initialState: true);
        using var trace = directory.CapturePublisherTrace((publication, _) =>
        {
            if (publication.Boundary == SplitPublicationBoundary.BeforeMissingTargetPublication)
            {
                publishedPath = publication.FinalPath;
                outputBefore = directory.TrackFile("top-level-run-output-before-publication", publication.FinalPath);
            }
            return Task.CompletedTask;
        });

        await directory.ObserveOperationAsync("RunAsync(real-success)", () => LivePhotoMergeRunnerService.RunAsync(
            new IMergeTaskInfo[] { task },
            options,
            pauseEvent,
            CancellationToken.None,
            onTaskStarted: null,
            onTaskCompleted: (_, success, details, count) =>
            {
                completedSuccess = success;
                completedDetails = details;
                completedCount = count;
            }));

        FileSnapshot imageAfter = CaptureFile(imagePath);
        FileSnapshot videoAfter = CaptureFile(videoPath);
        FileSnapshot? outputAfter = publishedPath is null ? null : CaptureFile(publishedPath);
        object tempTreeAfter = AssertPreexistingRunnerTempTreePreserved(tempTree);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.RunAsync",
            outcome = "success",
            completedSuccess,
            completedDetails,
            completedCount,
            publishedPath,
            outputBefore,
            outputAfter,
            preexistingTempTree = tempTree,
            tempTreeAfter,
            imageBefore,
            imageAfter,
            videoBefore,
            videoAfter
        });

        Assert.True(completedSuccess == true, completedDetails);
        Assert.Equal(1, completedCount);
        Assert.NotNull(publishedPath);
        Assert.NotNull(outputBefore);
        Assert.False(outputBefore!.Exists);
        Assert.NotNull(outputAfter);
        Assert.True(outputAfter!.Exists);
        Assert.True(outputAfter.Length > 0);
        Assert.Equal(imageBefore.Sha256, imageAfter.Sha256);
        Assert.Equal(imageBefore.Identity, imageAfter.Identity);
        Assert.Equal(videoBefore.Sha256, videoAfter.Sha256);
        Assert.Equal(videoBefore.Identity, videoAfter.Identity);
        AssertNoTransactionArtifacts(outputDirectory);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "RealSamples")]
    [Trait("P7", "R2-Merge-Runner-TempOwnership")]
    public async Task Runner_RunAsyncPairFailurePreservesPreexistingTempTreeAndSource()
    {
        using var directory = new TemporaryDirectory("runner-runasync-failure-preserves-temp");
        string imagePath = TestSampleResolver.ResolveSample("苹果-双文件.JPG");
        string missingVideoPath = Path.Combine(directory.Path, "missing-paired-video.mov");
        FileSnapshot imageBefore = directory.TrackFile("real-apple-source-image-before", imagePath);
        FileSnapshot missingVideoBefore = directory.TrackFile("missing-paired-video-before", missingVideoPath);
        string outputDirectory = Path.Combine(directory.Path, "runner-output");
        Directory.CreateDirectory(outputDirectory);
        PreexistingRunnerTempTree tempTree = CreatePreexistingRunnerTempTree(directory, outputDirectory);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.RunAsync",
            outcome = "expected pair preprocessing failure from absent secondary video",
            sourceImage = imagePath,
            missingVideoPath,
            imageBefore,
            missingVideoBefore,
            preexistingTempTree = tempTree
        });

        var options = CreateTopLevelRunnerOptions(outputDirectory);
        var task = CreateRunnerTask(imagePath, missingVideoPath, "runner-temp-failure");
        bool? completedSuccess = null;
        string? completedDetails = null;
        int completedCount = 0;
        using var pauseEvent = new ManualResetEventSlim(initialState: true);

        await directory.ObserveOperationAsync("RunAsync(pair-failure)", () => LivePhotoMergeRunnerService.RunAsync(
            new IMergeTaskInfo[] { task },
            options,
            pauseEvent,
            CancellationToken.None,
            onTaskStarted: null,
            onTaskCompleted: (_, success, details, count) =>
            {
                completedSuccess = success;
                completedDetails = details;
                completedCount = count;
            }));

        FileSnapshot imageAfter = CaptureFile(imagePath);
        FileSnapshot missingVideoAfter = CaptureFile(missingVideoPath);
        object tempTreeAfter = AssertPreexistingRunnerTempTreePreserved(tempTree);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.RunAsync",
            outcome = "pair failure returned through completion callback",
            completedSuccess,
            completedDetails,
            completedCount,
            preexistingTempTree = tempTree,
            tempTreeAfter,
            imageBefore,
            imageAfter,
            missingVideoBefore,
            missingVideoAfter
        });

        Assert.Equal(false, completedSuccess);
        Assert.False(string.IsNullOrWhiteSpace(completedDetails));
        Assert.Equal(1, completedCount);
        Assert.Equal(imageBefore.Sha256, imageAfter.Sha256);
        Assert.Equal(imageBefore.Identity, imageAfter.Identity);
        Assert.Equal(missingVideoBefore.Exists, missingVideoAfter.Exists);
        Assert.Equal(missingVideoBefore.Identity, missingVideoAfter.Identity);
        Assert.Empty(Directory.GetFiles(outputDirectory, "*", SearchOption.TopDirectoryOnly));
        AssertNoTransactionArtifacts(outputDirectory);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "R2")]
    [Trait("Category", "RealSamples")]
    [Trait("P7", "R2-Merge-Runner-TempOwnership")]
    public async Task Runner_RunAsyncCancellationPreservesPreexistingTempTreeAndSources()
    {
        using var directory = new TemporaryDirectory("runner-runasync-cancel-preserves-temp");
        string imagePath = TestSampleResolver.ResolveSample("苹果-双文件.JPG");
        string videoPath = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        FileSnapshot imageBefore = directory.TrackFile("real-apple-source-image-before", imagePath);
        FileSnapshot videoBefore = directory.TrackFile("real-apple-source-video-before", videoPath);
        string outputDirectory = Path.Combine(directory.Path, "runner-output");
        Directory.CreateDirectory(outputDirectory);
        PreexistingRunnerTempTree tempTree = CreatePreexistingRunnerTempTree(directory, outputDirectory);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.RunAsync",
            outcome = "pre-cancelled before task processing",
            sourceImage = imagePath,
            sourceVideo = videoPath,
            imageBefore,
            videoBefore,
            preexistingTempTree = tempTree
        });

        var options = CreateTopLevelRunnerOptions(outputDirectory);
        var task = CreateRunnerTask(imagePath, videoPath, "runner-temp-cancel");
        using var pauseEvent = new ManualResetEventSlim(initialState: true);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => directory.ObserveOperationAsync(
            "RunAsync(pre-cancelled)",
            () => LivePhotoMergeRunnerService.RunAsync(
                new IMergeTaskInfo[] { task },
                options,
                pauseEvent,
                cancellation.Token,
                onTaskStarted: null,
                onTaskCompleted: null)));

        FileSnapshot imageAfter = CaptureFile(imagePath);
        FileSnapshot videoAfter = CaptureFile(videoPath);
        object tempTreeAfter = AssertPreexistingRunnerTempTreePreserved(tempTree);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.RunAsync",
            outcome = "cancelled before task processing",
            preexistingTempTree = tempTree,
            tempTreeAfter,
            imageBefore,
            imageAfter,
            videoBefore,
            videoAfter
        });

        Assert.Equal(imageBefore.Sha256, imageAfter.Sha256);
        Assert.Equal(imageBefore.Identity, imageAfter.Identity);
        Assert.Equal(videoBefore.Sha256, videoAfter.Sha256);
        Assert.Equal(videoBefore.Identity, videoAfter.Identity);
        Assert.Empty(Directory.GetFiles(outputDirectory, "*", SearchOption.TopDirectoryOnly));
        AssertNoTransactionArtifacts(outputDirectory);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("P7", "R2-Merge-Runner-NoOverwrite")]
    public async Task Runner_NoOverwritePublishesToCandidateWithoutCreatingReservationPlaceholder()
    {
        using var directory = new TemporaryDirectory("runner-no-overwrite-success");
        string imagePath = TestSampleResolver.ResolveSample("苹果-双文件.JPG");
        string videoPath = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        FileSnapshot imageBefore = directory.TrackFile("real-apple-source-image-before", imagePath);
        FileSnapshot videoBefore = directory.TrackFile("real-apple-source-video-before", videoPath);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.ProcessSinglePairAsync",
            sourceImageName = "苹果-双文件.JPG",
            sourceVideoName = "苹果-双文件.MOV",
            fixturePurpose = "Pass the original valid Apple dual-file pair through production Native inspection and cleaning."
        });
        string outputDirectory = Path.Combine(directory.Path, "runner-output");
        Directory.CreateDirectory(outputDirectory);
        string? candidatePath = null;
        FileSnapshot? candidateBefore = null;
        using var trace = directory.CapturePublisherTrace((publication, _) =>
        {
            if (publication.Boundary == SplitPublicationBoundary.BeforeMissingTargetPublication)
            {
                Assert.Null(candidatePath);
                string finalPath = publication.FinalPath;
                candidatePath = finalPath;
                FileSnapshot before = directory.TrackFile("candidate-output-before-publish", finalPath);
                candidateBefore = before;
                Assert.False(before.Exists);
            }
            return Task.CompletedTask;
        });
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = outputDirectory,
            OutputProfile = LivePhotoBox.Services.ProductSelectionAdapter.Merge(2, ProtocolFormatMatrix.FormatJpgMov),
            NamingRuleIndex = 0,
            MaxDegreeOfParallelism = 1,
            TaskStartInterval = TimeSpan.Zero,
            OverwriteExisting = false
        };

        (bool IsSuccess, string Details) result = default;
        await directory.ObserveOperationAsync("ProcessSinglePairAsync(no-overwrite-success)", async () =>
        {
            result = await LivePhotoMergeRunnerService.ProcessSinglePairAsync(
                imagePath,
                videoPath,
                "runner-no-overwrite",
                taskIndex: 1,
                options: options,
                tempDir: Path.Combine(directory.Path, "merge-temp"),
                token: CancellationToken.None);
        });

        FileSnapshot imageAfter = CaptureFile(imagePath);
        FileSnapshot videoAfter = CaptureFile(videoPath);
        Assert.True(result.IsSuccess, result.Details);
        Assert.NotNull(candidatePath);
        Assert.NotNull(candidateBefore);
        FileSnapshot outputAfter = CaptureFile(candidatePath!);
        Assert.True(outputAfter.Exists);
        Assert.True(outputAfter.Length > 0);
        Assert.NotNull(outputAfter.Identity);
        Assert.Equal(imageBefore.Sha256, imageAfter.Sha256);
        Assert.Equal(imageBefore.Identity, imageAfter.Identity);
        Assert.Equal(videoBefore.Sha256, videoAfter.Sha256);
        Assert.Equal(videoBefore.Identity, videoAfter.Identity);
        AssertNoTransactionArtifacts(outputDirectory);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.ProcessSinglePairAsync",
            sourceImageName = "苹果-双文件.JPG",
            sourceVideoName = "苹果-双文件.MOV",
            fixturePurpose = "Pass the original valid Apple dual-file pair through production Native inspection and cleaning.",
            overwriteExisting = false,
            result = new { result.IsSuccess, result.Details },
            candidatePath,
            candidateBefore,
            outputAfter,
            imageBefore,
            imageAfter,
            videoBefore,
            videoAfter
        });
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("P7", "R2-Merge-Runner-NoOverwrite")]
    public async Task Runner_NoOverwriteForeignArrivalAtPublicationIsPreserved()
    {
        using var directory = new TemporaryDirectory("runner-no-overwrite-foreign-race");
        string imagePath = TestSampleResolver.ResolveSample("苹果-双文件.JPG");
        string videoPath = TestSampleResolver.ResolveSample("苹果-双文件.MOV");
        FileSnapshot imageBefore = directory.TrackFile("real-apple-source-image-before", imagePath);
        FileSnapshot videoBefore = directory.TrackFile("real-apple-source-video-before", videoPath);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.ProcessSinglePairAsync",
            sourceImageName = "苹果-双文件.JPG",
            sourceVideoName = "苹果-双文件.MOV",
            fixturePurpose = "Pass the original valid Apple dual-file pair through production Native inspection and cleaning."
        });
        string outputDirectory = Path.Combine(directory.Path, "runner-output");
        Directory.CreateDirectory(outputDirectory);
        byte[] foreignBytes = [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E, 0x2D, 0x52, 0x41, 0x43, 0x45];
        string? candidatePath = null;
        FileSnapshot? candidateBefore = null;
        FileSnapshot? foreignBaseline = null;
        bool foreignCreated = false;
        using var trace = directory.CapturePublisherTrace((publication, _) =>
        {
            if (publication.Boundary == SplitPublicationBoundary.BeforeMissingTargetPublication && !foreignCreated)
            {
                string finalPath = publication.FinalPath;
                candidatePath = finalPath;
                FileSnapshot before = directory.TrackFile("candidate-output-before-foreign-arrival", finalPath);
                candidateBefore = before;
                Assert.False(before.Exists);
                using (var output = new FileStream(finalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(foreignBytes);
                    output.Flush(flushToDisk: true);
                }
                foreignBaseline = CaptureFile(finalPath);
                foreignCreated = true;
            }
            return Task.CompletedTask;
        });
        var options = new LivePhotoMergeRunOptions
        {
            OutputDirectory = outputDirectory,
            OutputProfile = LivePhotoBox.Services.ProductSelectionAdapter.Merge(2, ProtocolFormatMatrix.FormatJpgMov),
            NamingRuleIndex = 0,
            MaxDegreeOfParallelism = 1,
            TaskStartInterval = TimeSpan.Zero,
            OverwriteExisting = false
        };

        (bool IsSuccess, string Details) result = default;
        await directory.ObserveOperationAsync("ProcessSinglePairAsync(no-overwrite-foreign-race)", async () =>
        {
            result = await LivePhotoMergeRunnerService.ProcessSinglePairAsync(
                imagePath,
                videoPath,
                "runner-no-overwrite-race",
                taskIndex: 1,
                options: options,
                tempDir: Path.Combine(directory.Path, "merge-temp"),
                token: CancellationToken.None);
        });

        FileSnapshot imageAfter = CaptureFile(imagePath);
        FileSnapshot videoAfter = CaptureFile(videoPath);
        Assert.True(foreignCreated);
        Assert.False(result.IsSuccess, result.Details);
        Assert.NotNull(candidatePath);
        Assert.NotNull(candidateBefore);
        Assert.NotNull(foreignBaseline);
        FileSnapshot foreignAfter = CaptureFile(candidatePath!);
        Assert.Equal(foreignBytes, await File.ReadAllBytesAsync(candidatePath!));
        Assert.Equal(foreignBaseline.Sha256, foreignAfter.Sha256);
        Assert.Equal(foreignBaseline.Identity, foreignAfter.Identity);
        Assert.Equal(imageBefore.Sha256, imageAfter.Sha256);
        Assert.Equal(imageBefore.Identity, imageAfter.Identity);
        Assert.Equal(videoBefore.Sha256, videoAfter.Sha256);
        Assert.Equal(videoBefore.Identity, videoAfter.Identity);
        AssertNoTransactionArtifacts(outputDirectory);
        directory.SetContext(new
        {
            operation = "LivePhotoMergeRunnerService.ProcessSinglePairAsync",
            sourceImageName = "苹果-双文件.JPG",
            sourceVideoName = "苹果-双文件.MOV",
            fixturePurpose = "Pass the original valid Apple dual-file pair through production Native inspection and cleaning.",
            overwriteExisting = false,
            result = new { result.IsSuccess, result.Details },
            candidatePath,
            candidateBefore,
            foreignBaseline,
            foreignAfter,
            imageBefore,
            imageAfter,
            videoBefore,
            videoAfter
        });
        directory.MarkAssertionsPassed();
    }

    [Theory]
    [InlineData("荣耀.jpg", 2, "GCamera:MotionPhoto")]
    [InlineData("三星.jpg", 5, "SEFH")]
    [InlineData("华为-Mate80.jpg", 6, "LIVE_")]
    [Trait("Category", "RealSamples")]
    [Trait("P7", "R2-Merge-RealSample")]
    public async Task WriteLivePhotoAsync_RealSampleWriterRoutesPublishProtocolOutput(
        string sampleName,
        int protocolIndex,
        string expectedMarker)
    {
        using var directory = new TemporaryDirectory(
            $"real-success-{Path.GetFileNameWithoutExtension(sampleName)}-protocol-{protocolIndex}");
        string samplePath = TestSampleResolver.ResolveSample(sampleName);
        FileSnapshot sampleBefore = directory.TrackFile("real-sample-source-before", samplePath);
        directory.SetContext(new
        {
            operation = "LivePhotoSplitService.SplitAsync then LivePhotoMergeService.WriteLivePhotoAsync",
            sampleName,
            protocolIndex,
            expectedMarker
        });
        var split = await LivePhotoSplitService.SplitAsync(
            samplePath,
            directory.Path,
            ProtocolFormatMatrix.SplitProtocolNone,
            ProtocolFormatMatrix.SplitFormatKeep,
            CancellationToken.None,
            outputBaseName: "neutral-" + protocolIndex);
        directory.TrackFile("neutral-image-input", split.ImageOutputPath);
        directory.TrackFile("neutral-video-input", split.VideoOutputPath);
        string outputPath = Path.Combine(directory.Path, "merged-" + protocolIndex + ".jpg");
        directory.TrackFile("merged-output-before", outputPath);
        using var trace = directory.CapturePublisherTrace();

        await directory.ObserveOperationAsync($"WriteLivePhotoAsync(real-{protocolIndex})", () => LivePhotoMergeService.WriteLivePhotoAsync(
            split.ImageOutputPath,
            split.VideoOutputPath,
            outputPath,
            selectedModeIndex: protocolIndex,
            token: CancellationToken.None,
            outputFormatIndex: ProtocolFormatMatrix.FormatJpgMp4));

        byte[] output = await File.ReadAllBytesAsync(outputPath);
        Assert.True(output.Length > new FileInfo(split.ImageOutputPath).Length);
        Assert.True(output.AsSpan(0, 2).SequenceEqual(new byte[] { 0xFF, 0xD8 }));
        var observed = await new LivePhotoBox.Media.Inspection.SourceInspector().InspectAsync(outputPath);
        Assert.Equal(protocolIndex switch { 2 => SourceProtocol.GoogleMotionPhotoV2, 5 => SourceProtocol.SamsungMotionPhotoJpeg, 6 => SourceProtocol.HuaweiMovingPhoto, _ => throw new InvalidOperationException() }, observed.Protocol);
        if (protocolIndex != 2) Assert.True(ContainsBytes(output, Encoding.ASCII.GetBytes(expectedMarker)));
        FileSnapshot sampleAfter = CaptureFile(samplePath);
        Assert.Equal(sampleBefore.Sha256, sampleAfter.Sha256);
        Assert.Equal(sampleBefore.Identity, sampleAfter.Identity);

        if (protocolIndex == 6)
        {
            byte[] tail = output.AsSpan(output.Length - 60).ToArray();
            Assert.NotNull(observed.MotionVideo);
            long liveValue = observed.MotionVideo.ByteLength + 20;
            Assert.True(ContainsBytes(tail, Encoding.ASCII.GetBytes($"LIVE_{liveValue}")));
            Assert.Equal(output.LongLength - 60, observed.MotionVideo.ByteOffset + observed.MotionVideo.ByteLength);
        }
        else if (protocolIndex == 5)
        {
            Assert.Equal("SEFT", Encoding.ASCII.GetString(output, output.Length - 4, 4));
        }

        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    [Trait("P7", "R2-Merge-RealSample")]
    public async Task WriteLivePhotoAsync_RealSampleFailureRestoresExactOldTarget()
    {
        using var directory = new TemporaryDirectory("real-rollback-honor");
        string samplePath = TestSampleResolver.ResolveSample("荣耀.jpg");
        FileSnapshot sampleBefore = directory.TrackFile("real-sample-source-before", samplePath);
        directory.SetContext(new
        {
            operation = "LivePhotoSplitService.SplitAsync then LivePhotoMergeService.WriteLivePhotoAsync",
            sampleName = "荣耀.jpg",
            protocolIndex = 2,
            rollbackBoundary = SplitPublicationBoundary.AfterTargetMutation.ToString()
        });
        var split = await LivePhotoSplitService.SplitAsync(
            samplePath,
            directory.Path,
            ProtocolFormatMatrix.SplitProtocolNone,
            ProtocolFormatMatrix.SplitFormatKeep,
            CancellationToken.None,
            outputBaseName: "neutral-rollback");
        directory.TrackFile("neutral-image-input", split.ImageOutputPath);
        directory.TrackFile("neutral-video-input", split.VideoOutputPath);
        string outputPath = Path.Combine(directory.Path, "existing.jpg");
        byte[] original = [0x31, 0x32, 0x33, 0xA1, 0xB2];
        await File.WriteAllBytesAsync(outputPath, original);
        FileSnapshot originalTarget = directory.TrackFile("preexisting-real-route-output", outputPath);
        using var trace = directory.CapturePublisherTrace((publication, _) =>
            publication.Boundary == SplitPublicationBoundary.AfterTargetMutation
                ? Task.FromException(new IOException("Injected post-mutation interruption."))
                : Task.CompletedTask);

        await Assert.ThrowsAsync<IOException>(() => directory.ObserveOperationAsync(
            "WriteLivePhotoAsync(real-honor-rollback)", () => LivePhotoMergeService.WriteLivePhotoAsync(
                split.ImageOutputPath,
                split.VideoOutputPath,
                outputPath,
                selectedModeIndex: 2,
                token: CancellationToken.None,
                outputFormatIndex: ProtocolFormatMatrix.FormatJpgMp4)));

        FileSnapshot targetAfter = CaptureFile(outputPath);
        FileSnapshot sampleAfter = CaptureFile(samplePath);
        Assert.Equal(original, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(originalTarget.Sha256, targetAfter.Sha256);
        Assert.Equal(originalTarget.Identity, targetAfter.Identity);
        Assert.Equal(sampleBefore.Sha256, sampleAfter.Sha256);
        Assert.Equal(sampleBefore.Identity, sampleAfter.Identity);
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    public static IEnumerable<object[]> SourceAliasCases()
    {
        foreach (string route in new[] { "live", "rebuilt" })
        foreach (string sourceRole in new[] { "image", "video" })
        foreach (string aliasKind in new[] { "canonical-path", "hardlink" })
            yield return [route, sourceRole, aliasKind];
    }

    [Fact]
    [Trait("Category", "R2")]
    public void HistoricalRawMergeRoutes_AreAbsentFromLivePhotoMergeService()
    {
        const BindingFlags AllStaticAndInstance =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        Assert.Null(typeof(LivePhotoMergeService).GetMethod("WriteNativeAsync", AllStaticAndInstance));
        Assert.Null(typeof(LivePhotoMergeService).GetMethod("WriteHuaweiNativeAsync", AllStaticAndInstance));
        Assert.Null(typeof(LivePhotoMergeService).GetMethod("PatchMp4TooAtom", AllStaticAndInstance));
    }

    [Theory]
    [MemberData(nameof(SourceAliasCases))]
    [Trait("Category", "R2")]
    public async Task MergeWriter_SourceDestinationAliasFailsBeforeStagingAndPreservesIdentity(
        string route,
        string sourceRole,
        string aliasKind)
    {
        using var directory = new TemporaryDirectory($"alias-{route}-{sourceRole}-{aliasKind}");
        (string imagePath, string videoPath, _) = CreateInputs(directory.Path);
        string aliasedSource = sourceRole == "image" ? imagePath : videoPath;
        string targetPath;
        if (aliasKind == "canonical-path")
        {
            // The spelling differs, but Path.GetFullPath resolves it to the source path.
            targetPath = Path.Combine(directory.Path, ".", Path.GetFileName(aliasedSource));
        }
        else
        {
            targetPath = Path.Combine(directory.Path, "hardlink-target.jpg");
            if (!MergeTestNative.CreateHardLinkW(targetPath, aliasedSource, IntPtr.Zero))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    $"Unable to create the required hard-link alias from '{aliasedSource}' to '{targetPath}'.");
            }
        }
        // The hard-link fixture changes the source object's link count. Capture
        // the mutation baseline after fixture creation so the operation under
        // test is compared against the exact state it receives.
        FileSnapshot imageBefore = directory.TrackFile("image-input-before-writer", imagePath);
        FileSnapshot videoBefore = directory.TrackFile("video-input-before-writer", videoPath);
        FileSnapshot targetBefore = directory.TrackFile("aliased-output-before", targetPath);
        WindowsFileIdentity expectedSourceIdentity = sourceRole == "image"
            ? imageBefore.Identity!
            : videoBefore.Identity!;
        Assert.Equal(expectedSourceIdentity, targetBefore.Identity);
        directory.SetContext(new
        {
            route,
            sourceRole,
            aliasKind,
            imagePath,
            videoPath,
            targetPath,
            expectedAliasIdentity = targetBefore.Identity
        });
        using var trace = directory.CapturePublisherTrace();

        var failure = await Record.ExceptionAsync(() => directory.ObserveOperationAsync(
            $"MergeAlias({route},{sourceRole},{aliasKind})",
            () => InvokeWriterRouteAsync(route, imagePath, videoPath, targetPath)));
        Assert.IsType<IOException>(failure);

        FileSnapshot imageAfter = CaptureFile(imagePath);
        FileSnapshot videoAfter = CaptureFile(videoPath);
        FileSnapshot targetAfter = CaptureFile(targetPath);
        Assert.Equal(imageBefore.Sha256, imageAfter.Sha256);
        Assert.Equal(imageBefore.Identity, imageAfter.Identity);
        Assert.Equal(videoBefore.Sha256, videoAfter.Sha256);
        Assert.Equal(videoBefore.Identity, videoAfter.Identity);
        Assert.Equal(targetBefore.Sha256, targetAfter.Sha256);
        Assert.Equal(targetBefore.Identity, targetAfter.Identity);
        Assert.Empty(directory.PublisherTrace);
        AssertNoTransactionArtifacts(directory.Path);
        directory.MarkAssertionsPassed();
    }

    private static Task InvokeWriterRouteAsync(
        string route,
        string imagePath,
        string videoPath,
        string targetPath)
    {
        return route switch
        {
            "live" => LivePhotoMergeService.WriteLivePhotoAsync(
                imagePath,
                videoPath,
                targetPath,
                selectedModeIndex: 2,
                token: CancellationToken.None,
                outputFormatIndex: ProtocolFormatMatrix.FormatJpgMp4),
            "rebuilt" => LivePhotoMergeService.WriteLivePhotoRebuiltAsync(
                imagePath,
                videoPath,
                targetPath,
                selectedModeIndex: 2,
                token: CancellationToken.None,
                presentationTimestampUs: 0,
                outputFormatIndex: ProtocolFormatMatrix.FormatJpgMp4,
                overwriteExisting: true,
                testHook: null),
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, "Unknown merge writer route.")
        };
    }

    private static LivePhotoMergeRunOptions CreateTopLevelRunnerOptions(string outputDirectory) => new()
    {
        OutputDirectory = outputDirectory,
        OutputProfile = LivePhotoBox.Services.ProductSelectionAdapter.Merge(2, ProtocolFormatMatrix.FormatJpgMov),
        NamingRuleIndex = 0,
        MaxDegreeOfParallelism = 1,
        TaskStartInterval = TimeSpan.Zero,
        OverwriteExisting = false
    };

    private static TestMergeTask CreateRunnerTask(string imagePath, string videoPath, string baseName) => new()
    {
        Index = 1,
        ImagePath = imagePath,
        VideoPath = videoPath,
        BaseName = baseName
    };

    private static PreexistingRunnerTempTree CreatePreexistingRunnerTempTree(
        TemporaryDirectory evidence,
        string outputDirectory)
    {
        string tempDirectory = Path.Combine(outputDirectory, "Temp");
        string foreignDirectory = Path.Combine(tempDirectory, "foreign-child");
        string sentinelPath = Path.Combine(tempDirectory, "sentinel.bin");
        string foreignPath = Path.Combine(foreignDirectory, "foreign.bin");
        byte[] sentinelBytes = [0x54, 0x45, 0x4D, 0x50, 0x2D, 0x53, 0x45, 0x4E, 0x54, 0x49, 0x4E, 0x45, 0x4C];
        byte[] foreignBytes = [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E, 0x2D, 0x43, 0x48, 0x49, 0x4C, 0x44];
        Directory.CreateDirectory(foreignDirectory);
        File.WriteAllBytes(sentinelPath, sentinelBytes);
        File.WriteAllBytes(foreignPath, foreignBytes);
        FileSnapshot sentinelBefore = evidence.TrackFile("preexisting-runner-temp-sentinel-before", sentinelPath);
        FileSnapshot foreignBefore = evidence.TrackFile("preexisting-runner-temp-foreign-child-before", foreignPath);
        Assert.NotNull(sentinelBefore.Identity);
        Assert.NotNull(foreignBefore.Identity);
        return new PreexistingRunnerTempTree(
            tempDirectory,
            foreignDirectory,
            sentinelPath,
            sentinelBytes,
            sentinelBefore,
            foreignPath,
            foreignBytes,
            foreignBefore);
    }

    private static object AssertPreexistingRunnerTempTreePreserved(PreexistingRunnerTempTree before)
    {
        Assert.True(Directory.Exists(before.TempDirectory));
        Assert.True(Directory.Exists(before.ForeignDirectory));
        Assert.Equal(before.SentinelBytes, File.ReadAllBytes(before.SentinelPath));
        Assert.Equal(before.ForeignBytes, File.ReadAllBytes(before.ForeignPath));
        FileSnapshot sentinelAfter = CaptureFile(before.SentinelPath);
        FileSnapshot foreignAfter = CaptureFile(before.ForeignPath);
        Assert.Equal(before.SentinelBefore.Sha256, sentinelAfter.Sha256);
        Assert.Equal(before.SentinelBefore.Identity, sentinelAfter.Identity);
        Assert.Equal(before.ForeignBefore.Sha256, foreignAfter.Sha256);
        Assert.Equal(before.ForeignBefore.Identity, foreignAfter.Identity);
        return new { sentinelAfter, foreignAfter };
    }

    private sealed record PreexistingRunnerTempTree(
        string TempDirectory,
        string ForeignDirectory,
        string SentinelPath,
        byte[] SentinelBytes,
        FileSnapshot SentinelBefore,
        string ForeignPath,
        byte[] ForeignBytes,
        FileSnapshot ForeignBefore);

    private sealed class TestMergeTask : IMergeTaskInfo
    {
        public required int Index { get; init; }
        public required string ImagePath { get; init; }
        public required string VideoPath { get; init; }
        public required string BaseName { get; init; }
        public ProcessStatus Status { get; set; } = ProcessStatus.Pending;
        public string Details { get; set; } = string.Empty;
    }

    private static (string ImagePath, string VideoPath, byte[] VideoBytes) CreateInputs(string root)
    {
        string imagePath = Path.Combine(root, "input.jpg");
        string videoPath = Path.Combine(root, "input.mp4");
        // The compatibility API now runs real media validation. Keep all
        // transaction assertions, using decodable fixtures instead of box shells.
        byte[] videoBytes = File.ReadAllBytes(Path.Combine(P9TargetTestInputs.Root, "neutral.mp4"));
        File.Copy(Path.Combine(P9TargetTestInputs.Root, "neutral.jpg"), imagePath);
        File.WriteAllBytes(videoPath, videoBytes);
        return (imagePath, videoPath, videoBytes);
    }

    private static byte[] Mp4MediaPayload(ReadOnlySpan<byte> movie)
    {
        using var payload = new MemoryStream();
        for (int offset = 0; offset < movie.Length;)
        {
            Assert.True(movie.Length - offset >= 8);
            int length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(movie[offset..]));
            Assert.InRange(length, 8, movie.Length - offset);
            if (movie.Slice(offset + 4, 4).SequenceEqual("mdat"u8)) payload.Write(movie.Slice(offset + 8, length - 8));
            offset += length;
        }
        Assert.True(payload.Length > 0);
        return payload.ToArray();
    }

    private static void AssertNoTransactionArtifacts(string directory)
    {
        string[] leftovers = Directory.GetFiles(directory, ".lpb-split-*.tmp", SearchOption.TopDirectoryOnly);
        Assert.Empty(leftovers);
    }

    private static FileSnapshot CaptureFile(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            return new FileSnapshot(fullPath, false, null, null, null, null);

        long? length = null;
        string? sha256 = null;
        string? contentFailure = null;
        try
        {
            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            length = stream.Length;
            sha256 = Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception exception)
        {
            contentFailure = exception.GetType().FullName + ": " + exception.Message;
        }

        WindowsFileIdentity? identity = null;
        string? identityFailure = null;
        try
        {
            identity = WindowsFileIdentity.Capture(fullPath);
        }
        catch (Exception exception)
        {
            identityFailure = exception.GetType().FullName + ": " + exception.Message;
        }

        return new FileSnapshot(fullPath, true, length, sha256, identity, contentFailure ?? identityFailure);
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        return haystack.AsSpan().IndexOf(needle) >= 0;
    }

    private sealed record FileSnapshot(
        string Path,
        bool Exists,
        long? Length,
        string? Sha256,
        WindowsFileIdentity? Identity,
        string? CaptureFailure);

    private sealed record TrackedFile(string Role, FileSnapshot Before);

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly List<TrackedFile> _trackedFiles = [];
        private readonly List<object> _operationResults = [];
        private readonly List<SplitPublicationTraceEvent> _publisherTrace = [];
        private bool _assertionsPassed;
        private object? _context;
        private bool _disposed;

        public TemporaryDirectory([CallerMemberName] string? caseName = null)
        {
            CaseName = Sanitize(caseName ?? "merge-case");
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "lpb-p7r2-merge-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string CaseName { get; }

        public string Path { get; }

        public IReadOnlyList<SplitPublicationTraceEvent> PublisherTrace => _publisherTrace;

        public FileSnapshot TrackFile(string role, string path)
        {
            FileSnapshot before = CaptureFile(path);
            _trackedFiles.Add(new TrackedFile(role, before));
            return before;
        }

        public void SetContext(object context) => _context = context;

        public void MarkAssertionsPassed() => _assertionsPassed = true;

        public IDisposable CapturePublisherTrace(
            Func<SplitPublicationTraceEvent, CancellationToken, Task>? callback = null)
        {
            return new PublisherTraceScope(this, callback);
        }

        public async Task ObserveOperationAsync(string operation, Func<Task> invoke)
        {
            try
            {
                await invoke().ConfigureAwait(false);
                _operationResults.Add(new { operation, outcome = "returned-success" });
            }
            catch (Exception exception)
            {
                _operationResults.Add(new
                {
                    operation,
                    outcome = "threw",
                    failure = FailureEvidence(exception)
                });
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            try
            {
                FileSnapshot[] workspaceAfter = Directory.Exists(Path)
                    ? Directory.GetFiles(Path, "*", SearchOption.AllDirectories)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .Select(CaptureFile)
                        .ToArray()
                    : [];
                string[] residueAfter = Directory.Exists(Path)
                    ? Directory.GetFiles(Path, ".lpb-split-*.tmp", SearchOption.AllDirectories)
                        .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                    : [];
                var fileEvidence = _trackedFiles.Select(tracked => new
                {
                    tracked.Role,
                    tracked.Before,
                    After = CaptureFile(tracked.Before.Path)
                }).ToArray();

                WriteEvidence(CaseName, new
                {
                    schema = "P7-R2-Merge-Transaction-Evidence-v1",
                    caseName = CaseName,
                    workspace = Path,
                    assertionsPassed = _assertionsPassed,
                    context = _context,
                    operations = _operationResults,
                    trackedFiles = fileEvidence,
                    publisherTrace = _publisherTrace,
                    workspaceFilesAfter = workspaceAfter,
                    transactionResidueAfter = residueAfter
                });
            }
            finally
            {
                try
                {
                    if (Directory.Exists(Path))
                        Directory.Delete(Path, recursive: true);
                }
                catch
                {
                    // Evidence already contains the post-operation filesystem snapshot.
                }
            }
        }

        private void AddTrace(SplitPublicationTraceEvent publication) => _publisherTrace.Add(publication);

        private static void WriteEvidence(string caseName, object evidence)
        {
            string? configuredRoot = Environment.GetEnvironmentVariable("LPB_R2_EVIDENCE");
            if (string.IsNullOrWhiteSpace(configuredRoot))
                return;

            Directory.CreateDirectory(configuredRoot);
            string evidencePath = System.IO.Path.Combine(
                configuredRoot,
                "p7r2-merge-" + Sanitize(caseName) + ".json");
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(evidence, new JsonSerializerOptions { WriteIndented = true });
            using var output = new FileStream(evidencePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(json);
            output.Flush(flushToDisk: true);
        }

        private static string Sanitize(string value)
        {
            char[] invalid = System.IO.Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(value.Length);
            foreach (char character in value)
                builder.Append(char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '_');
            string result = new string(builder.ToString().Where(character => !invalid.Contains(character)).ToArray());
            return string.IsNullOrWhiteSpace(result) ? "merge-case" : result;
        }

        private sealed class PublisherTraceScope : IDisposable
        {
            private readonly TemporaryDirectory _owner;
            private readonly Func<SplitPublicationTraceEvent, CancellationToken, Task>? _callback;
            private readonly Func<SplitPublicationTraceEvent, CancellationToken, Task>? _previous;
            private bool _disposed;

            public PublisherTraceScope(
                TemporaryDirectory owner,
                Func<SplitPublicationTraceEvent, CancellationToken, Task>? callback)
            {
                _owner = owner;
                _callback = callback;
                _previous = WindowsSplitOutputPublisher.TestHook.Value;
                WindowsSplitOutputPublisher.TestHook.Value = OnTraceAsync;
            }

            private async Task OnTraceAsync(SplitPublicationTraceEvent publication, CancellationToken token)
            {
                _owner.AddTrace(publication);
                if (_callback is not null)
                    await _callback(publication, token).ConfigureAwait(false);
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                WindowsSplitOutputPublisher.TestHook.Value = _previous;
            }
        }
    }

    private static object FailureEvidence(Exception exception) => new
    {
        type = exception.GetType().FullName,
        message = exception.Message,
        hresult = exception.HResult,
        innerType = exception.InnerException?.GetType().FullName,
        innerMessage = exception.InnerException?.Message
    };

    private static class MergeTestNative
    {
        [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateHardLinkW(string linkPath, string existingPath, IntPtr securityAttributes);
    }
}

// ==================== Merged from Media/P7R2OutputTransactionTests.cs ====================

public sealed class P7R2OutputTransactionTests
{
    private const string AppleImageName = "苹果双文件.HEIC";
    private const string AppleVideoName = "苹果双文件.MOV";

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SplitPublisher_CancelAfterFirstTargetMutation_RestoresBothOriginalObjects()
    {
        using PreparedApplePair pair = await PrepareApplePairAsync();
        using var outputFixture = new TestFixtureWorkspace();
        string outputDirectory = Path.Combine(outputFixture.RootDirectory, "split-cancel-output");
        Directory.CreateDirectory(outputDirectory);
        string imageTarget = Path.Combine(outputDirectory, "foreign-image.heic");
        string videoTarget = Path.Combine(outputDirectory, "foreign-video.mov");
        await File.WriteAllBytesAsync(imageTarget, [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E, 0x2D, 0x49]);
        await File.WriteAllBytesAsync(videoTarget, [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E, 0x2D, 0x56]);

        File.SetAttributes(imageTarget, FileAttributes.Normal);
        var imageBefore = CaptureFile(imageTarget);
        var videoBefore = CaptureFile(videoTarget);
        using var cancellation = new CancellationTokenSource();
        bool targetSeamReached = false;
        Exception? failure = null;
        string? actualOutcome = null;

        Task OnPublicationTraceAsync(SplitPublicationTraceEvent trace, CancellationToken _)
        {
            if (!targetSeamReached &&
                trace.Boundary == SplitPublicationBoundary.AfterTargetMutation &&
                string.Equals(trace.FinalPath, imageTarget, StringComparison.OrdinalIgnoreCase))
            {
                targetSeamReached = true;
                cancellation.Cancel();
            }

            return Task.CompletedTask;
        }

        try
        {
            failure = await Record.ExceptionAsync(() => WindowsSplitOutputPublisher.PublishAsync(
                pair.Bundle.PrimaryImage.Path,
                pair.Bundle.MotionVideo!.Path,
                imageTarget,
                videoTarget,
                overwriteExisting: true,
                OnPublicationTraceAsync,
                cancellation.Token));

            actualOutcome = failure is OperationCanceledException
                ? "OperationCanceledException"
                : failure is null ? "ReturnedSuccess" : "UnexpectedException";

            Assert.True(targetSeamReached, "AfterTargetMutation was not reached for the first target.");
            Assert.True(cancellation.IsCancellationRequested);
            Assert.IsAssignableFrom<OperationCanceledException>(failure);
            Assert.Equal(imageBefore, CaptureFile(imageTarget));
            Assert.Equal(videoBefore, CaptureFile(videoTarget));
            Assert.Equal(pair.SourceHashesBefore.ToArray(), SnapshotHashes(pair.SourcePaths).ToArray());
            Assert.Empty(Directory.GetFiles(outputDirectory, ".lpb-split-*.tmp", SearchOption.TopDirectoryOnly));
            Assert.Equal(
                new[] { Path.GetFileName(imageTarget), Path.GetFileName(videoTarget) }.OrderBy(name => name, StringComparer.OrdinalIgnoreCase),
                Directory.GetFiles(outputDirectory).Select(Path.GetFileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            WriteEvidence("split-publisher-cancel-after-mutation", new
            {
                operation = "WindowsSplitOutputPublisher.PublishAsync",
                authority = pair.AuthorityEvidence,
                sourcePaths = pair.SourcePaths,
                sourceHashesBefore = pair.SourceHashesBefore,
                sourceHashesAfter = SnapshotHashes(pair.SourcePaths),
                targetSeam = new
                {
                    boundary = SplitPublicationBoundary.AfterTargetMutation.ToString(),
                    target = imageTarget,
                    reached = targetSeamReached,
                    cancellationRequested = cancellation.IsCancellationRequested,
                    hookThrows = false
                },
                actualOutcome,
                observedFailure = FailureEvidence(failure),
                targetsBefore = new { image = imageBefore, video = videoBefore },
                targetsAfter = new { image = TryCaptureFile(imageTarget), video = TryCaptureFile(videoTarget) },
                outputFilesAfter = SnapshotFiles(outputDirectory),
                ownedSplitResidueAfter = Directory.GetFiles(outputDirectory, ".lpb-split-*.tmp", SearchOption.TopDirectoryOnly)
            });
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task SplitPublisher_RealAclDenyCreateFiles_FailsAtStagingAndPreservesTargets()
    {
        using PreparedApplePair pair = await PrepareApplePairAsync();
        using var outputFixture = new TestFixtureWorkspace();
        string outputDirectory = Path.Combine(outputFixture.RootDirectory, "split-acl-output");
        Directory.CreateDirectory(outputDirectory);
        string imageTarget = Path.Combine(outputDirectory, "foreign-image.heic");
        string videoTarget = Path.Combine(outputDirectory, "foreign-video.mov");
        await File.WriteAllBytesAsync(imageTarget, [0x41, 0x43, 0x4C, 0x2D, 0x49]);
        await File.WriteAllBytesAsync(videoTarget, [0x41, 0x43, 0x4C, 0x2D, 0x56]);

        var imageBefore = CaptureFile(imageTarget);
        var videoBefore = CaptureFile(videoTarget);
        DirectorySecurity? originalAcl = null;
        Exception? aclProbeFailure = null;
        Exception? failure = null;
        string? actualOutcome = null;
        string probePath = Path.Combine(outputDirectory, "acl-create-probe.tmp");
        bool aclRestored = false;

        try
        {
            originalAcl = DenyCreateFiles(outputDirectory);
            aclProbeFailure = await Record.ExceptionAsync(() => File.WriteAllBytesAsync(probePath, [0x50]));
            Assert.IsType<UnauthorizedAccessException>(aclProbeFailure);
            Assert.False(File.Exists(probePath));

            failure = await Record.ExceptionAsync(() => WindowsSplitOutputPublisher.PublishAsync(
                pair.Bundle.PrimaryImage.Path,
                pair.Bundle.MotionVideo!.Path,
                imageTarget,
                videoTarget,
                overwriteExisting: true,
                testHook: null,
                CancellationToken.None));
            actualOutcome = failure is IOException ? "IOException" : failure is null ? "ReturnedSuccess" : "UnexpectedException";

            IOException stagingFailure = Assert.IsType<IOException>(failure);
            Assert.Contains("transaction-owned Split stage", stagingFailure.Message, StringComparison.OrdinalIgnoreCase);
            Win32Exception denied = Assert.IsType<Win32Exception>(stagingFailure.InnerException);
            Assert.Equal(5, denied.NativeErrorCode);
            Assert.Equal(imageBefore, CaptureFile(imageTarget));
            Assert.Equal(videoBefore, CaptureFile(videoTarget));
            Assert.Equal(pair.SourceHashesBefore.ToArray(), SnapshotHashes(pair.SourcePaths).ToArray());
            Assert.Empty(Directory.GetFiles(outputDirectory, ".lpb-split-*.tmp", SearchOption.TopDirectoryOnly));
        }
        finally
        {
            if (originalAcl is not null)
            {
                new DirectoryInfo(outputDirectory).SetAccessControl(originalAcl);
                aclRestored = string.Equals(
                    new DirectoryInfo(outputDirectory).GetAccessControl(AccessControlSections.Access)
                        .GetSecurityDescriptorSddlForm(AccessControlSections.Access),
                    originalAcl.GetSecurityDescriptorSddlForm(AccessControlSections.Access),
                    StringComparison.Ordinal);
            }

            WriteEvidence("split-publisher-acl-deny-staging", new
            {
                operation = "WindowsSplitOutputPublisher.PublishAsync",
                authority = pair.AuthorityEvidence,
                sourcePaths = pair.SourcePaths,
                sourceHashesBefore = pair.SourceHashesBefore,
                sourceHashesAfter = SnapshotHashes(pair.SourcePaths),
                fault = new
                {
                    kind = "RealWindowsAclDenyCreateFiles",
                    probePath,
                    probeFailure = FailureEvidence(aclProbeFailure),
                    verifiedDenied = aclProbeFailure is UnauthorizedAccessException,
                    expectedWin32AccessDenied = 5
                },
                actualOutcome,
                observedFailure = FailureEvidence(failure),
                targetsBefore = new { image = imageBefore, video = videoBefore },
                targetsAfter = new { image = TryCaptureFile(imageTarget), video = TryCaptureFile(videoTarget) },
                outputFilesAfter = SnapshotFiles(outputDirectory),
                ownedSplitResidueAfter = Directory.GetFiles(outputDirectory, ".lpb-split-*.tmp", SearchOption.TopDirectoryOnly),
                aclRestored
            });
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeImageCopy_PreCancelledAndOccupiedDestination_PreservesOutputAndCleansStage()
    {
        using PreparedApplePair pair = await PrepareApplePairAsync();
        using var outputFixture = new TestFixtureWorkspace();
        string outputDirectory = Path.Combine(outputFixture.RootDirectory, "image-copy-output");
        Directory.CreateDirectory(outputDirectory);
        string cancelledOutput = Path.Combine(outputDirectory, "cancelled.heic");
        string occupiedOutput = Path.Combine(outputDirectory, "foreign.heic");
        byte[] sentinel = [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E, 0x2D, 0x49, 0x4D, 0x47];
        await File.WriteAllBytesAsync(occupiedOutput, sentinel);
        var occupiedBefore = CaptureFile(occupiedOutput);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Exception? cancelFailure = null;
        Exception? collisionFailure = null;
        string? actualCancelOutcome = null;
        string? actualCollisionOutcome = null;

        try
        {
            cancelFailure = await Record.ExceptionAsync(() => NativeMediaService.ConvertImageAsync(
                pair.Bundle.PrimaryImage.Path,
                cancelledOutput,
                pair.Bundle.SourceFacts.PrimaryImage.Container,
                quality: 90,
                cancellation.Token));
            actualCancelOutcome = cancelFailure is OperationCanceledException
                ? "OperationCanceledException"
                : cancelFailure is null ? "ReturnedSuccess" : "UnexpectedException";
            Assert.IsAssignableFrom<OperationCanceledException>(cancelFailure);
            Assert.Equal(cancellation.Token, ((OperationCanceledException)cancelFailure!).CancellationToken);
            Assert.False(File.Exists(cancelledOutput));

            collisionFailure = await Record.ExceptionAsync(() => NativeMediaService.ConvertImageAsync(
                pair.Bundle.PrimaryImage.Path,
                occupiedOutput,
                pair.Bundle.SourceFacts.PrimaryImage.Container,
                quality: 90,
                CancellationToken.None));
            actualCollisionOutcome = collisionFailure is InvalidOperationException
                ? "InvalidOperationException"
                : collisionFailure is null ? "ReturnedSuccess" : "UnexpectedException";

            InvalidOperationException destinationCollision = Assert.IsType<InvalidOperationException>(collisionFailure);
            Assert.Contains("Failed to copy image through an owned output", destinationCollision.Message, StringComparison.Ordinal);
            Assert.Equal(occupiedBefore, CaptureFile(occupiedOutput));
            Assert.Equal(pair.SourceHashesBefore.ToArray(), SnapshotHashes(pair.SourcePaths).ToArray());
            Assert.Empty(Directory.GetFiles(outputDirectory, "lpb-image-copy-*.tmp", SearchOption.TopDirectoryOnly));
            Assert.Equal(new[] { Path.GetFileName(occupiedOutput) }, Directory.GetFiles(outputDirectory).Select(Path.GetFileName));
        }
        finally
        {
            WriteEvidence("native-image-copy-cancel-and-collision", new
            {
                operation = "NativeMediaService.ConvertImageAsync",
                authority = pair.AuthorityEvidence,
                input = pair.Bundle.PrimaryImage.Path,
                targetContainer = pair.Bundle.SourceFacts.PrimaryImage.Container.ToString(),
                sourcePaths = pair.SourcePaths,
                sourceHashesBefore = pair.SourceHashesBefore,
                sourceHashesAfter = SnapshotHashes(pair.SourcePaths),
                preCancelledCall = new
                {
                    tokenAlreadyCancelled = true,
                    actualOutcome = actualCancelOutcome,
                    failure = FailureEvidence(cancelFailure),
                    outputCreated = File.Exists(cancelledOutput)
                },
                destinationConflict = new
                {
                    target = occupiedOutput,
                    sentinelHex = Convert.ToHexString(sentinel),
                    before = occupiedBefore,
                    after = TryCaptureFile(occupiedOutput),
                    actualOutcome = actualCollisionOutcome,
                    failure = FailureEvidence(collisionFailure)
                },
                outputFilesAfter = SnapshotFiles(outputDirectory),
                ownedImageCopyResidueAfter = Directory.GetFiles(outputDirectory, "lpb-image-copy-*.tmp", SearchOption.TopDirectoryOnly)
            });
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeVideoRemux_PreCancelledAndOccupiedDestination_PreservesOutputAndCleansStage()
    {
        using PreparedApplePair pair = await PrepareApplePairAsync();
        using var outputFixture = new TestFixtureWorkspace();
        string outputDirectory = Path.Combine(outputFixture.RootDirectory, "video-remux-output");
        Directory.CreateDirectory(outputDirectory);
        string cancelledOutput = Path.Combine(outputDirectory, "cancelled.mp4");
        string occupiedOutput = Path.Combine(outputDirectory, "foreign.mp4");
        byte[] sentinel = [0x46, 0x4F, 0x52, 0x45, 0x49, 0x47, 0x4E, 0x2D, 0x56, 0x49, 0x44];
        await File.WriteAllBytesAsync(occupiedOutput, sentinel);
        var occupiedBefore = CaptureFile(occupiedOutput);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Exception? cancelFailure = null;
        Exception? collisionFailure = null;
        string? actualCancelOutcome = null;
        string? actualCollisionOutcome = null;

        try
        {
            cancelFailure = await Record.ExceptionAsync(() => NativeMediaService.RemuxVideoAsync(
                pair.Bundle.MotionVideo!.Path,
                cancelledOutput,
                VideoContainer.Mp4,
                cancellation.Token));
            actualCancelOutcome = cancelFailure is OperationCanceledException
                ? "OperationCanceledException"
                : cancelFailure is null ? "ReturnedSuccess" : "UnexpectedException";
            Assert.IsAssignableFrom<OperationCanceledException>(cancelFailure);
            Assert.Equal(cancellation.Token, ((OperationCanceledException)cancelFailure!).CancellationToken);
            Assert.False(File.Exists(cancelledOutput));

            collisionFailure = await Record.ExceptionAsync(() => NativeMediaService.RemuxVideoAsync(
                pair.Bundle.MotionVideo.Path,
                occupiedOutput,
                VideoContainer.Mp4,
                CancellationToken.None));
            actualCollisionOutcome = collisionFailure is InvalidOperationException
                ? "InvalidOperationException"
                : collisionFailure is null ? "ReturnedSuccess" : "UnexpectedException";

            InvalidOperationException destinationCollision = Assert.IsType<InvalidOperationException>(collisionFailure);
            Assert.Contains("Failed to publish the owned remuxed video without replacing an existing artifact", destinationCollision.Message, StringComparison.Ordinal);
            Assert.Equal(occupiedBefore, CaptureFile(occupiedOutput));
            Assert.Equal(pair.SourceHashesBefore.ToArray(), SnapshotHashes(pair.SourcePaths).ToArray());
            Assert.Empty(Directory.GetFiles(outputDirectory, "lpb-remux-*.tmp", SearchOption.TopDirectoryOnly));
            Assert.Equal(new[] { Path.GetFileName(occupiedOutput) }, Directory.GetFiles(outputDirectory).Select(Path.GetFileName));
        }
        finally
        {
            WriteEvidence("native-video-remux-cancel-and-collision", new
            {
                operation = "NativeMediaService.RemuxVideoAsync",
                authority = pair.AuthorityEvidence,
                input = pair.Bundle.MotionVideo!.Path,
                targetContainer = VideoContainer.Mp4.ToString(),
                sourcePaths = pair.SourcePaths,
                sourceHashesBefore = pair.SourceHashesBefore,
                sourceHashesAfter = SnapshotHashes(pair.SourcePaths),
                preCancelledCall = new
                {
                    tokenAlreadyCancelled = true,
                    actualOutcome = actualCancelOutcome,
                    failure = FailureEvidence(cancelFailure),
                    outputCreated = File.Exists(cancelledOutput)
                },
                destinationConflict = new
                {
                    target = occupiedOutput,
                    sentinelHex = Convert.ToHexString(sentinel),
                    before = occupiedBefore,
                    after = TryCaptureFile(occupiedOutput),
                    actualOutcome = actualCollisionOutcome,
                    failure = FailureEvidence(collisionFailure)
                },
                outputFilesAfter = SnapshotFiles(outputDirectory),
                ownedRemuxResidueAfter = Directory.GetFiles(outputDirectory, "lpb-remux-*.tmp", SearchOption.TopDirectoryOnly)
            });
        }
    }

    private static async Task<PreparedApplePair> PrepareApplePairAsync()
    {
        string originalImage = TestSampleResolver.ResolveSample(AppleImageName);
        string originalVideo = TestSampleResolver.ResolveSample(AppleVideoName);
        var workspace = new MediaWorkspace();
        InspectedSource? inspected = null;
        ExtractedMediaBundle? bundle = null;
        try
        {
            inspected = await new SourceInspector().InspectWithPlanAsync(originalImage, originalVideo);
            bundle = await new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                originalImage,
                originalVideo,
                workspace);
            Assert.Equal(SourceProtocol.AppleLivePhoto, bundle.SourceFacts.Protocol);
            Assert.NotNull(bundle.MotionVideo);
            Assert.NotNull(bundle.CleanupPlan);

            string[] sourcePaths = [originalImage, originalVideo, bundle.PrimaryImage.Path, bundle.MotionVideo!.Path];
            var sourceHashes = SnapshotHashes(sourcePaths);
            object authorityEvidence = new
            {
                chain = "SourceInspector.InspectWithPlanAsync -> SourceExtractor.ExtractAsync",
                protocol = bundle.SourceFacts.Protocol.ToString(),
                originalImage,
                originalVideo,
                extractionPlanIssued = inspected.ExtractionPlan is not null,
                cleanupPlanIssued = bundle.CleanupPlan is not null,
                extractedPrimaryImage = bundle.PrimaryImage.Path,
                extractedMotionVideo = bundle.MotionVideo!.Path
            };

            return new PreparedApplePair(workspace, inspected, bundle, sourcePaths, sourceHashes, authorityEvidence);
        }
        catch
        {
            bundle?.CleanupPlan?.Dispose();
            inspected?.Dispose();
            workspace.Dispose();
            throw;
        }
    }

    private static DirectorySecurity DenyCreateFiles(string directoryPath)
    {
        var directory = new DirectoryInfo(directoryPath);
        DirectorySecurity current = directory.GetAccessControl(AccessControlSections.Access);
        var original = new DirectorySecurity();
        original.SetSecurityDescriptorBinaryForm(
            current.GetSecurityDescriptorBinaryForm(),
            AccessControlSections.Access);

        DirectorySecurity changed = directory.GetAccessControl(AccessControlSections.Access);
        changed.AddAccessRule(new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!,
            FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Deny));
        directory.SetAccessControl(changed);
        return original;
    }

    private static SortedDictionary<string, string> SnapshotHashes(IEnumerable<string> paths)
    {
        var hashes = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
            hashes[path] = File.Exists(path) ? ComputeSha256(path) : "<missing>";
        return hashes;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static FileEvidence CaptureFile(string path) => new(
        Path.GetFullPath(path),
        new FileInfo(path).Length,
        ComputeSha256(path),
        WindowsFileIdentity.Capture(path));

    private static FileEvidence? TryCaptureFile(string path)
    {
        try
        {
            return File.Exists(path) ? CaptureFile(path) : null;
        }
        catch (Exception exception)
        {
            return new FileEvidence(Path.GetFullPath(path), null, null, null, exception.ToString());
        }
    }

    private static object[] SnapshotFiles(string directory)
    {
        return Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Select(path => (object)new
            {
                path = Path.GetFileName(path),
                bytes = new FileInfo(path).Length,
                sha256 = ComputeSha256(path)
            })
            .ToArray();
    }

    private static object FailureEvidence(Exception? exception)
    {
        if (exception is null)
        {
            return new
            {
                type = (string?)null,
                message = (string?)null,
                hresult = (int?)null,
                innerType = (string?)null,
                win32NativeError = (int?)null
            };
        }

        return new
        {
            type = exception.GetType().FullName,
            message = exception.Message,
            hresult = exception.HResult,
            innerType = exception.InnerException?.GetType().FullName,
            win32NativeError = (exception.InnerException as Win32Exception)?.NativeErrorCode
        };
    }

    private static void WriteEvidence(string name, object value)
    {
        string? configuredRoot = Environment.GetEnvironmentVariable("LPB_R2_EVIDENCE");
        if (string.IsNullOrWhiteSpace(configuredRoot))
            throw new InvalidOperationException("LPB_R2_EVIDENCE is required for P7-R2 output transaction evidence.");
        string evidenceRoot = configuredRoot;
        Directory.CreateDirectory(evidenceRoot);
        string path = Path.Combine(evidenceRoot, name + ".json");
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true });
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(json);
        output.Flush(flushToDisk: true);
    }

    private sealed record FileEvidence(
        string Path,
        long? Bytes,
        string? Sha256,
        WindowsFileIdentity? Identity,
        string? CaptureFailure = null);

    private sealed class PreparedApplePair : IDisposable
    {
        public PreparedApplePair(
            MediaWorkspace workspace,
            InspectedSource inspected,
            ExtractedMediaBundle bundle,
            string[] sourcePaths,
            SortedDictionary<string, string> sourceHashesBefore,
            object authorityEvidence)
        {
            Workspace = workspace;
            Inspected = inspected;
            Bundle = bundle;
            SourcePaths = sourcePaths;
            SourceHashesBefore = sourceHashesBefore;
            AuthorityEvidence = authorityEvidence;
        }

        public MediaWorkspace Workspace { get; }
        public InspectedSource Inspected { get; }
        public ExtractedMediaBundle Bundle { get; }
        public string[] SourcePaths { get; }
        public SortedDictionary<string, string> SourceHashesBefore { get; }
        public object AuthorityEvidence { get; }

        public void Dispose()
        {
            Bundle.CleanupPlan?.Dispose();
            Inspected.Dispose();
            Workspace.Dispose();
        }
    }
}

// ==================== Merged from Media/P7R2FilesystemEvidenceTests.cs ====================

// Real OS failures, not exception injection. Evidence is captured before disposal.
public sealed class P7R2FilesystemEvidenceTests
{
    [Fact]
    public void Runtime_ActualLoadedModulesAreBound()
    {
        var info = NativeRuntime.Probe(); Assert.True(info.IsAvailable, info.Diagnostic);
        var modules = System.Diagnostics.Process.GetCurrentProcess().Modules.Cast<System.Diagnostics.ProcessModule>()
            .Where(m => m.ModuleName.StartsWith("LivePhotoBox.", StringComparison.OrdinalIgnoreCase))
            .Select(m => new { path = m.FileName, bytes = new FileInfo(m.FileName).Length, sha256 = Sha(m.FileName) }).ToArray();
        Assert.Contains(modules, m => Path.GetFileName(m.path) == "LivePhotoBox.Native.dll");
        Save("runtime-loaded", new { info, assembly = typeof(P7R2FilesystemEvidenceTests).Assembly.Location, modules,
            elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator) });
    }
    static string Sha(string p) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)));
    static object[] Files(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Order().Select(p => (object)new { path = Path.GetRelativePath(root, p), bytes = new FileInfo(p).Length, sha256 = Sha(p) }).ToArray();
    static void Save(string name, object value)
    {
        string? root = Environment.GetEnvironmentVariable("LPB_R2_EVIDENCE");
        if (string.IsNullOrWhiteSpace(root)) return;
        Directory.CreateDirectory(root);
        using var stream = new FileStream(Path.Combine(root, name + ".json"), FileMode.CreateNew);
        JsonSerializer.Serialize(stream, value, new JsonSerializerOptions { WriteIndented = true });
    }
    sealed class FixedWorkspace(string root) : IMediaWorkspace
    {
        int index;
        public string RootDirectory => root;
        public string AllocateFilePath(string prefix, string extension) => Path.Combine(root, prefix + "-" + ++index + extension);
        public async Task<string> ComputeFileSha256Async(string p, CancellationToken ct = default)
        { using var f = File.OpenRead(p); return Convert.ToHexString(await SHA256.HashDataAsync(f, ct)); }
        public async Task AssertSourceUnmodifiedAsync(string p, string expected, CancellationToken ct = default)
        { Assert.Equal(expected, await ComputeFileSha256Async(p, ct)); }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    static DirectorySecurity DenyCreate(string path)
    {
        var dir = new DirectoryInfo(path); var current = dir.GetAccessControl(AccessControlSections.Access);
        var old = new DirectorySecurity(); old.SetSecurityDescriptorBinaryForm(current.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        var changed = dir.GetAccessControl(AccessControlSections.Access);
        changed.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
        dir.SetAccessControl(changed); return old;
    }
    [Fact, Trait("Category", "RealSamples")]
    public async Task Extract_RealAclDenyCreate_FailsWithoutOutputAndRestoresAcl()
    {
        string source = TestSampleResolver.ResolveSample("oppo.jpg"), before = Sha(source);
        using var temp = new MediaWorkspace(); using var inspected = await new SourceInspector().InspectWithPlanAsync(source);
        var old = DenyCreate(temp.RootDirectory); Exception? failure = null; int probeCode = 0;
        try
        {
            try { File.WriteAllBytes(Path.Combine(temp.RootDirectory, "must-not-create"), [1]); }
            catch (UnauthorizedAccessException ex) { probeCode = ex.HResult; }
            Assert.NotEqual(0, probeCode);
            failure = await Record.ExceptionAsync(() => new SourceExtractor().ExtractAsync(inspected.ExtractionPlan, source, null, temp));
            var extractionError = Assert.IsType<ExtractionException>(failure);
            // Exclusive temp creation belongs to the extractor's existing publication
            // failure contract; no output stream was opened for a write failure.
            Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, extractionError.Category);
            Assert.Contains("Failed to create exclusive temporary file", extractionError.Message);
            Assert.Contains("Win32 error: 5", extractionError.Message);
            Assert.Empty(Files(temp.RootDirectory)); Assert.Equal(before, Sha(source));
        }
        finally
        {
            new DirectoryInfo(temp.RootDirectory).SetAccessControl(old);
            Save("extract-acl", new { kind = "RealWindowsAcl", probeCode, source, before, after = Sha(source), failure = failure?.ToString(), files = Files(temp.RootDirectory), aclRestored = new DirectoryInfo(temp.RootDirectory).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) == old.GetSecurityDescriptorSddlForm(AccessControlSections.Access) });
        }
    }
    [Fact, Trait("Category", "RealSamples")]
    public async Task Clean_RealStagingAclDenyCreate_RollsBackAndRestoresAcl()
    {
        string source = TestSampleResolver.ResolveSample("oppo.jpg"), before = Sha(source);
        using var temp = new MediaWorkspace(); using var inspected = await new SourceInspector().InspectWithPlanAsync(source);
        var bundle = await new SourceExtractor().ExtractAsync(inspected.ExtractionPlan, source, null, temp);
        string[] baseline = Directory.GetFiles(temp.RootDirectory).Order().ToArray();
        var cleaner = new SourceProtocolCleaner(); string? staging = null; DirectorySecurity? old = null;
        ProtocolCleanResult? result = null;
        cleaner.FaultInjectionHook = (stage, detail) =>
        {
            if (stage == CleanerFailureStage.Staging && detail == "BeforeNative")
            { staging = Assert.Single(Directory.GetDirectories(temp.RootDirectory, "staging_*")); old = DenyCreate(staging); }
            return Task.CompletedTask;
        };
        try
        {
            result = await cleaner.CleanAsync(new ProtocolCleanRequest { ExtractedBundle = bundle }, temp);
            Assert.NotNull(staging); Assert.False(result.Success);
            Assert.Equal(CleanerFailureStage.Staging, result.FailureStage);
            Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            Assert.Empty(Directory.GetDirectories(temp.RootDirectory, "staging_*"));
            Assert.Equal(baseline, Directory.GetFiles(temp.RootDirectory).Order()); Assert.Equal(before, Sha(source));
        }
        finally
        {
            if (staging != null && Directory.Exists(staging) && old != null) new DirectoryInfo(staging).SetAccessControl(old);
            Save("clean-staging-acl", new { kind = "RealWindowsAclAtNativeCreate", source, before, after = Sha(source), result, staging, aclRestoredOrOwnedDirectoryDeleted = staging != null && !Directory.Exists(staging), files = Files(temp.RootDirectory) });
        }
    }
    [Theory, Trait("Category", "RealSamples")]
    [InlineData("Extract")]
    [InlineData("Clean")]
    [InlineData("ImageCopy")]
    [InlineData("Split")]
    public async Task Transaction_RealDiskFull_RollsBackAndPreservesSource(string operation)
    {
        string source = TestSampleResolver.ResolveSample("oppo.jpg"), before = Sha(source);
        using var inspected = await new SourceInspector().InspectWithPlanAsync(source);
        using var preparation = new MediaWorkspace();
        ExtractedMediaBundle? bundle = operation == "Extract" ? null : await new SourceExtractor().ExtractAsync(inspected.ExtractionPlan, source, null, preparation);
        string mount = Environment.GetEnvironmentVariable("LPB_R2_DISK_ROOT") ?? throw new InvalidOperationException("Real dedicated disk-full volume required; not a skip");
        Assert.EndsWith(Path.Combine("disk-full", "mount"), mount.TrimEnd(Path.DirectorySeparatorChar));
        Assert.True((File.GetAttributes(mount) & FileAttributes.ReparsePoint) != 0, "Dedicated volume must actually be mounted");
        string root = Path.Combine(mount, "r2-" + operation); Assert.False(Directory.Exists(root)); Directory.CreateDirectory(root);
        string fill = Path.Combine(root, "fill.bin"); Exception? failure = null; int realDiskFullCode = 0; long fillBytes = 0;
        try
        {
            using (var stream = new FileStream(fill, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                byte[] block = new byte[1024 * 1024];
                try { for (int i = 0; i < 256; ++i) stream.Write(block); }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 112 or 39) { realDiskFullCode = ex.HResult; }
                Assert.NotEqual(0, realDiskFullCode);
                fillBytes = stream.Length;
                // Leave enough space for metadata and a partial write, less than the real primary image.
                stream.SetLength(Math.Max(0, fillBytes - 256 * 1024)); stream.Flush(true);
            }
            var workspace = new FixedWorkspace(root);
            if (operation == "Extract")
            {
                failure = await Record.ExceptionAsync(() => new SourceExtractor().ExtractAsync(inspected.ExtractionPlan, source, null, workspace));
                var extractionError = Assert.IsType<ExtractionException>(failure); Assert.Equal(ExtractionFailureCategory.DiskFull, extractionError.Category);
            }
            else if (operation == "Clean")
            {
                var result = await new SourceProtocolCleaner().CleanAsync(new ProtocolCleanRequest { ExtractedBundle = bundle! }, workspace);
                Save("clean-disk-full-result", result);
                Assert.False(result.Success); Assert.Equal(CleanerFailureStage.Staging, result.FailureStage);
                Assert.Equal(CleanerFailureCategory.DiskFull, result.FailureCategory);
                Assert.Equal(CleanerTransactionState.RolledBack, result.TransactionState);
            }
            else if (operation == "ImageCopy")
            {
                failure = await Record.ExceptionAsync(() => NativeMediaService.ConvertImageAsync(bundle!.PrimaryImage.Path, Path.Combine(root, "image.jpg"), ImageContainer.Jpeg, 90));
                var copyFailure = Assert.IsType<InvalidOperationException>(failure);
                Assert.Contains("owned output", copyFailure.Message, StringComparison.OrdinalIgnoreCase);
            }
            else if (operation == "Split")
            {
                failure = await Record.ExceptionAsync(() => WindowsSplitOutputPublisher.PublishAsync(bundle!.PrimaryImage.Path, bundle.MotionVideo!.Path, Path.Combine(root, "image.jpg"), Path.Combine(root, "video.mp4"), false, null, CancellationToken.None));
                Assert.IsAssignableFrom<IOException>(failure);
            }
            else throw new InvalidOperationException(operation);
            Assert.Equal(before, Sha(source)); Assert.Equal([fill], Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        }
        finally
        {
            var residue = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(p => p != fill).ToArray();
            if (File.Exists(fill)) File.Delete(fill);
            Save(operation + "-disk-full", new { kind = "RealWindowsDiskFull", operation, realDiskFullCode, fillBytes, source, before, after = Sha(source), failure = failure?.ToString(), residue, fillRemoved = !File.Exists(fill) });
            if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        }
    }
}
