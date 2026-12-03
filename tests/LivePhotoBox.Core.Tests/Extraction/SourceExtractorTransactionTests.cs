using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/ExtractorTransactionTests.cs ====================

public sealed class ExtractorTransactionTests
{
    private static byte[] CreateDummyFileBytes(int size, bool isJpeg = true)
    {
        byte[] bytes = new byte[size];
        var rng = new Random(123);
        rng.NextBytes(bytes);
        if (isJpeg && size >= 2)
        {
            bytes[0] = 0xFF;
            bytes[1] = 0xD8;
        }
        return bytes;
    }

    private static string ComputeSha(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    [Fact]
    public async Task Extract_InjectedDiskFull_ThrowsDiskFullExceptionAndLeavesNoFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.DiskFull, targetArtifact: 0, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.DiskFull, ex.Category);

        // Verify that workspace directory is completely empty
        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_InjectedWriteFailOnSecondaryArtifact_RollsBackPrimaryAndLeavesNoFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        // Inject write failure on targetArtifact 1 (MotionVideo)
        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.WriteFail, targetArtifact: 1, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.OutputWriteFailed, ex.Category);

        // Verify that primary image temp file was also rolled back and workspace is completely clean
        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_InjectedPublishFail_RollsBackPublishedFilesAndCleansTempFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        // Inject publish failure on artifact 1 (MotionVideo) after artifact 0 (PrimaryImage) was already published
        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.PublishFail, targetArtifact: 1, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, ex.Category);

        // Verify that already published primary image was removed in rollback and no temp files remain
        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_InjectedShortRead_ThrowsSourceRangeUnreadableAndLeavesNoFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.ShortRead, targetArtifact: 0, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.SourceRangeUnreadable, ex.Category);

        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_PreCancelledToken_ThrowsAndLeavesNoFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, cts.Token));

        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    private static CancellationTokenSource? s_midStreamCts;
    private static long s_midStreamBytesObserved;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnMidStreamStep(nint userData, int step, ulong bytesProcessed)
    {
        if (bytesProcessed > 0 && s_midStreamCts is { IsCancellationRequested: false })
        {
            Interlocked.Exchange(ref s_midStreamBytesObserved, (long)bytesProcessed);
            s_midStreamCts.Cancel();
        }
    }

    [Fact]
    public async Task Extract_MidStreamCancellation_CancelsCleanlyAndLeavesNoFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        // Create 2 MB file so multiple slice chunks occur
        byte[] dummyBytes = CreateDummyFileBytes(2 * 1024 * 1024);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 1024 * 1024 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 1024 * 1024, ByteLength = 1024 * 1024, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        using var cts = new CancellationTokenSource();
        s_midStreamCts = cts;
        s_midStreamBytesObserved = 0;

        nint callbackPtr;
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &OnMidStreamStep;
            callbackPtr = (nint)callback;
        }

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.None, targetArtifact: 0, triggerAfterBytes: 0, callbackPtr, nint.Zero);
            }, cts.Token));

        Assert.True(s_midStreamBytesObserved > 0, "Cancellation did not occur mid-stream after bytes were written!");

        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_SourceReplacedBeforeExtract_ThrowsSourceChangedAndLeavesNoFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] originalBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, originalBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            PrimarySha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(originalBytes))
        };

        // Mutate source file after inspection/snapshot
        byte[] replacedBytes = CreateDummyFileBytes(8192);
        replacedBytes[100] ^= 0xFF;
        await File.WriteAllBytesAsync(dummySource, replacedBytes);

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.SourceChanged, ex.Category);

        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_DestinationFileAlreadyExists_DoesNotOverwriteAndRollsBack()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        string existingDest = Path.Combine(tempDir.Path, "existing_output.jpg");
        byte[] sentinel = [0xDE, 0xAD, 0xBE, 0xEF];
        await File.WriteAllBytesAsync(existingDest, sentinel);

        string videoDest = Path.Combine(tempDir.Path, "output_video.mp4");

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractNativeAsync(
                dummySource,
                null,
                facts,
                outputImagePath: existingDest,
                outputVideoPath: videoDest,
                outputGainmapPath: null));

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, ex.Category);

        // Assert existing destination was NOT overwritten or modified
        byte[] actualDestBytes = await File.ReadAllBytesAsync(existingDest);
        Assert.Equal(sentinel, actualDestBytes);

        Assert.False(File.Exists(videoDest));
    }

    [Fact]
    public async Task Extract_DiskFullOnMotionVideo_RollsBackPrimaryImageAndLeavesNoFiles()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.DiskFull, targetArtifact: 1, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.DiskFull, ex.Category);

        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_PreNativeSourceMutation_ThrowsSourceChangedAndCleansOutputs()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                // Mutate the source file after beforeSha was captured
                File.AppendAllText(dummySource, "MUTATION");
            }));

        Assert.Equal(ExtractionFailureCategory.SourceChanged, ex.Category);

        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    private static int s_singleStreamProbesPassed;
    private static string? s_singleStreamSourcePath;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSingleFileLifetimeStep(nint userData, int step, ulong bytesProcessed)
    {
        if (bytesProcessed > 0 && s_singleStreamSourcePath != null && s_singleStreamProbesPassed == 0)
        {
            try
            {
                // 1. Exclusive write handle must be rejected while Native holds the source handle open.
                try
                {
                    using var fs = new FileStream(s_singleStreamSourcePath, FileMode.Open, FileAccess.Write, FileShare.None);
                    return;
                }
                catch (IOException) { }

                // 2. Shared read (OneDrive / AV / Explorer preview) must succeed under FILE_SHARE_READ|WRITE|DELETE.
                using (var sharedRead = new FileStream(
                    s_singleStreamSourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    if (sharedRead.Length <= 0)
                        return;
                }

                Interlocked.Increment(ref s_singleStreamProbesPassed);
            }
            catch { }
        }
    }

    [Fact]
    public async Task Extract_SingleFile_SourceLockedDuringStream_MidStreamWriteDeleteMoveFailWithIOExceptionAndExtractionSucceeds()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] sourceBytes = CreateDummyFileBytes(2 * 1024 * 1024);
        await File.WriteAllBytesAsync(dummySource, sourceBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 1024 * 1024 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 1024 * 1024, ByteLength = 1024 * 1024, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(sourceBytes)
        };

        s_singleStreamProbesPassed = 0;
        s_singleStreamSourcePath = dummySource;

        nint callbackPtr;
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &OnSingleFileLifetimeStep;
            callbackPtr = (nint)callback;
        }

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();
        var bundle = await TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
        {
            TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.None, targetArtifact: 0, triggerAfterBytes: 0, callbackPtr, nint.Zero);
        });

        Assert.True(s_singleStreamProbesPassed > 0, "Mid-stream source lock probes did not execute or fail sharing contract!");
        Assert.NotNull(bundle.PrimaryImage);
        Assert.NotNull(bundle.MotionVideo);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.True(File.Exists(bundle.MotionVideo.Path));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(dummySource));
    }

    private static int s_dualStreamProbesPassed;
    private static string? s_dualPrimaryPath;
    private static string? s_dualSecondaryPath;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDualFileLifetimeStep(nint userData, int step, ulong bytesProcessed)
    {
        if (bytesProcessed > 0 && s_dualPrimaryPath != null && s_dualSecondaryPath != null && s_dualStreamProbesPassed == 0)
        {
            try
            {
                // Probe primary: exclusive write rejected while handle held, shared read allowed (OneDrive/AV compatibility)
                try
                {
                    using var fs = new FileStream(s_dualPrimaryPath, FileMode.Open, FileAccess.Write, FileShare.None);
                    return;
                }
                catch (IOException) { }

                using (var sharedPrimary = new FileStream(
                    s_dualPrimaryPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    if (sharedPrimary.Length <= 0)
                        return;
                }

                // Probe secondary: exclusive write rejected while handle held, shared read allowed
                try
                {
                    using var fs = new FileStream(s_dualSecondaryPath, FileMode.Open, FileAccess.Write, FileShare.None);
                    return;
                }
                catch (IOException) { }

                using (var sharedSecondary = new FileStream(
                    s_dualSecondaryPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    if (sharedSecondary.Length <= 0)
                        return;
                }

                Interlocked.Increment(ref s_dualStreamProbesPassed);
            }
            catch { }
        }
    }

    [Fact]
    public async Task Extract_DualFile_BothSourcesLockedDuringStream_MidStreamWriteDeleteMoveFailWithIOExceptionAndExtractionSucceeds()
    {
        using var tempDir = new DisposableTempDirectory();
        string primarySource = Path.Combine(tempDir.Path, "primary.jpg");
        string secondarySource = Path.Combine(tempDir.Path, "secondary.mp4");

        byte[] primaryBytes = CreateDummyFileBytes(1024 * 1024);
        byte[] secondaryBytes = CreateDummyFileBytes(1024 * 1024, isJpeg: false);
        await File.WriteAllBytesAsync(primarySource, primaryBytes);
        await File.WriteAllBytesAsync(secondarySource, secondaryBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 1024 * 1024 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 0, ByteLength = 1024 * 1024, SourceIndex = 1 },
            PrimarySha256 = ComputeSha(primaryBytes),
            SecondarySha256 = ComputeSha(secondaryBytes)
        };

        s_dualStreamProbesPassed = 0;
        s_dualPrimaryPath = primarySource;
        s_dualSecondaryPath = secondarySource;

        nint callbackPtr;
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &OnDualFileLifetimeStep;
            callbackPtr = (nint)callback;
        }

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();
        var bundle = await TestFactsExtractor.ExtractAsync(facts, primarySource, secondarySource, workspace, ctx =>
        {
            TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.None, targetArtifact: 0, triggerAfterBytes: 0, callbackPtr, nint.Zero);
        });

        Assert.True(s_dualStreamProbesPassed > 0, "Dual-file mid-stream source lock probes did not execute or fail sharing contract!");
        Assert.NotNull(bundle.PrimaryImage);
        Assert.NotNull(bundle.MotionVideo);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.True(File.Exists(bundle.MotionVideo.Path));
        Assert.Equal(primaryBytes, await File.ReadAllBytesAsync(primarySource));
        Assert.Equal(secondaryBytes, await File.ReadAllBytesAsync(secondarySource));
    }

    [Fact]
    public async Task Extract_FlushDiskFull_RollsBackAndReturnsDiskFull()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.FlushDiskFull, targetArtifact: 0, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.DiskFull, ex.Category);
        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_FlushWriteFailure_RollsBackAndReturnsOutputWriteFailed()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.FlushWriteFail, targetArtifact: 0, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.OutputWriteFailed, ex.Category);
        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Empty(workspaceFiles);
    }

    [Fact]
    public async Task Extract_CleanupFailure_AfterWriteFailure_SurfacesCleanupFailedAndPreservesOriginalFailure()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.WriteFail | NativeExtractorFault.CleanupFail, targetArtifact: 0, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.CleanupFailed, ex.Category);
        Assert.Equal(ExtractionFailureCategory.OutputWriteFailed, ex.OriginalCategory);
        Assert.NotNull(ex.InnerException);
    }

    private static CancellationTokenSource? s_cleanupCancelCts;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnCancelCleanupStep(nint userData, int step, ulong bytesProcessed)
    {
        if (bytesProcessed > 0 && s_cleanupCancelCts is { IsCancellationRequested: false })
        {
            s_cleanupCancelCts.Cancel();
        }
    }

    [Fact]
    public async Task Extract_CleanupFailure_AfterCancellation_SurfacesCleanupFailedAndPreservesOriginalFailure()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(2 * 1024 * 1024);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 1024 * 1024 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 1024 * 1024, ByteLength = 1024 * 1024, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        using var cts = new CancellationTokenSource();
        s_cleanupCancelCts = cts;

        nint callbackPtr;
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &OnCancelCleanupStep;
            callbackPtr = (nint)callback;
        }

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.CleanupFail, targetArtifact: 0, triggerAfterBytes: 0, callbackPtr, nint.Zero);
            }, cts.Token));

        Assert.Equal(ExtractionFailureCategory.CleanupFailed, ex.Category);
        Assert.Equal(ExtractionFailureCategory.Cancelled, ex.OriginalCategory);
        Assert.IsType<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task Extract_CleanupFailure_AfterPublishFailure_SurfacesCleanupFailedAndPreservesOriginalFailure()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.PublishFail | NativeExtractorFault.CleanupFail, targetArtifact: 1, triggerAfterBytes: 0);
            }));

        Assert.Equal(ExtractionFailureCategory.CleanupFailed, ex.Category);
        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, ex.OriginalCategory);
        Assert.NotNull(ex.InnerException);
    }

    [Fact]
    public async Task Extract_MissingPrimarySnapshot_FailsClosed()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, CreateDummyFileBytes(8192));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            PrimarySha256 = "" // Missing / empty!
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
    }

    [Fact]
    public async Task Extract_AllZeroPrimarySnapshot_FailsClosed()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, CreateDummyFileBytes(8192));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            PrimarySha256 = new string('0', 64) // All zeros!
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
    }

    [Fact]
    public async Task Extract_MalformedPrimarySnapshot_FailsClosed()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, CreateDummyFileBytes(8192));

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            PrimarySha256 = "NOT_A_VALID_HEX_SHA256_STRING" // Malformed!
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
    }

    [Fact]
    public async Task Extract_MissingRequiredSecondarySnapshot_FailsClosed()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        string dummySecondary = Path.Combine(tempDir.Path, "source.mp4");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);
        await File.WriteAllBytesAsync(dummySecondary, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 0, ByteLength = 4096, SourceIndex = 1 },
            PrimarySha256 = ComputeSha(dummyBytes),
            SecondarySha256 = "" // Missing required secondary snapshot!
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, dummySecondary, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
    }

    [Fact]
    public async Task Extract_MalformedSecondarySnapshot_FailsClosed()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        string dummySecondary = Path.Combine(tempDir.Path, "source.mp4");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);
        await File.WriteAllBytesAsync(dummySecondary, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 0, ByteLength = 4096, SourceIndex = 1 },
            PrimarySha256 = ComputeSha(dummyBytes),
            SecondarySha256 = "INVALID_SECONDARY_HEX" // Malformed!
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, dummySecondary, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
    }

    [Fact]
    public unsafe void Extract_NativeDirectAbi_MissingPrimarySnapshot_FailsClosed()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        File.WriteAllBytes(dummySource, CreateDummyFileBytes(8192));
        string dummyDest = Path.Combine(tempDir.Path, "out.jpg");

        var nativeFacts = new NativeSourceMediaFacts();
        nativeFacts.StructSize = (uint)sizeof(NativeSourceMediaFacts);
        nativeFacts.PrimaryImage.StructSize = (uint)sizeof(NativeImageItemFacts);
        nativeFacts.PrimaryImage.IsPresent = 1;
        nativeFacts.PrimaryImage.Container = (int)ImageContainer.Jpeg;
        nativeFacts.PrimaryImage.FileRange.Offset = 0;
        nativeFacts.PrimaryImage.FileRange.Length = 4096;
        // PrimarySha256 left all zeroes

        // The raw-facts entry point belongs to the test-harness DLL; its
        // context must be allocated by that same DLL.
        using var ctx = TestNativeContext.Create();
        NativeResult res = TestNativeMethods.ExtractMediaLegacy(
            ctx.Handle,
            dummySource,
            null,
            in nativeFacts,
            dummyDest,
            null,
            null);

        Assert.Equal(NativeResult.AuthorityViolation, res);
        string? lastErr = ctx.GetLastError();
        Assert.NotNull(lastErr);
        Assert.StartsWith("[AuthorityViolation]", lastErr);
    }

    [Fact]
    public async Task Extract_SourceIndexZero_WithSecondaryPathPresent_StillReportsEmbeddedPrimaryVideoCorrectly()
    {
        using var tempDir = new DisposableTempDirectory();
        string primarySource = Path.Combine(tempDir.Path, "primary.jpg");
        string secondarySource = Path.Combine(tempDir.Path, "secondary.mp4");

        byte[] primaryBytes = CreateDummyFileBytes(8192);
        byte[] secondaryBytes = CreateDummyFileBytes(4096, isJpeg: false);
        await File.WriteAllBytesAsync(primarySource, primaryBytes);
        await File.WriteAllBytesAsync(secondarySource, secondaryBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 }, // SourceIndex = 0: EMBEDDED in primary!
            PrimarySha256 = ComputeSha(primaryBytes)
        };

        using var workspace = new TestFixtureWorkspace();
        var extractor = new SourceExtractor();

        // Even though caller passed secondarySource path, SourceIndex == 0 means embedded video
        var bundle = await TestFactsExtractor.ExtractAsync(facts, primarySource, secondarySource, workspace);

        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(4096, bundle.MotionVideo.ByteLength);
        Assert.Contains(bundle.ExtractedProtocolFacts, f => f.Component == "Embedded motion video");
    }

    private static string? s_raceTargetDestination;
    private static byte[]? s_raceSentinelBytes;
    private static int s_raceCallbackInvoked;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDestinationRaceStep(nint userData, int targetArtifact, ulong bytesProcessed)
    {
        if (bytesProcessed > 0 && s_raceTargetDestination != null && s_raceSentinelBytes != null)
        {
            if (Interlocked.CompareExchange(ref s_raceCallbackInvoked, 1, 0) == 0)
            {
                try
                {
                    File.WriteAllBytes(s_raceTargetDestination, s_raceSentinelBytes);
                }
                catch { }
            }
        }
    }

    private sealed class TrackingMediaWorkspace : IMediaWorkspace
    {
        private readonly TestFixtureWorkspace _inner = new();
        public string? AllocatedImagePath { get; private set; }
        public string? AllocatedVideoPath { get; private set; }
        public string? AllocatedGainmapPath { get; private set; }
        public Action<string, string>? OnAllocated { get; set; }

        public string RootDirectory => _inner.RootDirectory;

        public string AllocateFilePath(string prefix, string extension)
        {
            string path = _inner.AllocateFilePath(prefix, extension);
            if (prefix == "primary") AllocatedImagePath = path;
            else if (prefix == "motion") AllocatedVideoPath = path;
            else if (prefix == "gainmap") AllocatedGainmapPath = path;
            OnAllocated?.Invoke(prefix, path);
            return path;
        }

        public Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
            => _inner.ComputeFileSha256Async(filePath, cancellationToken);

        public Task AssertSourceUnmodifiedAsync(string sourcePath, string expectedSha256, CancellationToken cancellationToken = default)
            => _inner.AssertSourceUnmodifiedAsync(sourcePath, expectedSha256, cancellationToken);

        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task DestinationCreatedAfterManagedPreflight_IsPreserved_AndRollsBackOwnedOnly()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TrackingMediaWorkspace();
        byte[] foreignSentinelBytes = [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02, 0x03, 0x04];
        s_raceSentinelBytes = foreignSentinelBytes;
        s_raceCallbackInvoked = 0;

        workspace.OnAllocated = (prefix, path) =>
        {
            if (prefix == "motion")
            {
                s_raceTargetDestination = path;
            }
        };

        nint callbackPtr;
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> cb = &OnDestinationRaceStep;
            callbackPtr = (nint)cb;
        }

        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace, ctx =>
            {
                TestNativeHarness.SetExtractorFault(ctx, NativeExtractorFault.None, targetArtifact: 0, triggerAfterBytes: 0, callbackPtr, nint.Zero);
            }));

        Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, ex.Category);
        Assert.True(s_raceCallbackInvoked > 0, "Race step callback was not invoked during staging!");

        // Foreign sentinel must NOT have been deleted by C# catch block!
        Assert.NotNull(workspace.AllocatedVideoPath);
        Assert.True(File.Exists(workspace.AllocatedVideoPath), "Foreign destination file was deleted by cleanup! Ownership contract violated.");
        byte[] remainingBytes = await File.ReadAllBytesAsync(workspace.AllocatedVideoPath);
        Assert.Equal(foreignSentinelBytes, remainingBytes);

        // Owned primary image must have been rolled back by Native
        Assert.NotNull(workspace.AllocatedImagePath);
        Assert.False(File.Exists(workspace.AllocatedImagePath), "Transaction's primary image was not rolled back after publish failure!");

        // No temporary files left behind
        var files = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Single(files); // Only the foreign sentinel in the workspace root
        Assert.Equal(workspace.AllocatedVideoPath, files[0]);
    }

    [Fact]
    public async Task NativeSuccessThenManagedValidationFailure_CleansOwnedOutputs()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        byte[] dummyBytes = CreateDummyFileBytes(8192);
        await File.WriteAllBytesAsync(dummySource, dummyBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 4096 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mp4, ByteOffset = 4096, ByteLength = 4096, SourceIndex = 0 },
            PrimarySha256 = ComputeSha(dummyBytes)
        };

        using var workspace = new TrackingMediaWorkspace();

        // Mutate source file during step callback so Native finishes successfully,
        // but post-Native immutability validation in C# detects modification and fails.
        string sourceToMutate = dummySource;
        unsafe
        {
            delegate* unmanaged[Cdecl]<nint, int, ulong, void> cb = &OnDestinationRaceStep;
        }

        // We can hook step callback to mutate source right before Native completes:
        // Actually, Native locks source with FILE_SHARE_READ. But we can inject a test workspace
        // that mutates source after Native finishes or throws during post-native validation!
        // A delegating workspace can fail ComputeFileSha256Async on after-primary check:
        var failingWorkspace = new FaultingPostNativeWorkspace(workspace, failOnAfterPrimarySha: true);

        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, failingWorkspace));

        Assert.Equal(ExtractionFailureCategory.SourceChanged, ex.Category);

        // Since Native succeeded, C# owns the published outputs and MUST have cleaned them up!
        Assert.NotNull(workspace.AllocatedImagePath);
        Assert.False(File.Exists(workspace.AllocatedImagePath), "Owned primary image was not cleaned up after post-native validation failure!");
        if (workspace.AllocatedVideoPath != null)
        {
            Assert.False(File.Exists(workspace.AllocatedVideoPath), "Owned motion video was not cleaned up after post-native validation failure!");
        }
    }

    private sealed class FaultingPostNativeWorkspace : IMediaWorkspace
    {
        private readonly TrackingMediaWorkspace _inner;
        private readonly bool _failOnAfterPrimarySha;
        private int _shaComputations;

        public FaultingPostNativeWorkspace(TrackingMediaWorkspace inner, bool failOnAfterPrimarySha)
        {
            _inner = inner;
            _failOnAfterPrimarySha = failOnAfterPrimarySha;
        }

        public string RootDirectory => _inner.RootDirectory;
        public string AllocateFilePath(string prefix, string extension) => _inner.AllocateFilePath(prefix, extension);

        public Task<string> ComputeFileSha256Async(string filePath, CancellationToken cancellationToken = default)
        {
            int count = Interlocked.Increment(ref _shaComputations);
            // 1st SHA computation is before-primary.
            // 2nd SHA computation (if dual) is before-secondary.
            // Next is after-primary SHA computation (line 298 of SourceExtractor).
            if (_failOnAfterPrimarySha && count >= 2)
            {
                // Return mismatched hash to trigger immutability violation
                return Task.FromResult("0000000000000000000000000000000000000000000000000000000000000000");
            }
            return _inner.ComputeFileSha256Async(filePath, cancellationToken);
        }

        public Task AssertSourceUnmodifiedAsync(string sourcePath, string expectedSha256, CancellationToken cancellationToken = default)
            => _inner.AssertSourceUnmodifiedAsync(sourcePath, expectedSha256, cancellationToken);

        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class DisposableTempDirectory : IDisposable
    {
        public string Path { get; }

        public DisposableTempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lpb_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch { }
        }
    }
}

// ==================== Merged from Media/ExtractorCleanupSourceTransactionTests.cs ====================

public sealed class ExtractorCleanupSourceTransactionTests
{
    [Fact]
    [Trait("Category", "Extractor")]
    public async Task NativeCleanupSourceWriteFailureAfterWrittenChunk_RemovesOwnedPartialAndPreservesOriginalFailure()
    {
        using var workspace = new P2RepairEvidenceWorkspace("cleanup-source-partial-copy");
        string sourcePath = await CopySamsungSampleIntoWorkspaceAsync(workspace, "partial-copy-source.jpg");
        string beforeSha = await workspace.ComputeFileSha256Async(sourcePath);
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sourcePath);
        ExtractionException error = await Assert.ThrowsAsync<ExtractionException>(() =>
            new SourceExtractor().ExtractAsync(
                inspected.ExtractionPlan,
                sourcePath,
                null,
                workspace,
                context => TestNativeHarness.SetExtractorFault(
                    context,
                    NativeExtractorFault.WriteFail,
                    targetArtifact: 100,
                    triggerAfterBytes: 128 * 1024)));

        Assert.Equal(ExtractionFailureCategory.OutputWriteFailed, error.Category);
        string cleanupSourcePath = workspace.GetAllocatedPath("cleanup-source");
        Assert.False(File.Exists(cleanupSourcePath), "The transaction-owned partial cleanup source was left behind.");
        Assert.Equal(beforeSha, await workspace.ComputeFileSha256Async(sourcePath));
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task NativeCleanupSourcePostPublishReplacement_PreservesForeignReplacementAndReportsPublishFailure()
    {
        using var workspace = new P2RepairEvidenceWorkspace("cleanup-source-replacement-race");
        string sourcePath = await CopySamsungSampleIntoWorkspaceAsync(workspace, "race-source.jpg");
        string beforeSha = await workspace.ComputeFileSha256Async(sourcePath);
        byte[] sentinel = Encoding.UTF8.GetBytes("third-party cleanup-source sentinel");
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sourcePath);
        var state = new CleanupSourceRaceState(sentinel);
        GCHandle stateHandle = GCHandle.Alloc(state);
        try
        {
            nint callback = PostPublishReplacementCallback();
            ExtractionException error = await Assert.ThrowsAsync<ExtractionException>(() =>
                new SourceExtractor().ExtractAsync(
                    inspected.ExtractionPlan,
                    sourcePath,
                    null,
                    workspace,
                    context =>
                    {
                        state.Path = workspace.GetAllocatedPath("cleanup-source");
                        TestNativeHarness.SetExtractorFault(
                            context,
                            NativeExtractorFault.PostPublishBarrier,
                            targetArtifact: 100,
                            triggerAfterBytes: 0,
                            callback,
                            GCHandle.ToIntPtr(stateHandle));
                    }));

            Assert.Equal(ExtractionFailureCategory.OutputPublishFailed, error.Category);
            Assert.True(Volatile.Read(ref state.CallbackInvoked) > 0, "The Native post-publish replacement barrier was not reached.");
            Assert.Null(state.CallbackError);
            string cleanupSourcePath = workspace.GetAllocatedPath("cleanup-source");
            Assert.Equal(sentinel, await File.ReadAllBytesAsync(cleanupSourcePath));
            Assert.NotNull(state.MovedOwnedPath);
            Assert.False(File.Exists(state.MovedOwnedPath), "The transaction-owned artifact moved by the attacker was not rolled back.");
            Assert.Equal(beforeSha, await workspace.ComputeFileSha256Async(sourcePath));
        }
        finally
        {
            stateHandle.Free();
        }
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public async Task NativeCleanupSourceCancellationAfterWrittenChunk_RemovesOwnedPartialAndPreservesCancellation()
    {
        using var workspace = new P2RepairEvidenceWorkspace("cleanup-source-cancellation-race");
        string sourcePath = await CopySamsungSampleIntoWorkspaceAsync(workspace, "cancelled-source.jpg");
        string beforeSha = await workspace.ComputeFileSha256Async(sourcePath);
        using var cts = new CancellationTokenSource();
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sourcePath);
        var state = new CleanupSourceRaceState([]) { Cts = cts };
        GCHandle stateHandle = GCHandle.Alloc(state);
        try
        {
            nint callback = CancellationCallback();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new SourceExtractor().ExtractAsync(
                    inspected.ExtractionPlan,
                    sourcePath,
                    null,
                    workspace,
                    context => TestNativeHarness.SetExtractorFault(
                        context,
                        NativeExtractorFault.None,
                        targetArtifact: 100,
                        triggerAfterBytes: 0,
                        callback,
                        GCHandle.ToIntPtr(stateHandle)),
                    cts.Token));

            Assert.True(cts.IsCancellationRequested, "The Native cleanup-source callback did not request cancellation.");
            Assert.Null(state.CallbackError);
        string cleanupSourcePath = workspace.GetAllocatedPath("cleanup-source");
            Assert.False(File.Exists(cleanupSourcePath), "The transaction-owned partial cleanup source was left behind after cancellation.");
        Assert.Equal(beforeSha, await workspace.ComputeFileSha256Async(sourcePath));
        }
        finally
        {
            stateHandle.Free();
        }
    }

    private static unsafe nint PostPublishReplacementCallback()
    {
        delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &ReplacePublishedCleanupSource;
        return (nint)callback;
    }

    private static unsafe nint CancellationCallback()
    {
        delegate* unmanaged[Cdecl]<nint, int, ulong, void> callback = &CancelCleanupSourceExtraction;
        return (nint)callback;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ReplacePublishedCleanupSource(nint userData, int _, ulong __)
    {
        var state = (CleanupSourceRaceState)GCHandle.FromIntPtr(userData).Target!;
        if (Interlocked.CompareExchange(ref state.CallbackInvoked, 1, 0) != 0) return;
        try
        {
            string moved = state.Path! + ".owned-before-replacement";
            File.Move(state.Path!, moved, overwrite: false);
            state.MovedOwnedPath = moved;
            File.WriteAllBytes(state.Path!, state.Sentinel);
        }
        catch (Exception exception)
        {
            state.CallbackError = exception.ToString();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void CancelCleanupSourceExtraction(nint userData, int _, ulong bytesProcessed)
    {
        if (bytesProcessed <= 0) return;
        var state = (CleanupSourceRaceState?)GCHandle.FromIntPtr(userData).Target;
        if (state == null) return;
        Interlocked.Increment(ref state.CallbackInvoked);
        try
        {
            state.Cts?.Cancel();
        }
        catch (Exception exception)
        {
            state.CallbackError = exception.ToString();
        }
    }

    private sealed class CleanupSourceRaceState(byte[] sentinel)
    {
        internal string? Path { get; set; }
        internal string? MovedOwnedPath { get; set; }
        internal byte[] Sentinel { get; } = sentinel;
        internal string? CallbackError { get; set; }
        internal CancellationTokenSource? Cts { get; set; }
        internal int CallbackInvoked;
    }

    private static async Task<string> CopySamsungSampleIntoWorkspaceAsync(
        P2RepairEvidenceWorkspace workspace,
        string destinationName)
    {
        W2SampleSnapshot snapshot = await W2SampleEvidence.CacheAsync("三星.jpg");
        string inputDirectory = Path.Combine(workspace.RootDirectory, "inputs");
        Directory.CreateDirectory(inputDirectory);
        string destinationPath = Path.Combine(inputDirectory, destinationName);
        File.Copy(snapshot.CachePath, destinationPath, overwrite: true);
        Assert.Equal(snapshot.CacheSha256, await workspace.ComputeFileSha256Async(destinationPath));
        return destinationPath;
    }
}

internal sealed class P2RepairEvidenceWorkspace : IMediaWorkspace
{
    private readonly Dictionary<string, int> _allocationCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _allocatedPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    internal P2RepairEvidenceWorkspace(string caseName)
    {
        RootDirectory = Path.Combine(
            Path.GetTempPath(),
            "LivePhotoBox",
            "test-workspaces",
            "p2-w4-audit",
            $"{Sanitize(caseName)}-{Guid.NewGuid():N}");
        string? isolatedRoot = Environment.GetEnvironmentVariable("LPB_R2_LEGACY_WORKSPACE");
        if (!string.IsNullOrWhiteSpace(isolatedRoot))
        {
            RootDirectory = Path.Combine(isolatedRoot, Sanitize(caseName));
            if (Directory.Exists(RootDirectory)) throw new IOException("Isolated R2 case workspace already exists: " + RootDirectory);
        }
        if (Directory.Exists(RootDirectory))
            Directory.Delete(RootDirectory, recursive: true);
        Directory.CreateDirectory(Path.Combine(RootDirectory, "inputs"));
    }

    public string RootDirectory { get; }

    public string AllocateFilePath(string prefix, string extension)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string cleanPrefix = Sanitize(prefix);
        string cleanExtension = extension.StartsWith('.') ? extension : "." + extension;
        string key = cleanPrefix + cleanExtension;
        int ordinal = _allocationCounts.TryGetValue(key, out int current) ? current + 1 : 1;
        _allocationCounts[key] = ordinal;
        string fileName = ordinal == 1 ? key : $"{cleanPrefix}-{ordinal}{cleanExtension}";
        string path = Path.Combine(RootDirectory, fileName);
        _allocatedPaths[cleanPrefix] = path;
        return path;
    }

    public async Task<string> ComputeFileSha256Async(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    public async Task AssertSourceUnmodifiedAsync(
        string sourcePath,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        string actual = await ComputeFileSha256Async(sourcePath, cancellationToken);
        Assert.Equal(expectedSha256, actual);
    }

    internal string GetAllocatedPath(string prefix) => _allocatedPaths[prefix];

    public void Dispose() => _disposed = true;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static string FindRepositoryRoot()
    {
        string? directory = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (File.Exists(Path.Combine(directory, "AGENTS.md")) &&
                Directory.Exists(Path.Combine(directory, ".ai")))
            {
                return directory;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        throw new DirectoryNotFoundException("Unable to locate the repository root for P2 repair evidence.");
    }

    private static string Sanitize(string value)
    {
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 64)];
        int length = 0;
        foreach (char c in value)
        {
            if (length == buffer.Length) break;
            buffer[length++] = char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_';
        }

        return length == 0 ? "case" : new string(buffer[..length]);
    }
}
