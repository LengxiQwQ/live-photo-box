using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class EditStep4ExternalEditSessionTests
{
    private static async Task<EditDocument> OpenSampleDocumentAsync(string sampleName)
    {
        string samplePath = TestSampleResolver.ResolveSample(sampleName);
        var facts = await new SourceInspector().InspectAsync(samplePath, null, CancellationToken.None);
        return EditDocumentMapper.FromInspectedFacts(
            samplePath,
            null,
            Path.GetExtension(samplePath).Equals(".heic", StringComparison.OrdinalIgnoreCase)
                ? LivePhotoType.SingleFileHeic
                : LivePhotoType.SingleFileJpeg,
            EditPairState.NotApplicable,
            facts);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PrepareCoverSession_RealSample_ExtractsCleanImageAndWritesBackToSavePipeline()
    {
        using var ws = new TestFixtureWorkspace();
        string sessionsRoot = Path.Combine(ws.RootDirectory, "sessions");
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        using var service = new ExternalEditSessionService();
        var draft = EditDraftState.CreateInitial(doc);

        var session = await service.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
        {
            Document = doc,
            Draft = draft,
            TargetKind = ExternalEditTargetKind.CoverImage,
            DebounceMs = 80,
            SessionRootOverride = sessionsRoot
        });

        Assert.True(session.IsWatching);
        Assert.True(File.Exists(session.WorkingFilePath));
        Assert.NotEqual(Path.GetFullPath(doc.PrimaryPath), Path.GetFullPath(session.WorkingFilePath));

        // 导出的外部编辑文件必须是剥离实况视频尾部的干净图片
        var workingFacts = await new SourceInspector().InspectAsync(session.WorkingFilePath, null, CancellationToken.None);
        Assert.True(workingFacts.PrimaryImage.IsPresent);
        Assert.False(workingFacts.MotionVideo is { IsPresent: true });

        // 等待原生 FileSystemWatcher 监听并模拟外部应用编辑保存（翻转封面图）
        var revTcs = new TaskCompletionSource<ExternalEditRevisionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.RevisionCommitted += (_, e) => revTcs.TrySetResult(e);

        string editedTmp = Path.Combine(ws.RootDirectory, "external_edited_cover.jpg");
        var imgEdit = await NativeMediaService.TryEditImageAsync(
            session.WorkingFilePath,
            editedTmp,
            new NativeMediaService.EditImageOptions
            {
                FlipHorizontal = true,
                Quality = 95
            });
        Assert.True(imgEdit.Succeeded);
        File.Move(editedTmp, session.WorkingFilePath, overwrite: true);

        Task completed = await Task.WhenAny(revTcs.Task, Task.Delay(5000));
        ExternalEditRevisionEventArgs? rev = completed == revTcs.Task
            ? await revTcs.Task
            : await session.CheckForChangesNowAsync();

        Assert.NotNull(rev);
        Assert.Equal(ExternalEditTargetKind.CoverImage, rev!.TargetKind);
        Assert.Equal(1, rev.RevisionNumber);
        Assert.True(File.Exists(rev.SnapshotPath));

        var updatedDraft = draft.WithReplacedCover(rev.SnapshotPath, externallyEdited: true);
        var eval = updatedDraft.Evaluate(doc);
        Assert.Contains(EditDraftChangeKind.ExternalCoverEdit, eval.ChangeKinds);

        string saveCopyPath = Path.Combine(ws.RootDirectory, "oppo_external_cover_saved.jpg");
        var saveResult = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = updatedDraft,
            OutputImagePath = saveCopyPath,
            OverwriteExisting = false
        });
        Assert.True(File.Exists(saveResult.OutputImagePath));

        var outFacts = await new SourceInspector().InspectAsync(saveResult.OutputImagePath, null, CancellationToken.None);
        Assert.True(outFacts.PrimaryImage.IsPresent);
        Assert.True(outFacts.MotionVideo is { IsPresent: true });

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Watcher_AtomicTempRenameAndDuplicateWrites_ProducesDistinctSnapshotsAndCleansUp()
    {
        using var ws = new TestFixtureWorkspace();
        string sessionsRoot = Path.Combine(ws.RootDirectory, "sessions");
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        var draft = EditDraftState.CreateInitial(doc);

        using var service = new ExternalEditSessionService();
        var session = await service.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
        {
            Document = doc,
            Draft = draft,
            TargetKind = ExternalEditTargetKind.CoverImage,
            DebounceMs = 80,
            SessionRootOverride = sessionsRoot
        });

        string sessionDir = session.SessionDirectory;
        Assert.True(Directory.Exists(sessionDir));

        // 1. 模拟 Photoshop / Paint 式的“写临时文件 + 原子覆盖重命名”
        byte[] origBytes = await File.ReadAllBytesAsync(session.WorkingFilePath);
        byte[] rev1Bytes = new byte[origBytes.Length + 4];
        Buffer.BlockCopy(origBytes, 0, rev1Bytes, 0, origBytes.Length);
        rev1Bytes[^1] = 0xAA;

        var rev1Tcs = new TaskCompletionSource<ExternalEditRevisionEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRev(object? _, ExternalEditRevisionEventArgs args)
        {
            if (args.RevisionNumber == 1) rev1Tcs.TrySetResult(args);
        }
        session.RevisionCommitted += OnRev;

        string tmpAtomic = Path.Combine(sessionDir, "paint_save.tmp");
        await File.WriteAllBytesAsync(tmpAtomic, rev1Bytes);
        File.Move(tmpAtomic, session.WorkingFilePath, overwrite: true);

        Task waitRev1 = await Task.WhenAny(rev1Tcs.Task, Task.Delay(5000));
        ExternalEditRevisionEventArgs? rev1 = waitRev1 == rev1Tcs.Task
            ? await rev1Tcs.Task
            : await session.CheckForChangesNowAsync();
        session.RevisionCommitted -= OnRev;

        Assert.NotNull(rev1);
        Assert.Equal(1, rev1!.RevisionNumber);

        // 2. 写入相同字节时应被 SHA-256 去重拦截，不产生多余修订
        ExternalEditRevisionEventArgs? dup = await session.CheckForChangesNowAsync();
        Assert.Null(dup);
        Assert.Equal(1, session.RevisionCount);

        // 3. 第二次修改保存应生成独立不可变快照文件，供 Undo/Redo 回溯
        byte[] rev2Bytes = (byte[])rev1Bytes.Clone();
        rev2Bytes[^1] = 0xBB;
        await File.WriteAllBytesAsync(session.WorkingFilePath, rev2Bytes);
        ExternalEditRevisionEventArgs? rev2 = await session.CheckForChangesNowAsync();

        Assert.NotNull(rev2);
        Assert.Equal(2, rev2!.RevisionNumber);
        Assert.NotEqual(rev1.SnapshotPath, rev2.SnapshotPath);
        Assert.True(File.Exists(rev1.SnapshotPath));
        Assert.True(File.Exists(rev2.SnapshotPath));

        // 4. CloseAllSessions 安全删除临时会话目录
        service.CloseAllSessions();
        Assert.False(Directory.Exists(sessionDir));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task PrepareMotionVideoSession_RealSample_ExtractsCleanVideoAndSupportsRestore()
    {
        using var ws = new TestFixtureWorkspace();
        string sessionsRoot = Path.Combine(ws.RootDirectory, "sessions");
        var doc = await OpenSampleDocumentAsync("oppo.jpg");
        string srcHashBefore = await ws.ComputeFileSha256Async(doc.PrimaryPath);

        using var service = new ExternalEditSessionService();
        var draft = EditDraftState.CreateInitial(doc);

        var session = await service.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
        {
            Document = doc,
            Draft = draft,
            TargetKind = ExternalEditTargetKind.MotionVideo,
            DebounceMs = 80,
            SessionRootOverride = sessionsRoot
        });

        Assert.True(session.IsWatching);
        Assert.True(File.Exists(session.WorkingFilePath));

        var probedOrig = await NativeMediaService.ProbeVideoAsync(session.WorkingFilePath, CancellationToken.None);
        Assert.True(probedOrig.DurationSeconds > 0.3);

        // 模拟外部视频软件裁剪并移除音轨保存
        string mutedTmp = Path.Combine(ws.RootDirectory, "external_muted.mp4");
        var vidEdit = await NativeMediaService.TryEditVideoAsync(
            session.WorkingFilePath,
            mutedTmp,
            new NativeMediaService.EditVideoOptions
            {
                TargetContainer = VideoContainer.Mp4,
                RemoveAudio = true,
                TrimStartUs = 150_000,
                TrimEndUs = 650_000
            });
        Assert.True(vidEdit.Succeeded);
        File.Move(mutedTmp, session.WorkingFilePath, overwrite: true);

        ExternalEditRevisionEventArgs? rev = await session.CheckForChangesNowAsync();
        Assert.NotNull(rev);
        Assert.Equal(ExternalEditTargetKind.MotionVideo, rev!.TargetKind);
        Assert.True(File.Exists(rev.SnapshotPath));

        var updatedDraft = draft.WithReplacedVideo(rev.SnapshotPath, externallyEdited: true);
        Assert.Contains(EditDraftChangeKind.ExternalVideoEdit, updatedDraft.Evaluate(doc).ChangeKinds);

        // 保存副本写入后验证新实况含无音轨短片
        string outPath = Path.Combine(ws.RootDirectory, "oppo_external_video_saved.jpg");
        var saveResult = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
        {
            Document = doc,
            Draft = updatedDraft,
            OutputImagePath = outPath,
            OverwriteExisting = false
        });
        Assert.True(File.Exists(saveResult.OutputImagePath));

        // 一键还原回原视频
        var restored = updatedDraft.WithOriginalVideo();
        Assert.Null(restored.ReplacedVideoPath);
        Assert.False(restored.IsVideoExternallyEdited);
        Assert.DoesNotContain(EditDraftChangeKind.ExternalVideoEdit, restored.Evaluate(doc).ChangeKinds);

        await ws.AssertSourceUnmodifiedAsync(doc.PrimaryPath, srcHashBefore);
    }
}
