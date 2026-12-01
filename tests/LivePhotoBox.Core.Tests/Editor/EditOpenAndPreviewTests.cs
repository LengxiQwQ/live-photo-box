using System.IO;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

// ==================== Merged from Editor/EditOpenPipelineTests.cs ====================

[Trait("Category", "EditOpenPipeline")]
public sealed class EditOpenPipelineTests : IDisposable
{
    private readonly string _tempDir;

    public EditOpenPipelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lpb_test_open_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private string CreateTempFile(string fileName, byte[]? content = null)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, content ?? new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
        return path;
    }

    private sealed class MockSourceInspector : ISourceInspector
    {
        public Func<string, string?, CancellationToken, Task<SourceMediaFacts>>? OnInspect { get; set; }

        public Task<SourceMediaFacts> InspectAsync(
            string primaryPath,
            string? secondaryPath = null,
            CancellationToken cancellationToken = default)
        {
            if (OnInspect != null)
                return OnInspect(primaryPath, secondaryPath, cancellationToken);

            string ext = Path.GetExtension(primaryPath);
            bool isVideo = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".mov", StringComparison.OrdinalIgnoreCase);

            if (isVideo)
            {
                return Task.FromResult(new SourceMediaFacts
                {
                    Protocol = SourceProtocol.NonLive,
                    PrimaryImage = new ImageFacts { IsPresent = false },
                    MotionVideo = new VideoFacts
                    {
                        IsPresent = true,
                        SourceIndex = 0,
                        Width = 1920,
                        Height = 1080,
                        DurationSeconds = 5.0,
                        Fps = 30.0,
                        Container = VideoContainer.Mp4,
                        Codec = VideoCodec.H264
                    }
                });
            }

            return Task.FromResult(new SourceMediaFacts
            {
                Protocol = SourceProtocol.NonLive,
                PrimaryImage = new ImageFacts
                {
                    IsPresent = true,
                    Width = 4032,
                    Height = 3024,
                    Container = ImageContainer.Jpeg
                }
            });
        }
    }

    [Fact]
    public async Task OpenPhoto_SetsCurrentDocument()
    {
        var inspector = new MockSourceInspector();
        using var pipeline = new EditOpenPipeline(inspector);
        var photoPath = CreateTempFile("sample.jpg");

        bool result = await pipeline.OpenMediaAsync(photoPath);

        Assert.True(result);
        Assert.Equal(EditSessionState.Ready, pipeline.SessionState);
        Assert.NotNull(pipeline.CurrentDocument);
        Assert.Equal(photoPath, pipeline.CurrentDocument.PrimaryPath);
        Assert.Equal(EditMediaKind.Photo, pipeline.CurrentDocument.MediaKind);
        Assert.Equal((uint)4032, pipeline.CurrentDocument.Width);
        Assert.Equal((uint)3024, pipeline.CurrentDocument.Height);
    }

    [Fact]
    public async Task OpenVideo_SetsVideoDocument()
    {
        var inspector = new MockSourceInspector();
        using var pipeline = new EditOpenPipeline(inspector);
        var videoPath = CreateTempFile("clip.mp4");

        bool result = await pipeline.OpenMediaAsync(videoPath);

        Assert.True(result);
        Assert.Equal(EditSessionState.Ready, pipeline.SessionState);
        Assert.NotNull(pipeline.CurrentDocument);
        Assert.Equal(videoPath, pipeline.CurrentDocument.PrimaryPath);
        Assert.Equal(EditMediaKind.Video, pipeline.CurrentDocument.MediaKind);
        Assert.Equal(5.0, pipeline.CurrentDocument.DurationSeconds);
        Assert.Equal((uint)1920, pipeline.CurrentDocument.VideoWidth);
        Assert.Equal((uint)1080, pipeline.CurrentDocument.VideoHeight);
    }

    [Fact]
    public async Task NewOpen_InvalidatesPreviousOpen()
    {
        var pathA = CreateTempFile("A.jpg");
        var pathB = CreateTempFile("B.jpg");

        var tcsA = new TaskCompletionSource<bool>();

        var inspector = new MockSourceInspector
        {
            OnInspect = async (prim, sec, ct) =>
            {
                if (prim == pathA)
                {
                    await tcsA.Task;
                    ct.ThrowIfCancellationRequested();
                }
                return new SourceMediaFacts
                {
                    Protocol = SourceProtocol.NonLive,
                    PrimaryImage = new ImageFacts { IsPresent = true, Width = 100, Height = 100 }
                };
            }
        };

        using var pipeline = new EditOpenPipeline(inspector);

        var taskA = pipeline.OpenMediaAsync(pathA);
        Assert.Equal(EditSessionState.Loading, pipeline.SessionState);

        var taskB = pipeline.OpenMediaAsync(pathB);
        bool resultB = await taskB;

        // 放行 A
        tcsA.TrySetResult(true);
        bool resultA = await taskA;

        Assert.False(resultA, "Old request A must be invalidated and return false.");
        Assert.True(resultB, "New request B must succeed.");
        Assert.Equal(EditSessionState.Ready, pipeline.SessionState);
        Assert.NotNull(pipeline.CurrentDocument);
        Assert.Equal(pathB, pipeline.CurrentDocument.PrimaryPath);
    }

    [Fact]
    public async Task FailedOpen_DoesNotOverwriteCurrentDocument()
    {
        var inspector = new MockSourceInspector();
        using var pipeline = new EditOpenPipeline(inspector);
        var pathA = CreateTempFile("valid.jpg");

        bool resultA = await pipeline.OpenMediaAsync(pathA);
        Assert.True(resultA);
        Assert.Equal(pathA, pipeline.CurrentDocument?.PrimaryPath);
        var docA = pipeline.CurrentDocument;

        // 尝试打开不存在的文件
        bool resultMissing = await pipeline.OpenMediaAsync(Path.Combine(_tempDir, "non_existent.jpg"));

        Assert.False(resultMissing);
        Assert.Same(docA, pipeline.CurrentDocument);
        Assert.Equal(EditSessionState.Ready, pipeline.SessionState);
    }

    [Fact]
    public async Task Rapid_A_B_A_FinalDocumentIsA()
    {
        var pathA = CreateTempFile("A.jpg");
        var pathB = CreateTempFile("B.jpg");

        var inspector = new MockSourceInspector
        {
            OnInspect = async (prim, sec, ct) =>
            {
                await Task.Delay(prim == pathA ? 30 : 10, ct);
                return new SourceMediaFacts
                {
                    Protocol = SourceProtocol.NonLive,
                    PrimaryImage = new ImageFacts { IsPresent = true, Width = 800, Height = 600 }
                };
            }
        };

        using var pipeline = new EditOpenPipeline(inspector);

        var taskA1 = pipeline.OpenMediaAsync(pathA);
        var taskB = pipeline.OpenMediaAsync(pathB);
        var taskA2 = pipeline.OpenMediaAsync(pathA);

        await Task.WhenAll(taskA1, taskB, taskA2);

        Assert.Equal(EditSessionState.Ready, pipeline.SessionState);
        Assert.NotNull(pipeline.CurrentDocument);
        Assert.Equal(pathA, pipeline.CurrentDocument.PrimaryPath);
    }

    [Fact]
    public async Task DragDrop_MultipleFiles_OnlyOneBecomesCurrentDocument()
    {
        var path1 = CreateTempFile("first.jpg");
        var path2 = CreateTempFile("second.jpg");
        var path3 = CreateTempFile("third.mp4");

        var inspector = new MockSourceInspector();
        using var pipeline = new EditOpenPipeline(inspector);

        var dropResult = await pipeline.ProcessDroppedFilesAsync(new[] { path1, path2, path3 });

        Assert.True(dropResult.Succeeded);
        Assert.Equal(3, dropResult.Candidates.Count);
        Assert.NotNull(dropResult.OpenedRequest);
        Assert.Equal(path1, dropResult.OpenedRequest.PrimaryPath);

        // 确保且仅有首个主媒体建立为当前文档
        Assert.Equal(EditSessionState.Ready, pipeline.SessionState);
        Assert.NotNull(pipeline.CurrentDocument);
        Assert.Equal(path1, pipeline.CurrentDocument.PrimaryPath);
    }

    [Fact]
    public async Task ClearDuringOpen_PreventsLateReady()
    {
        var pathA = CreateTempFile("slow.jpg");
        var tcs = new TaskCompletionSource<bool>();

        var inspector = new MockSourceInspector
        {
            OnInspect = async (prim, sec, ct) =>
            {
                await tcs.Task;
                ct.ThrowIfCancellationRequested();
                return new SourceMediaFacts
                {
                    Protocol = SourceProtocol.NonLive,
                    PrimaryImage = new ImageFacts { IsPresent = true, Width = 800, Height = 600 }
                };
            }
        };

        using var pipeline = new EditOpenPipeline(inspector);

        var openTask = pipeline.OpenMediaAsync(pathA);
        Assert.Equal(EditSessionState.Loading, pipeline.SessionState);

        // 中途关闭会话
        pipeline.Close();
        Assert.Equal(EditSessionState.Closed, pipeline.SessionState);
        Assert.Null(pipeline.CurrentDocument);

        // 放行后台异步
        tcs.TrySetResult(true);
        bool result = await openTask;

        Assert.False(result);
        Assert.Equal(EditSessionState.Closed, pipeline.SessionState);
        Assert.Null(pipeline.CurrentDocument);
    }

    [Fact]
    public async Task UnsupportedFile_FailsClosed()
    {
        var inspector = new MockSourceInspector();
        using var pipeline = new EditOpenPipeline(inspector);
        var badPath = CreateTempFile("document.txt", new byte[] { 1, 2, 3 });

        bool result = await pipeline.OpenMediaAsync(badPath);

        Assert.False(result);
        Assert.Equal(EditSessionState.Closed, pipeline.SessionState);
        Assert.Null(pipeline.CurrentDocument);
    }

    [Fact]
    public async Task SlowOpen_ThenClose_LateInspectionFinishes_CurrentDocumentNeverReappears_And_SessionNeverReturnsToReady()
    {
        var pathA = CreateTempFile("slow_A.jpg");
        var inspectionBarrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var inspector = new MockSourceInspector
        {
            OnInspect = async (prim, sec, ct) =>
            {
                await inspectionBarrier.Task;
                ct.ThrowIfCancellationRequested();
                return new SourceMediaFacts
                {
                    Protocol = SourceProtocol.NonLive,
                    PrimaryImage = new ImageFacts { IsPresent = true, Width = 1920, Height = 1080 }
                };
            }
        };

        using var pipeline = new EditOpenPipeline(inspector);

        var docHistory = new List<EditDocument?>();
        var stateHistory = new List<EditSessionState>();

        pipeline.DocumentChanged += doc => docHistory.Add(doc);
        pipeline.SessionStateChanged += state => stateHistory.Add(state);

        // 1. 发起慢打开
        var openTask = pipeline.OpenMediaAsync(pathA);

        Assert.Equal(EditSessionState.Loading, pipeline.SessionState);
        Assert.NotNull(pipeline.CurrentDocument);
        Assert.Equal(EditSessionState.Loading, stateHistory.Last());
        Assert.Same(pipeline.CurrentDocument, docHistory.Last());

        // 2. Clear / Close 操作介入：先作废 generation 并 FailClosed
        pipeline.Close();

        Assert.Equal(EditSessionState.Closed, pipeline.SessionState);
        Assert.Null(pipeline.CurrentDocument);
        Assert.Equal(EditSessionState.Closed, stateHistory.Last());
        Assert.Null(docHistory.Last());

        int docEventsAtClose = docHistory.Count;
        int stateEventsAtClose = stateHistory.Count;

        // 3. 放行后台异步 inspection
        inspectionBarrier.TrySetResult(true);
        bool openResult = await openTask;

        // 4. 断言：旧请求已被作废，不得重新出现，Session 绝不能回 Ready
        Assert.False(openResult, "Cancelled/closed open task must return false.");
        Assert.Null(pipeline.CurrentDocument);
        Assert.Equal(EditSessionState.Closed, pipeline.SessionState);

        // 5. 断言：Close 后不得有任何迟到事件推送
        Assert.Equal(docEventsAtClose, docHistory.Count);
        Assert.Equal(stateEventsAtClose, stateHistory.Count);
        Assert.DoesNotContain(EditSessionState.Ready, stateHistory.Skip(stateEventsAtClose));
    }
}

// ==================== Merged from Editor/EditPreviewCoordinatorTests.cs ====================

[Trait("Category", "EditPreview")]
public sealed class EditPreviewCoordinatorTests
{
    private sealed class MockImage
    {
        public string Path { get; }
        public MockImage(string path) => Path = path;
    }

    [Fact]
    public void SequentialRequests_LateResultDoesNotOverwriteNewerRequest()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);

        long reqA = coordinator.BeginRequest(@"C:\Photos\A.jpg", CancellationToken.None, out var tokenA);
        Assert.Equal(1, reqA);
        Assert.False(tokenA.IsCancellationRequested);
        Assert.True(coordinator.IsCurrentRequest(reqA, @"C:\Photos\A.jpg"));

        // 发起新请求 B，应自动打断并失效 A
        long reqB = coordinator.BeginRequest(@"C:\Photos\B.jpg", CancellationToken.None, out var tokenB);
        Assert.Equal(2, reqB);
        Assert.True(tokenA.IsCancellationRequested, "Request A's token should have been canceled.");
        Assert.False(tokenB.IsCancellationRequested);

        // 验证代数与路径防护：A 不再是当前有效请求
        Assert.False(coordinator.IsCurrentRequest(reqA, @"C:\Photos\A.jpg"));
        Assert.True(coordinator.IsCurrentRequest(reqB, @"C:\Photos\B.jpg"));
    }

    [Fact]
    public void CancelCurrent_CancelsTokenAndInvalidatesRequest()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);

        long req = coordinator.BeginRequest(@"C:\Photos\photo.jpg", CancellationToken.None, out var token);
        Assert.False(token.IsCancellationRequested);
        Assert.True(coordinator.IsCurrentRequest(req, @"C:\Photos\photo.jpg"));

        coordinator.CancelCurrent();

        Assert.True(token.IsCancellationRequested);
        Assert.False(coordinator.IsCurrentRequest(req, @"C:\Photos\photo.jpg"));
        Assert.Null(coordinator.LatestRequestPath);
    }

    [Fact]
    public void Cache_ReturnsExistingEntryOnSecondaryRequest()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        var img = new MockImage(@"C:\Photos\test.jpg");

        coordinator.PutCache(@"C:\Photos\test.jpg", img);

        bool hit = coordinator.TryGetCached(@"C:\Photos\test.jpg", out var cached);
        Assert.True(hit);
        Assert.Same(img, cached);
        Assert.Equal(1, coordinator.CachedCount);
    }

    [Fact]
    public void ActiveRequestA_ThenCachedB_InvalidatesA()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        var cachedImgB = new MockImage(@"C:\Photos\B.jpg");
        coordinator.PutCache(@"C:\Photos\B.jpg", cachedImgB);

        // 1. Begin/load A
        long reqA = coordinator.BeginRequest(@"C:\Photos\A.jpg", CancellationToken.None, out var tokenA);
        Assert.Equal(1, reqA);
        Assert.False(tokenA.IsCancellationRequested);
        Assert.True(coordinator.IsCurrentRequest(reqA, @"C:\Photos\A.jpg"));

        // 2. 请求 B（命中缓存）
        bool hit = coordinator.TryBeginCachedRequest(
            @"C:\Photos\B.jpg",
            CancellationToken.None,
            out long reqB,
            out var tokenB,
            out var cachedResult);

        // Assertions:
        // B cache hit
        Assert.True(hit);
        Assert.Same(cachedImgB, cachedResult);

        // A 必须立刻变 stale/cancelled
        Assert.True(tokenA.IsCancellationRequested, "In-flight request A must be cancelled upon cached B request.");
        Assert.False(coordinator.IsCurrentRequest(reqA, @"C:\Photos\A.jpg"), "Request A must become stale.");

        // current request 必须是 B
        Assert.True(coordinator.IsCurrentRequest(reqB, @"C:\Photos\B.jpg"));
        Assert.Equal(@"C:\Photos\B.jpg", coordinator.LatestRequestPath);
        Assert.Equal(reqB, coordinator.CurrentRequestId);
        Assert.False(tokenB.IsCancellationRequested);
    }

    [Fact]
    public void CachedRequest_GetsRealRequestId()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        var cachedImg = new MockImage(@"C:\Photos\cached.jpg");
        coordinator.PutCache(@"C:\Photos\cached.jpg", cachedImg);

        long initialId = coordinator.CurrentRequestId;
        bool hit = coordinator.TryBeginCachedRequest(
            @"C:\Photos\cached.jpg",
            CancellationToken.None,
            out long reqId,
            out _,
            out var result);

        Assert.True(hit);
        Assert.NotNull(result);
        Assert.NotEqual(0, reqId);
        Assert.True(reqId > initialId);
        Assert.Equal(reqId, coordinator.CurrentRequestId);
    }

    [Fact]
    public void CachedRequest_UpdatesLatestRequestPath()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        var cachedImgB = new MockImage(@"C:\Photos\B.jpg");
        coordinator.PutCache(@"C:\Photos\B.jpg", cachedImgB);

        coordinator.BeginRequest(@"C:\Photos\A.jpg", CancellationToken.None, out _);
        Assert.Equal(@"C:\Photos\A.jpg", coordinator.LatestRequestPath);

        coordinator.TryBeginCachedRequest(
            @"C:\Photos\B.jpg",
            CancellationToken.None,
            out _,
            out _,
            out _);

        Assert.Equal(@"C:\Photos\B.jpg", coordinator.LatestRequestPath);
    }

    [Fact]
    public void RapidSwitching_A_B_A_FinalIsActiveAndPreviousCancelled()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);

        // A (1)
        long reqA1 = coordinator.BeginRequest(@"C:\Photos\A.jpg", CancellationToken.None, out var tokenA1);
        // B (2)
        long reqB = coordinator.BeginRequest(@"C:\Photos\B.jpg", CancellationToken.None, out var tokenB);
        // A (3)
        long reqA2 = coordinator.BeginRequest(@"C:\Photos\A.jpg", CancellationToken.None, out var tokenA2);

        Assert.True(tokenA1.IsCancellationRequested);
        Assert.True(tokenB.IsCancellationRequested);
        Assert.False(tokenA2.IsCancellationRequested);

        Assert.False(coordinator.IsCurrentRequest(reqA1, @"C:\Photos\A.jpg"));
        Assert.False(coordinator.IsCurrentRequest(reqB, @"C:\Photos\B.jpg"));
        Assert.True(coordinator.IsCurrentRequest(reqA2, @"C:\Photos\A.jpg"));
        Assert.Equal(@"C:\Photos\A.jpg", coordinator.LatestRequestPath);
        Assert.Equal(reqA2, coordinator.CurrentRequestId);
    }

    [Fact]
    public void CacheEviction_ExceedingCapacityEvictsLeastRecentlyUsed()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);

        var img1 = new MockImage(@"C:\Photos\1.jpg");
        var img2 = new MockImage(@"C:\Photos\2.jpg");
        var img3 = new MockImage(@"C:\Photos\3.jpg");
        var img4 = new MockImage(@"C:\Photos\4.jpg");

        coordinator.PutCache(img1.Path, img1);
        coordinator.PutCache(img2.Path, img2);
        coordinator.PutCache(img3.Path, img3);
        Assert.Equal(3, coordinator.CachedCount);

        // 访问 1，使其变为最新访问（当前顺序：2(最旧), 3, 1(最新)）
        Assert.True(coordinator.TryGetCached(img1.Path, out _));

        // 插入 4，应淘汰最旧的 2
        coordinator.PutCache(img4.Path, img4);
        Assert.Equal(3, coordinator.CachedCount);

        Assert.False(coordinator.TryGetCached(img2.Path, out _), "img2 should have been evicted as LRU.");
        Assert.True(coordinator.TryGetCached(img1.Path, out _));
        Assert.True(coordinator.TryGetCached(img3.Path, out _));
        Assert.True(coordinator.TryGetCached(img4.Path, out _));
    }

    [Fact]
    public void Clear_ResetsCacheRequestStateAndCleansTempFiles()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_clear_{Guid.NewGuid():N}.jpg");
        File.WriteAllText(tempFile, "dummy");
        coordinator.RegisterTempFile(tempFile);

        coordinator.PutCache(@"C:\Photos\1.jpg", new MockImage(@"C:\Photos\1.jpg"));
        coordinator.BeginRequest(@"C:\Photos\2.jpg", CancellationToken.None, out _);

        coordinator.Clear();

        Assert.Equal(0, coordinator.CachedCount);
        Assert.Null(coordinator.LatestRequestPath);
        Assert.Equal(0, coordinator.TrackedTempFileCount);
        Assert.False(File.Exists(tempFile), "Temp file should be deleted on Clear.");
    }

    [Fact]
    public void Dispose_PreventsSubsequentOperationsAndCleansResources()
    {
        var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_disp_{Guid.NewGuid():N}.jpg");
        File.WriteAllText(tempFile, "dummy");
        coordinator.RegisterTempFile(tempFile);

        coordinator.Dispose();

        Assert.True(coordinator.IsDisposed);
        Assert.False(File.Exists(tempFile), "Temp file should be deleted on Dispose.");
        Assert.Throws<ObjectDisposedException>(() => coordinator.BeginRequest(@"C:\Photos\test.jpg", CancellationToken.None, out _));
        Assert.Throws<ObjectDisposedException>(() => coordinator.PutCache(@"C:\Photos\test.jpg", new MockImage(@"C:\Photos\test.jpg")));
        Assert.Throws<ObjectDisposedException>(() => coordinator.TryGetCached(@"C:\Photos\test.jpg", out _));
    }

    [Fact]
    public void TempFileLifecycle_DeleteTempFileDeletesTrackedAndPhysicalFile()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_del_{Guid.NewGuid():N}.jpg");
        File.WriteAllText(tempFile, "dummy");

        coordinator.RegisterTempFile(tempFile);
        Assert.Equal(1, coordinator.TrackedTempFileCount);

        coordinator.DeleteTempFile(tempFile);
        Assert.Equal(0, coordinator.TrackedTempFileCount);
        Assert.False(File.Exists(tempFile), "Physical file must be deleted.");
    }

    [Fact]
    public void TempFileLifecycle_CleansUpOnExceptionOrCancel()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_cancel_{Guid.NewGuid():N}.jpg");
        File.WriteAllText(tempFile, "dummy");

        coordinator.RegisterTempFile(tempFile);

        // 模拟解码过程中被取消或异常
        coordinator.CancelCurrent();
        coordinator.CleanupAllTempFiles();

        Assert.Equal(0, coordinator.TrackedTempFileCount);
        Assert.False(File.Exists(tempFile));
    }

    [Fact]
    public void TempRegistered_ThenOperationFailsBeforeOwnershipTransfer()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_fail_{Guid.NewGuid():N}.jpg");

        Action actFail = () =>
        {
            using var scope = coordinator.CreateTempFileScope(tempFile);
            File.WriteAllText(tempFile, "dummy partial write");
            Assert.True(File.Exists(tempFile));
            Assert.Equal(1, coordinator.TrackedTempFileCount);

            // 模拟在 encoder 或 FlushAsync 期间抛出异常，未能进入 TransferOwnership
            throw new InvalidOperationException("Simulation of failure during encode");
        };
        Assert.Throws<InvalidOperationException>(actFail);

        // 断言：内部作用域退出时 fail-closed，必须立即删除物理文件并清空跟踪
        Assert.False(File.Exists(tempFile), "Physical temp file must be deleted upon failure before ownership transfer.");
        Assert.Equal(0, coordinator.TrackedTempFileCount);
    }

    [Fact]
    public void TempRegistered_ThenCancelledBeforeOwnershipTransfer()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_canc_{Guid.NewGuid():N}.jpg");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Action actCancel = () =>
        {
            using var scope = coordinator.CreateTempFileScope(tempFile);
            File.WriteAllText(tempFile, "dummy partial write");
            Assert.True(File.Exists(tempFile));
            Assert.Equal(1, coordinator.TrackedTempFileCount);

            cts.Token.ThrowIfCancellationRequested();
            scope.TransferOwnership();
        };
        Assert.Throws<OperationCanceledException>(actCancel);

        Assert.False(File.Exists(tempFile), "Physical temp file must be deleted upon cancellation before ownership transfer.");
        Assert.Equal(0, coordinator.TrackedTempFileCount);
    }

    [Fact]
    public void Dispose_RacingWithTempRegistration()
    {
        var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_race_{Guid.NewGuid():N}.jpg");
        File.WriteAllText(tempFile, "dummy data created by background task");

        // UI 线程先调用了 Dispose
        coordinator.Dispose();
        Assert.True(coordinator.IsDisposed);

        // 后台任务此时尝试注册/创建作用域
        bool registered = coordinator.TryRegisterTempFile(tempFile);
        Assert.False(registered, "TryRegisterTempFile must reject registration when coordinator is disposed.");

        using (var scope = coordinator.CreateTempFileScope(tempFile))
        {
            // 作用域退出
        }

        Assert.False(File.Exists(tempFile), "Physical temp file must be deleted when racing with disposed coordinator.");
        Assert.Equal(0, coordinator.TrackedTempFileCount);
    }

    [Fact]
    public void TempFileScope_TransferOwnership_PreservesFileUntilOuterFinally()
    {
        using var coordinator = new EditPreviewCoordinator<MockImage>(maxCacheSize: 3);
        string tempFile = Path.Combine(Path.GetTempPath(), $"lpb_test_xfer_{Guid.NewGuid():N}.jpg");
        string transferredPath;

        using (var scope = coordinator.CreateTempFileScope(tempFile))
        {
            File.WriteAllText(tempFile, "valid decoded image data");
            transferredPath = scope.TransferOwnership();
            Assert.True(scope.IsTransferred);
        }

        // 作用域正常退出，但因已转移所有权，物理文件应保留给外层
        Assert.True(File.Exists(transferredPath), "Transferred temp file must NOT be deleted by inner scope.");
        Assert.Equal(1, coordinator.TrackedTempFileCount);

        // 外层 finally 执行 DeleteTempFile
        coordinator.DeleteTempFile(transferredPath);
        Assert.False(File.Exists(transferredPath));
        Assert.Equal(0, coordinator.TrackedTempFileCount);
    }
}
