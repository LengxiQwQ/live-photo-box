using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/RepairExpectedResultTests.cs ====================

public sealed class RepairExpectedResultTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosisMissingOrCancelledReturnsNormally(bool cancelled)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "missing.jpg");
        using var cancel = new CancellationTokenSource(); if (cancelled) cancel.Cancel();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        LivePhotoBox.Models.RepairAnalysisResult result;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try { result = await LivePhotoRepairService.AnalyzeFileAsync(source, cancel.Token); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.Equal(cancelled ? LivePhotoBox.Models.RepairIssueType.Limited : LivePhotoBox.Models.RepairIssueType.Error, result.IssueType);
        Assert.Null(result.DiagnosedIdentity);
    }

    [Fact]
    public async Task LostOutputTrackingStopsOnlyDependentPairingAndReportsLimitationWithoutThrows()
    {
        using var workspace = new TestFixtureWorkspace();
        using var batch = new RepairBatchContext();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        Exception? failure;
        RepairBatchContext.CandidateAttempt candidates;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            failure = batch.RecordPublished(Path.Combine(workspace.RootDirectory, "missing-output.jpg"));
            candidates = await batch.TryCandidatesAsync(Path.Combine(workspace.RootDirectory, "source.jpg"), default);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.NotNull(failure); Assert.Same(failure, candidates.Failure); Assert.Empty(candidates.Candidates); Assert.Empty(events);
        var explained = batch.ExplainTrackingFailure(new("success", "已完成导出。", "actual-output.jpg"));
        Assert.Equal("success", explained.Status); Assert.Equal("actual-output.jpg", explained.Image);
        Assert.Contains(explained.Limitations, l => l.ReasonCode == "batch_pairing_protection");
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("missing-directory")]
    [InlineData("locked-member")]
    public async Task IncompletePairingScopeReturnsDataWithoutFirstChanceException(string condition)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "source.jpg");
        File.WriteAllBytes(source, P9TargetTestInputs.Image);
        if (condition == "locked-member") File.WriteAllBytes(Path.Combine(workspace.RootDirectory, "broken.mov"), new byte[32]);
        if (condition == "missing-directory") source = Path.Combine(workspace.RootDirectory, "missing", "source.jpg");
        using var cancellation = new CancellationTokenSource();
        if (condition == "cancelled") cancellation.Cancel();
        using var locked = condition == "locked-member" ? File.Open(Path.Combine(workspace.RootDirectory, "broken.mov"), FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        using var batch = new RepairBatchContext();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        RepairBatchContext.CandidateAttempt result;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            result = await batch.TryCandidatesAsync(source, cancellation.Token,
                LivePhotoBox.Media.Models.SourceProtocol.AppleLivePhoto, "1393ed31-84bb-432c-a384-077aafed694d");
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.NotNull(result.Failure);
        Assert.Empty(result.Candidates);
        Assert.Empty(events);
        if (condition == "cancelled") Assert.IsAssignableFrom<OperationCanceledException>(result.Failure);
        Assert.Empty(Directory.GetDirectories(workspace.RootDirectory));
    }

    [Theory]
    [InlineData("image", "missing")]
    [InlineData("image", "locked")]
    [InlineData("image", "cancelled")]
    [InlineData("video", "missing")]
    [InlineData("video", "malformed")]
    [InlineData("video", "cancelled")]
    [InlineData("samsung", "malformed")]
    [InlineData("huawei", "malformed")]
    [InlineData("samsung", "cancelled")]
    [InlineData("huawei", "cancelled")]
    public async Task KnownExternalProblemsReturnWithoutFirstChanceException(string route, string condition)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, route == "video" ? "source.mov" : "source.jpg");
        if (condition != "missing") File.WriteAllBytes(source, new byte[32]);
        using var locked = condition == "locked" ? File.Open(source, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        using var cancellation = new CancellationTokenSource();
        if (condition == "cancelled") cancellation.Cancel();
        var events = new ConcurrentQueue<Exception>();
        EventHandler<FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        string status;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            if (route == "samsung")
            {
                var attempt = await NativeSamsungRepair.TryRunAsync(source, workspace.RootDirectory, null, 15, cancellation.Token);
                Assert.NotNull(attempt.Failure);
                status = attempt.Failure is OperationCanceledException ? "cancelled" : "failed";
            }
            else if (route == "huawei")
            {
                var attempt = await NativeHuaweiRepair.TryRunAsync(source, null, 15, cancellation.Token);
                Assert.True(attempt.Failure is not null || attempt.Observation?.Supported == false);
                status = attempt.Failure is OperationCanceledException ? "cancelled" : "failed";
            }
            else
            {
                var result = route == "image"
                    ? await LivePhotoRepairService.RepairImageFileAsync(source, Path.Combine(workspace.RootDirectory, "output"), true, false, new RepairOptions(), cancellation.Token)
                    : await LivePhotoRepairService.RepairVideoFileAsync(source, Path.Combine(workspace.RootDirectory, "output"), true, true, false, false, new RepairOptions(), cancellation.Token);
                status = result.Status;
                Assert.Empty(result.PublishedOutputs);
            }
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Equal(condition == "cancelled" ? "cancelled" : "failed", status);
        Assert.Empty(events);
        Assert.False(Directory.Exists(Path.Combine(workspace.RootDirectory, "output")));
    }
}

// ==================== Merged from Media/RepairOutcomeTests.cs ====================

public class RepairOutcomeTests
{
    [Fact]
    public void NoOutputWarningCannotClaimIsolation()
    {
        var result = new LivePhotoRepairService.RepairResult("warning", "Direction not completed")
        { Actions = LivePhotoRepairService.ActionResults(new(), 0, 8, false) };
        Assert.Empty(result.PublishedOutputs);
        Assert.Equal("warning_no_output", result.OutcomeKey);
        Assert.Equal("not_completed", result.Completion);
        Assert.Equal("not_completed", result.Actions.Single(x => x.Action == "video_orientation").State);
        Assert.Equal("video_direction_unverified", result.Actions.Single(x => x.Action == "video_orientation").ReasonCode);
    }

    [Theory]
    [InlineData(0u, "isolated_copy", "warning_copy")]
    [InlineData(2u, "isolated_repaired", "warning_isolated")]
    public void PublishedPartialAndUnchangedCopyHaveDifferentFacts(uint changed, string kind, string key)
    {
        var result = new LivePhotoRepairService.RepairResult("warning", "video remains incomplete", Path.GetFullPath("opaque-name.jpg"))
        { Actions = LivePhotoRepairService.ActionResults(new(), changed, 8, false) };
        Assert.Equal(kind, Assert.Single(result.PublishedOutputs).Kind);
        Assert.Equal(key, result.OutcomeKey);
    }

    [Fact]
    public void PairIsolationDoesNotEraseCopiedMemberOrCompletedVideo()
    {
        var result = new LivePhotoRepairService.RepairResult("warning", "cover unknown", "copy.heic", "changed.mov")
        { ImageStatus = "copied", VideoStatus = "success", Actions = LivePhotoRepairService.ActionResults(new(), 8, 0, false) };
        Assert.Equal("isolated_copy", result.PublishedOutputs[0].Kind);
        Assert.Equal("isolated_repaired", result.PublishedOutputs[1].Kind);
        Assert.Equal("copied", RepairQueuePolicy.OutcomeForFile(result, true, false));
        Assert.Equal("success", RepairQueuePolicy.OutcomeForFile(result, false, false));
    }

    [Fact]
    public void PlannedOrDisabledActionIsNeverReportedCompleted()
    {
        var planned = LivePhotoRepairService.ActionResults(new(), 8, 0, true);
        Assert.Equal("planned", planned[3].State);
        var disabled = LivePhotoRepairService.ActionResults(new() { FixVideoRotation = false }, 0, 8, false);
        Assert.Equal("not_selected", disabled[3].State);
        Assert.Null(disabled[3].ReasonCode);
    }

    [Fact]
    public void EmbeddedVideoDoesNotCountAsHeifOrPhotoRotation()
    {
        var analysis = new RepairAnalysisResult { IssueType = RepairIssueType.NeedsRebuild, NeedsEmbeddedVideoTransform = true, VideoRotationAngle = 90 };
        Assert.Equal(8u, RepairQueuePolicy.ActionMask(analysis, false));
        analysis.HasHeicOrientationConflict = true;
        Assert.Equal(12u, RepairQueuePolicy.ActionMask(analysis, false));
        Assert.Equal(8u, RepairQueuePolicy.ActionMask(analysis, true));
        analysis.IssueType = RepairIssueType.NonApple;
        Assert.Equal(0u, RepairQueuePolicy.ActionMask(analysis, false));
    }

    [Fact]
    public void UncertainVideoRemainsSelectableWithoutInventingAHeifActionForJpeg()
    {
        var analysis = new RepairAnalysisResult { IssueType = RepairIssueType.Limited, VideoCheckIncomplete = true };
        Assert.Equal(11u, RepairQueuePolicy.ActionMask(analysis, false));
        Assert.Equal(14u, RepairQueuePolicy.ActionMask(analysis, false, true));
        Assert.Equal(8u, RepairQueuePolicy.ActionMask(analysis, true));
    }

    [Fact]
    public void LogFailureDoesNotEraseAnAlreadyPublishedMediaResult()
    {
        var result = new LivePhotoRepairService.RepairResult("success", "", "verified.jpg")
        { Actions = LivePhotoRepairService.ActionResults(new(), 2, 0, false), HistoryRecorded = false };
        Assert.Equal("completed", result.Completion);
        Assert.Equal("repaired", Assert.Single(result.PublishedOutputs).Kind);
        Assert.Equal(ProcessStatus.Success, result.ProcessStatus);
    }

    [Fact]
    public async Task MissingSourceProducesNormalFailureAndNoPublishedOutput()
    {
        var result = await LivePhotoRepairService.RepairImageFileAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid()+".heic"),
            Path.GetTempPath(), true, false, new(), default);
        Assert.Equal("failed", result.Status);
        Assert.Empty(result.PublishedOutputs);
        Assert.DoesNotContain(result.Actions, x => x.State == "completed");
    }
}

// ==================== Merged from Media/RepairPublishedIndexTests.cs ====================

public class RepairPublishedIndexTests
{
    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PublishedAppleCopyRecordsBothActualMemberOutcomes()
    {
        using var workspace = new TestFixtureWorkspace();
        string image = Path.Combine(workspace.RootDirectory, "source.jpg");
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.JPG"), image);
        File.Copy(TestSampleResolver.ResolveSample("苹果-双文件.MOV"), Path.Combine(workspace.RootDirectory, "renamed.mov"));
        var options = new LivePhotoBox.Models.RepairOptions
        { FixImageRotation = false, StripImageThumbnail = false, FixHeicOrientation = false, FixVideoRotation = false };
        var result = await LivePhotoRepairService.RepairImageFileAsync(image, Path.Combine(workspace.RootDirectory, "out"),
            false, false, options, default, copyPerfect: true);
        Assert.Equal("copied", result.Status);
        Assert.Equal("copied", result.ImageStatus);
        Assert.Equal("copied", result.VideoStatus);
        Assert.Equal(File.ReadAllBytes(image), File.ReadAllBytes(result.Image!));
        Assert.Equal(File.ReadAllBytes(Path.Combine(workspace.RootDirectory, "renamed.mov")), File.ReadAllBytes(result.Video!));
    }

    [Fact]
    public async Task OwnOutputsBeforeAndAfterFirstDiscoveryAreExcludedAndProtected()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "source.jpg");
        string before = Path.Combine(workspace.RootDirectory, "before.jpg");
        string after = Path.Combine(workspace.RootDirectory, "after.jpg");
        File.WriteAllBytes(source, P9TargetTestInputs.Image);
        File.Copy(source, before);
        using (var batch = new RepairBatchContext())
        {
            batch.RecordPublished(before);
            Assert.Equal(source, Assert.Single(await batch.CandidatesAsync(source, default)).Path);
            File.Copy(source, after);
            batch.RecordPublished(after);
            Directory.SetLastWriteTimeUtc(workspace.RootDirectory, DateTime.UtcNow.AddSeconds(2));
            Assert.Equal(source, Assert.Single(await batch.CandidatesAsync(source, default)).Path);
            Assert.Equal(0, batch.DiscoveryInspections);
            Assert.Equal(2,batch.DirectoryScans);
            Assert.Throws<IOException>(() => File.WriteAllBytes(before, new byte[] { 1 }));
            Assert.Throws<IOException>(() => File.Move(after, after + ".moved"));
        }
        File.Move(after, after + ".moved");
        Assert.Equal(P9TargetTestInputs.Image, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalAdditionOrRenameRefreshesDirectoryWithoutLongSourceLeases(bool rename)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "source.jpg");
        string own = Path.Combine(workspace.RootDirectory, "own.jpg");
        string notes = Path.Combine(workspace.RootDirectory, "notes.txt");
        File.WriteAllBytes(source, P9TargetTestInputs.Image);
        File.Copy(source, own);
        File.WriteAllText(notes, "external non-media file");
        using var batch = new RepairBatchContext();
        batch.RecordPublished(own);
        await batch.CandidatesAsync(source, default);
        if (rename) File.Move(notes, notes + ".renamed");
        else File.Copy(source, Path.Combine(workspace.RootDirectory, "external.jpg"));
        Directory.SetLastWriteTimeUtc(workspace.RootDirectory, DateTime.UtcNow.AddSeconds(2));
        var refreshed = await batch.CandidatesAsync(source, default);
        Assert.DoesNotContain(refreshed,item=>item.Path==own);
        Assert.Equal(rename?1:2,refreshed.Count);
        Assert.Equal(0,batch.DiscoveryInspections);
    }
}

// ==================== Merged from Media/RepairQueuePolicyTests.cs ====================

public class RepairQueuePolicyTests
{
    [Theory]
    [InlineData("success", "copied", "success")]
    [InlineData("warning", "copied", "success")]
    [InlineData("warning", "warning", "copied")]
    public void ActualMemberActionsTakePrecedenceOverPairOutcome(string group, string image, string video)
    {
        var result = new LivePhotoRepairService.RepairResult(group, "whole-pair result", "image.heic", "video.mov")
        { ImageStatus = image, VideoStatus = video };
        Assert.Equal(image, RepairQueuePolicy.OutcomeForFile(result, true, false));
        Assert.Equal(video, RepairQueuePolicy.OutcomeForFile(result, false, false));
    }

    [Theory]
    [InlineData("success", "copied")]
    [InlineData("warning", "copied")]
    [InlineData("copied", "copied")]
    [InlineData("failed", "failed")]
    [InlineData("healthy", "skipped")]
    public void DisabledImage_DoesNotInheritVideoRepairButKeepsPublicationOrFailure(string pairStatus, string expected)
    {
        bool published = pairStatus is "success" or "warning" or "copied";
        var result = new LivePhotoRepairService.RepairResult(pairStatus, "paired video action",
            published ? "image.heic" : null, published ? "video.mov" : null);
        Assert.Equal(expected, RepairQueuePolicy.OutcomeForFile(result, true, true));
        Assert.Equal(pairStatus, RepairQueuePolicy.OutcomeForFile(result, false, false));
        Assert.Equal(pairStatus, RepairQueuePolicy.OutcomeForFile(result, true, false));
    }

    [Theory]
    [InlineData(RepairIssueType.Limited, true, false, false)]
    [InlineData(RepairIssueType.NeedsRebuild, true, true, false)]
    [InlineData(RepairIssueType.Perfect, true, true, false)]
    [InlineData(RepairIssueType.Perfect, false, true, true)]
    [InlineData(RepairIssueType.Error, false, true, false)]
    [InlineData(RepairIssueType.NonApple, false, true, false)]
    [InlineData(RepairIssueType.Limited, false, false, true)]
    public void Execution_RespectsDisabledImageAndScopeEvenWhenCopyIsEnabled(RepairIssueType issue, bool disabled, bool copy, bool expected)
        => Assert.Equal(expected, RepairQueuePolicy.ShouldExecute(issue, disabled, copy));

    [Theory]
    [InlineData(null, false, "skipped")]
    [InlineData(RepairIssueType.NonApple, false, "skipped")]
    [InlineData(RepairIssueType.Error, false, "failed")]
    [InlineData(RepairIssueType.Error, true, "failed")]
    [InlineData(RepairIssueType.Perfect, false, "healthy")]
    [InlineData(RepairIssueType.Perfect, true, "skipped")]
    [InlineData(RepairIssueType.Limited, false, "skipped")]
    public void DiagnosisOnly_DoesNotInventSuccessfulChecks(RepairIssueType? issue, bool disabled, string expected)
        => Assert.Equal(expected, RepairQueuePolicy.DiagnosticOutcome(issue, disabled));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisabledImage_LeavesOnlySelectedIndependentVideoAction(bool video)
    {
        var selected = new RepairOptions { FixVideoRotation = video };
        var effective = RepairQueuePolicy.OptionsFor(selected, true);
        Assert.False(effective.FixImageRotation);
        Assert.False(effective.StripImageThumbnail);
        Assert.False(effective.FixHeicOrientation);
        Assert.Equal(video, effective.FixVideoRotation);
        Assert.Equal(video, RepairQueuePolicy.HasSelectedAction(effective));
        Assert.True(selected.FixImageRotation);
        Assert.True(selected.StripImageThumbnail);
        Assert.True(selected.FixHeicOrientation);
    }

    [Fact]
    public void EnabledImage_DoesNotEnableAnUnselectedAction()
    {
        var effective = RepairQueuePolicy.OptionsFor(new RepairOptions
        {
            FixImageRotation = false, StripImageThumbnail = false,
            FixHeicOrientation = false, FixVideoRotation = false
        }, false);
        Assert.False(RepairQueuePolicy.HasSelectedAction(effective));
    }
}
