using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System;
using Microsoft.Win32.SafeHandles;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/SourceExtractorTests.cs ====================

public sealed class SourceExtractorTests
{
    private static string ResolveSample(string fileName) => TestSampleResolver.ResolveSample(fileName);

    [Theory]
    [InlineData("oppo.jpg")]
    [InlineData("vivo.jpg")]
    [InlineData("三星.jpg")]
    [InlineData("华为-Mate80.jpg")]
    [InlineData("小米.jpg")]
    [InlineData("红米老款-GV1.JPG")]
    [Trait("Category", "RealSamples")]
    public async Task Extract_SingleFileSamples_ExtractsValidImageAndVideo(string sampleName)
    {
        string sample = ResolveSample(sampleName);
        string beforeSha = await ComputeSha256Async(sample);

        var inspector = new SourceInspector();
        using var inspected = await inspector.InspectWithPlanAsync(sample);
        var facts = inspected.Facts;

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();
        var bundle = await extractor.ExtractAsync(inspected.ExtractionPlan, sample, null, workspace);
        using var cleanupAuthority = bundle.CleanupPlan;

        Assert.NotNull(bundle.PrimaryImage);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.True(bundle.PrimaryImage.ByteLength > 0);

        byte[] imgHeader = new byte[12];
        using (var fs = File.OpenRead(bundle.PrimaryImage.Path))
        {
            fs.ReadExactly(imgHeader, 0, 12);
        }
        Assert.Equal(0xFF, imgHeader[0]);
        Assert.Equal(0xD8, imgHeader[1]);

        if (facts.MotionVideo != null && facts.MotionVideo.IsPresent)
        {
            Assert.NotNull(bundle.MotionVideo);
            Assert.True(File.Exists(bundle.MotionVideo.Path));
            Assert.True(bundle.MotionVideo.ByteLength > 0);

            byte[] vidHeader = new byte[12];
            using (var fs = File.OpenRead(bundle.MotionVideo.Path))
            {
                fs.ReadExactly(vidHeader, 0, 12);
            }
            Assert.Equal((byte)'f', vidHeader[4]);
            Assert.Equal((byte)'t', vidHeader[5]);
            Assert.Equal((byte)'y', vidHeader[6]);
            Assert.Equal((byte)'p', vidHeader[7]);
        }

        if (sampleName == "vivo.jpg")
        {
            Assert.NotNull(bundle.GainMap);
            Assert.True(File.Exists(bundle.GainMap.Path));
            byte[] gmHeader = new byte[2];
            using (var fs = File.OpenRead(bundle.GainMap.Path))
            {
                fs.ReadExactly(gmHeader, 0, 2);
            }
            Assert.Equal(0xFF, gmHeader[0]);
            Assert.Equal(0xD8, gmHeader[1]);
        }

        string afterSha = await ComputeSha256Async(sample);
        Assert.Equal(beforeSha, afterSha);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Extract_AppleDualFile_ExtractsValidArtifacts()
    {
        string img = ResolveSample("苹果双文件.HEIC");
        string mov = ResolveSample("苹果双文件.MOV");
        string imgBeforeSha = await ComputeSha256Async(img);
        string movBeforeSha = await ComputeSha256Async(mov);

        var inspector = new SourceInspector();
        using var inspected = await inspector.InspectWithPlanAsync(img, mov);

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();
        var bundle = await extractor.ExtractAsync(inspected.ExtractionPlan, img, mov, workspace);
        using var cleanupAuthority = bundle.CleanupPlan;

        Assert.NotNull(bundle.PrimaryImage);
        Assert.NotNull(bundle.MotionVideo);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.True(File.Exists(bundle.MotionVideo.Path));

        string imgAfterSha = await ComputeSha256Async(img);
        string movAfterSha = await ComputeSha256Async(mov);
        Assert.Equal(imgBeforeSha, imgAfterSha);
        Assert.Equal(movBeforeSha, movAfterSha);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task LivePhotoVideoExtractor_ExtractsAndCommitsReadableMotionVideoWithoutLeakingRollbackHandle()
    {
        string sample = ResolveSample("oppo.jpg");
        string beforeSha = await ComputeSha256Async(sample);

        using var inspected = await new SourceInspector().InspectWithPlanAsync(sample);
        Assert.NotNull(inspected.Facts.MotionVideo);

        string? extractedPath = await LivePhotoBox.Services.LivePhotoVideoExtractor.ExtractVideoAutoAsync(sample, 0);
        try
        {
            Assert.NotNull(extractedPath);
            Assert.True(File.Exists(extractedPath));
            Assert.Equal(inspected.Facts.MotionVideo!.ByteLength, new FileInfo(extractedPath!).Length);

            // Prove that CommitExtractionOutputs closed the Native rollback handle
            // so the caller can open the extracted preview video with exclusive access.
            using (var exclusiveStream = new FileStream(extractedPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(inspected.Facts.MotionVideo.ByteLength, exclusiveStream.Length);
            }
        }
        finally
        {
            if (extractedPath is not null && File.Exists(extractedPath))
            {
                File.Delete(extractedPath);
            }
        }

        Assert.Equal(beforeSha, await ComputeSha256Async(sample));
    }

    private static async Task<string> ComputeSha256Async(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash);
    }
}

// ==================== Merged from Media/ExtractorExactnessTests.cs ====================

public sealed class ExtractorExactnessTests
{
    private static async Task<string> ComputeSliceSha256Async(string filePath, long offset, long length)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(offset, SeekOrigin.Begin);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await fs.ReadAsync(buffer.AsMemory(0, toRead));
            if (read == 0) break;
            sha.AppendData(buffer, 0, read);
            remaining -= read;
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    [Fact]
    public async Task Extract_SyntheticSingleFile_ExtractsByteExactSlicesWithSentinels()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "synthetic_source.jpg");

        // Layout:
        // [0 .. 1023]: Header sentinel (0xAA) + valid JPEG SOI (0xFF 0xD8) + dummy JPEG bytes
        // [1024 .. 3071]: Valid MP4 ftyp box + dummy video bytes (2048 bytes)
        // [3072 .. 4095]: Tail sentinel (0xBB) (1024 bytes)
        byte[] sourceBytes = new byte[4096];

        // Primary image: 1024 bytes
        sourceBytes[0] = 0xFF;
        sourceBytes[1] = 0xD8;
        for (int i = 2; i < 1024; i++) sourceBytes[i] = 0xAA;

        // Video: 2048 bytes (with ftyp box)
        int vidOffset = 1024;
        int vidLen = 2048;
        sourceBytes[vidOffset + 0] = 0x00;
        sourceBytes[vidOffset + 1] = 0x00;
        sourceBytes[vidOffset + 2] = 0x00;
        sourceBytes[vidOffset + 3] = 0x10;
        sourceBytes[vidOffset + 4] = (byte)'f';
        sourceBytes[vidOffset + 5] = (byte)'t';
        sourceBytes[vidOffset + 6] = (byte)'y';
        sourceBytes[vidOffset + 7] = (byte)'p';
        sourceBytes[vidOffset + 8] = (byte)'m';
        sourceBytes[vidOffset + 9] = (byte)'p';
        sourceBytes[vidOffset + 10] = (byte)'4';
        sourceBytes[vidOffset + 11] = (byte)'2';
        for (int i = 16; i < vidLen; i++) sourceBytes[vidOffset + i] = (byte)(i % 251);

        // Tail sentinel: 1024 bytes
        for (int i = 3072; i < 4096; i++) sourceBytes[i] = 0xBB;

        await File.WriteAllBytesAsync(dummySource, sourceBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                ByteOffset = 0,
                ByteLength = 1024
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mp4,
                ByteOffset = vidOffset,
                ByteLength = vidLen,
                SourceIndex = 0
            },
            ProtocolTailOffset = 3072,
            ProtocolTailLength = 1024,
            PrimarySha256 = Convert.ToHexString(SHA256.HashData(sourceBytes))
        };

        using var workspace = new TestFixtureWorkspace();
        var bundle = await TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace);

        // 1. Verify primary image output
        Assert.NotNull(bundle.PrimaryImage);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.Equal(1024, bundle.PrimaryImage.ByteLength);
        string expectedImgSha = await ComputeSliceSha256Async(dummySource, 0, 1024);
        Assert.Equal(expectedImgSha, bundle.PrimaryImage.Sha256);
        byte[] extractedImg = await File.ReadAllBytesAsync(bundle.PrimaryImage.Path);
        Assert.Equal(1024, extractedImg.Length);
        Assert.Equal(0xFF, extractedImg[0]);
        Assert.Equal(0xD8, extractedImg[1]);
        Assert.Equal(0xAA, extractedImg[1023]);

        // 2. Verify motion video output
        Assert.NotNull(bundle.MotionVideo);
        Assert.True(File.Exists(bundle.MotionVideo.Path));
        Assert.Equal(vidLen, bundle.MotionVideo.ByteLength);
        string expectedVidSha = await ComputeSliceSha256Async(dummySource, vidOffset, vidLen);
        Assert.Equal(expectedVidSha, bundle.MotionVideo.Sha256);
        byte[] extractedVid = await File.ReadAllBytesAsync(bundle.MotionVideo.Path);
        Assert.Equal(vidLen, extractedVid.Length);
        Assert.Equal((byte)'f', extractedVid[4]);
        Assert.Equal((byte)'t', extractedVid[5]);
        Assert.Equal((byte)'y', extractedVid[6]);
        Assert.Equal((byte)'p', extractedVid[7]);

        // 3. Immutability of source
        byte[] postSourceBytes = await File.ReadAllBytesAsync(dummySource);
        Assert.Equal(sourceBytes, postSourceBytes);
    }

    [Fact]
    public async Task Extract_Synthetic3ItemFile_ExtractsImageGainMapAndVideoByteExact()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "synthetic_3item.jpg");

        int imgLen = 512;
        int gmOffset = 512;
        int gmLen = 256;
        int vidOffset = 768;
        int vidLen = 1024;
        int totalLen = 1792;

        byte[] sourceBytes = new byte[totalLen];

        sourceBytes[0] = 0xFF;
        sourceBytes[1] = 0xD8;
        for (int i = 2; i < imgLen; i++) sourceBytes[i] = 0x11;

        sourceBytes[gmOffset] = 0xFF;
        sourceBytes[gmOffset + 1] = 0xD8;
        for (int i = 2; i < gmLen; i++) sourceBytes[gmOffset + i] = 0x22;

        sourceBytes[vidOffset + 4] = (byte)'f';
        sourceBytes[vidOffset + 5] = (byte)'t';
        sourceBytes[vidOffset + 6] = (byte)'y';
        sourceBytes[vidOffset + 7] = (byte)'p';
        for (int i = 8; i < vidLen; i++) sourceBytes[vidOffset + i] = 0x33;

        await File.WriteAllBytesAsync(dummySource, sourceBytes);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.VivoLivePhoto,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                ByteOffset = 0,
                ByteLength = imgLen
            },
            GainMap = new GainMapFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                ByteOffset = gmOffset,
                ByteLength = gmLen
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mp4,
                ByteOffset = vidOffset,
                ByteLength = vidLen,
                SourceIndex = 0
            },
            PrimarySha256 = Convert.ToHexString(SHA256.HashData(sourceBytes))
        };

        using var workspace = new TestFixtureWorkspace();
        var bundle = await TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace);

        Assert.NotNull(bundle.PrimaryImage);
        Assert.NotNull(bundle.GainMap);
        Assert.NotNull(bundle.MotionVideo);

        string expectedImgSha = await ComputeSliceSha256Async(dummySource, 0, imgLen);
        string expectedGmSha = await ComputeSliceSha256Async(dummySource, gmOffset, gmLen);
        string expectedVidSha = await ComputeSliceSha256Async(dummySource, vidOffset, vidLen);

        Assert.Equal(expectedImgSha, bundle.PrimaryImage.Sha256);
        Assert.Equal(expectedGmSha, bundle.GainMap.Sha256);
        Assert.Equal(expectedVidSha, bundle.MotionVideo.Sha256);

        Assert.Equal(sourceBytes[..imgLen], await File.ReadAllBytesAsync(bundle.PrimaryImage.Path));
        Assert.Equal(sourceBytes[gmOffset..(gmOffset + gmLen)], await File.ReadAllBytesAsync(bundle.GainMap.Path));
        Assert.Equal(sourceBytes[vidOffset..(vidOffset + vidLen)], await File.ReadAllBytesAsync(bundle.MotionVideo.Path));
    }

    [Fact]
    public async Task Extract_LargeFileStreaming_PreservesByteExactnessAcross64KbBoundaries()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "large_source.jpg");

        int totalSize = 512 * 1024;
        byte[] data = new byte[totalSize];
        var rng = new Random(42);
        rng.NextBytes(data);
        data[0] = 0xFF;
        data[1] = 0xD8;

        long vidOffset = 73521; // Non-aligned offset
        long vidLen = 215432;  // Multiple 64KB blocks + partial block
        data[vidOffset + 4] = (byte)'f';
        data[vidOffset + 5] = (byte)'t';
        data[vidOffset + 6] = (byte)'y';
        data[vidOffset + 7] = (byte)'p';

        await File.WriteAllBytesAsync(dummySource, data);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                ByteOffset = 0,
                ByteLength = vidOffset
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mp4,
                ByteOffset = vidOffset,
                ByteLength = vidLen,
                SourceIndex = 0
            },
            PrimarySha256 = Convert.ToHexString(SHA256.HashData(data))
        };

        using var workspace = new TestFixtureWorkspace();
        var bundle = await TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace);

        Assert.NotNull(bundle.MotionVideo);
        Assert.Equal(vidLen, bundle.MotionVideo.ByteLength);

        string expectedVidSha = await ComputeSliceSha256Async(dummySource, vidOffset, vidLen);
        Assert.Equal(expectedVidSha, bundle.MotionVideo.Sha256);

        byte[] extractedVideoBytes = await File.ReadAllBytesAsync(bundle.MotionVideo.Path);
        Assert.Equal((int)vidLen, extractedVideoBytes.Length);
        byte[] expectedSlice = new byte[vidLen];
        Array.Copy(data, vidOffset, expectedSlice, 0, vidLen);
        Assert.Equal(expectedSlice, extractedVideoBytes);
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

// ==================== Merged from Media/ExtractorFailureTests.cs ====================

public sealed class ExtractorFailureTests
{
    private static async Task<string> ComputeFileSha256Async(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash);
    }

    [Fact]
    public async Task Extract_NegativeOffset_ThrowsInvalidFacts()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);
        string beforeSha = await ComputeFileSha256Async(dummySource);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = -1, ByteLength = 512 },
            PrimarySha256 = beforeSha
        };

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
        Assert.Equal(beforeSha, await ComputeFileSha256Async(dummySource));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public async Task Extract_NegativeLength_ThrowsInvalidFacts()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);
        string beforeSha = await ComputeFileSha256Async(dummySource);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = -500 },
            PrimarySha256 = beforeSha
        };

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
        Assert.Equal(beforeSha, await ComputeFileSha256Async(dummySource));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public async Task Extract_ZeroLengthForPresentItem_ThrowsInvalidFacts()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);
        string beforeSha = await ComputeFileSha256Async(dummySource);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 0 },
            PrimarySha256 = beforeSha
        };

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
        Assert.Equal(beforeSha, await ComputeFileSha256Async(dummySource));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public async Task Extract_RangeExceedsFileSize_ThrowsInvalidFacts()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);
        string beforeSha = await ComputeFileSha256Async(dummySource);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 500, ByteLength = 1000 },
            PrimarySha256 = beforeSha
        };

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
        Assert.Equal(beforeSha, await ComputeFileSha256Async(dummySource));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public async Task Extract_RangeArithmeticOverflow_ThrowsInvalidFacts()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);
        string beforeSha = await ComputeFileSha256Async(dummySource);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = long.MaxValue - 10, ByteLength = 100 },
            PrimarySha256 = beforeSha
        };

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
        Assert.Equal(beforeSha, await ComputeFileSha256Async(dummySource));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public async Task Extract_MissingSecondarySource_ThrowsInvalidFacts()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);
        string beforeSha = await ComputeFileSha256Async(dummySource);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.AppleLivePhoto,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Heic, ByteOffset = 0, ByteLength = 1024 },
            MotionVideo = new VideoFacts { IsPresent = true, Container = VideoContainer.Mov, ByteOffset = 0, ByteLength = 1024, SourceIndex = 1 },
            PrimarySha256 = beforeSha,
            SecondarySha256 = new string('b', 64)
        };

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, secondaryPath: null, workspace));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, ex.Category);
        Assert.Equal(beforeSha, await ComputeFileSha256Async(dummySource));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public async Task Extract_UnsupportedContainer_ThrowsUnsupportedLayout()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.bin");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Unknown, ByteOffset = 0, ByteLength = 512 },
            PrimarySha256 = new string('a', 64)
        };

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();

        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractAsync(facts, dummySource, null, workspace));

        Assert.Equal(ExtractionFailureCategory.UnsupportedLayout, ex.Category);
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public async Task Extract_PathAliasingWithSource_ThrowsInvalidAlias()
    {
        using var tempDir = new DisposableTempDirectory();
        string dummySource = Path.Combine(tempDir.Path, "source.jpg");
        await File.WriteAllBytesAsync(dummySource, new byte[1024]);
        string beforeSha = await ComputeFileSha256Async(dummySource);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts { IsPresent = true, Container = ImageContainer.Jpeg, ByteOffset = 0, ByteLength = 1024 },
            PrimarySha256 = beforeSha
        };

        // Directly call NativeMediaService with output path identical to primary source path
        var ex = await Assert.ThrowsAsync<ExtractionException>(() =>
            TestFactsExtractor.ExtractNativeAsync(
                dummySource,
                null,
                facts,
                outputImagePath: dummySource, // ALIAS!
                outputVideoPath: null,
                outputGainmapPath: null));

        Assert.Equal(ExtractionFailureCategory.InvalidAlias, ex.Category);
        Assert.Equal(beforeSha, await ComputeFileSha256Async(dummySource));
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

// ==================== Merged from Media/ExtractorRealSampleTests.cs ====================

public sealed class ExtractorRealSampleTests
{
    private static string ResolveSample(string fileName) => TestSampleResolver.ResolveSample(fileName);

    private static async Task<string> ComputeFileSha256Async(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexString(hash);
    }

    private static async Task<string> ComputeSliceSha256Async(string filePath, long offset, long length)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(offset, SeekOrigin.Begin);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await fs.ReadAsync(buffer.AsMemory(0, toRead));
            if (read == 0) break;
            sha.AppendData(buffer, 0, read);
            remaining -= read;
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    [Theory]
    [InlineData("oppo.jpg")]
    [InlineData("vivo.jpg")]
    [InlineData("一加-改了封面照片.jpg")]
    [InlineData("一加.jpg")]
    [InlineData("三星.heic")]
    [InlineData("三星.jpg")]
    [InlineData("华为-Mate80.jpg")]
    [InlineData("华为Mate80.heic")]
    [InlineData("小米.jpg")]
    [InlineData("红米老款-GV1.JPG")]
    [InlineData("荣耀.jpg")]
    [Trait("Category", "RealSamples")]
    public async Task Extract_SingleFileRealSamples_ByteExactAndClean(string fileName)
    {
        string samplePath = ResolveSample(fileName);
        string beforeSha = await ComputeFileSha256Async(samplePath);

        var inspector = new SourceInspector();
        using var inspected = await inspector.InspectWithPlanAsync(samplePath);
        var facts = inspected.Facts;

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();
        var bundle = await extractor.ExtractAsync(inspected.ExtractionPlan, samplePath, null, workspace);
        using var cleanupAuthority = bundle.CleanupPlan;

        // 1. Source Immutability
        string afterSha = await ComputeFileSha256Async(samplePath);
        Assert.Equal(beforeSha, afterSha);

        // 2. Primary Image Validation & Byte Exactness
        Assert.NotNull(bundle.PrimaryImage);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.Equal(facts.PrimaryImage.ByteLength, bundle.PrimaryImage.ByteLength);
        string oracleImgSha = await ComputeSliceSha256Async(samplePath, facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength);
        Assert.Equal(oracleImgSha, bundle.PrimaryImage.Sha256);

        byte[] imgHeader = new byte[12];
        using (var fs = File.OpenRead(bundle.PrimaryImage.Path))
        {
            fs.ReadExactly(imgHeader, 0, 12);
        }
        if (facts.PrimaryImage.Container == ImageContainer.Jpeg)
        {
            Assert.Equal(0xFF, imgHeader[0]);
            Assert.Equal(0xD8, imgHeader[1]);
        }
        else if (facts.PrimaryImage.Container == ImageContainer.Heic)
        {
            Assert.Equal((byte)'f', imgHeader[4]);
            Assert.Equal((byte)'t', imgHeader[5]);
            Assert.Equal((byte)'y', imgHeader[6]);
            Assert.Equal((byte)'p', imgHeader[7]);
        }

        await AssertImageDecodableAndDimensionsMatchAsync(bundle.PrimaryImage.Path, facts.PrimaryImage);

        // 3. Motion Video Validation & Byte Exactness
        int expectedArtifactCount = 1;
        if (facts.MotionVideo is { IsPresent: true } vidFacts)
        {
            expectedArtifactCount++;
            Assert.NotNull(bundle.MotionVideo);
            Assert.True(File.Exists(bundle.MotionVideo.Path));
            Assert.Equal(vidFacts.ByteLength, bundle.MotionVideo.ByteLength);
            string oracleVidSha = await ComputeSliceSha256Async(samplePath, vidFacts.ByteOffset, vidFacts.ByteLength);
            Assert.Equal(oracleVidSha, bundle.MotionVideo.Sha256);

            byte[] vidHeader = new byte[12];
            using (var fs = File.OpenRead(bundle.MotionVideo.Path))
            {
                fs.ReadExactly(vidHeader, 0, 12);
            }
            Assert.Equal((byte)'f', vidHeader[4]);
            Assert.Equal((byte)'t', vidHeader[5]);
            Assert.Equal((byte)'y', vidHeader[6]);
            Assert.Equal((byte)'p', vidHeader[7]);

            await AssertVideoProbedValidAsync(bundle.MotionVideo.Path, vidFacts);
        }

        // 4. GainMap Validation & Byte Exactness (e.g. vivo.jpg)
        if (facts.GainMap is { IsPresent: true } gmFacts)
        {
            AuxiliaryMediaDescriptor gainMapDescriptor = Assert.Single(
                bundle.AuxiliaryMedia,
                descriptor => descriptor.ArtifactRole == MediaArtifactKind.GainMap);
            if (gainMapDescriptor.MaterializedArtifact is { } gainMapArtifact)
            {
                expectedArtifactCount++;
                Assert.NotNull(bundle.GainMap);
                Assert.True(File.Exists(gainMapArtifact.Path));
                Assert.Equal(gmFacts.ByteLength, gainMapArtifact.ByteLength);
                string oracleGmSha = await ComputeSliceSha256Async(samplePath, gmFacts.ByteOffset, gmFacts.ByteLength);
                Assert.Equal(oracleGmSha, gainMapArtifact.Sha256);

                byte[] gmHeader = new byte[2];
                using (var fs = File.OpenRead(gainMapArtifact.Path))
                {
                    fs.ReadExactly(gmHeader, 0, 2);
                }
                if (gmFacts.Container == ImageContainer.Jpeg)
                {
                    Assert.Equal(0xFF, gmHeader[0]);
                    Assert.Equal(0xD8, gmHeader[1]);
                }

                await AssertImageDecodableAndDimensionsMatchAsync(gainMapArtifact.Path, new ImageFacts
                {
                    Container = gmFacts.Container,
                    ByteOffset = gmFacts.ByteOffset,
                    ByteLength = gmFacts.ByteLength,
                    IsPresent = true
                });
            }
            else
            {
                Assert.Null(bundle.GainMap);
                Assert.Null(gainMapDescriptor.MaterializedArtifact);
            }
        }

        foreach (AuxiliaryMediaDescriptor descriptor in bundle.AuxiliaryMedia)
        {
            if (descriptor.ArtifactRole != MediaArtifactKind.GainMap &&
                descriptor.MaterializedArtifact is not null)
            {
                expectedArtifactCount++;
            }
        }

        foreach (var carrier in bundle.PreservationCarriers)
        {
            if (carrier.MaterializedArtifact is not null)
            {
                expectedArtifactCount++;
            }
        }

        bool expectsCleanupSource = facts.Protocol == SourceProtocol.SamsungMotionPhotoJpeg &&
            facts.PreservationCarriers.Any(carrier =>
                carrier.Kind == PreservationCarrierKind.SamsungSef && carrier.SourceIndex == 0);
        Assert.Equal(expectsCleanupSource, bundle.CleanupSource is not null);
        if (bundle.CleanupSource is { } cleanupSource)
        {
            Assert.Equal(MediaArtifactKind.SourceContainer, cleanupSource.Kind);
            Assert.True(File.Exists(cleanupSource.Path));
            Assert.Equal(new FileInfo(samplePath).Length, cleanupSource.ByteLength);
            Assert.Equal(facts.PrimarySha256, cleanupSource.Sha256);
            Assert.Equal(facts.PrimarySha256, await ComputeFileSha256Async(cleanupSource.Path));
        }

        // 5. Workspace Cleanliness
        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(path, bundle.CleanupSource?.Path, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.Equal(expectedArtifactCount, workspaceFiles.Length);
        Assert.DoesNotContain(workspaceFiles, f => Path.GetFileName(f).Contains("tmp", StringComparison.OrdinalIgnoreCase));

        // 6. Optional Export for Real-Device Validation Artifacts
        ExportValidationArtifacts(bundle, fileName, isDual: false, secondaryFileName: null);
    }

    [Theory]
    [InlineData("vivo双文件.jpg", "vivo双文件.mp4")]
    [InlineData("苹果-双文件.JPG", "苹果-双文件.MOV")]
    [InlineData("苹果双文件.HEIC", "苹果双文件.MOV")]
    [Trait("Category", "RealSamples")]
    public async Task Extract_DualFileRealSamples_ByteExactAndClean(string primaryFileName, string secondaryFileName)
    {
        string primaryPath = ResolveSample(primaryFileName);
        string secondaryPath = ResolveSample(secondaryFileName);

        string primaryBeforeSha = await ComputeFileSha256Async(primaryPath);
        string secondaryBeforeSha = await ComputeFileSha256Async(secondaryPath);

        var inspector = new SourceInspector();
        using var inspected = await inspector.InspectWithPlanAsync(primaryPath, secondaryPath);
        var facts = inspected.Facts;

        using var workspace = new MediaWorkspace();
        var extractor = new SourceExtractor();
        var bundle = await extractor.ExtractAsync(inspected.ExtractionPlan, primaryPath, secondaryPath, workspace);
        using var cleanupAuthority = bundle.CleanupPlan;

        // 1. Source Immutability
        string primaryAfterSha = await ComputeFileSha256Async(primaryPath);
        string secondaryAfterSha = await ComputeFileSha256Async(secondaryPath);
        Assert.Equal(primaryBeforeSha, primaryAfterSha);
        Assert.Equal(secondaryBeforeSha, secondaryAfterSha);

        // 2. Primary Image Validation & Byte Exactness
        Assert.NotNull(bundle.PrimaryImage);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.Equal(facts.PrimaryImage.ByteLength, bundle.PrimaryImage.ByteLength);
        string oracleImgSha = await ComputeSliceSha256Async(primaryPath, facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength);
        Assert.Equal(oracleImgSha, bundle.PrimaryImage.Sha256);

        // 3. Motion Video Validation & Byte Exactness
        Assert.NotNull(bundle.MotionVideo);
        Assert.True(File.Exists(bundle.MotionVideo.Path));
        Assert.Equal(facts.MotionVideo!.ByteLength, bundle.MotionVideo.ByteLength);

        string videoSourcePath = facts.MotionVideo.SourceIndex == 1 ? secondaryPath : primaryPath;
        string oracleVidSha = await ComputeSliceSha256Async(videoSourcePath, facts.MotionVideo.ByteOffset, facts.MotionVideo.ByteLength);
        Assert.Equal(oracleVidSha, bundle.MotionVideo.Sha256);

        byte[] vidHeader = new byte[12];
        using (var fs = File.OpenRead(bundle.MotionVideo.Path))
        {
            fs.ReadExactly(vidHeader, 0, 12);
        }
        Assert.Equal((byte)'f', vidHeader[4]);
        Assert.Equal((byte)'t', vidHeader[5]);
        Assert.Equal((byte)'y', vidHeader[6]);
        Assert.Equal((byte)'p', vidHeader[7]);

        await AssertImageDecodableAndDimensionsMatchAsync(bundle.PrimaryImage.Path, facts.PrimaryImage);
        await AssertVideoProbedValidAsync(bundle.MotionVideo.Path, facts.MotionVideo!);

        Assert.Null(bundle.CleanupSource);

        // 4. Workspace Cleanliness
        var workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories);
        Assert.Equal(2, workspaceFiles.Length);
        Assert.DoesNotContain(workspaceFiles, f => Path.GetFileName(f).Contains("tmp", StringComparison.OrdinalIgnoreCase));

        // 5. Optional Export for Real-Device Validation Artifacts
        ExportValidationArtifacts(bundle, primaryFileName, isDual: true, secondaryFileName: secondaryFileName);
    }

    private static void ExportValidationArtifacts(ExtractedMediaBundle bundle, string primaryFileName, bool isDual, string? secondaryFileName)
    {
        string? exportDir = Environment.GetEnvironmentVariable("LPB_EXPORT_VALIDATION_DIR");
        if (string.IsNullOrEmpty(exportDir)) return;

        string sampleName = Path.GetFileNameWithoutExtension(primaryFileName);
        string extSuffix = Path.GetExtension(primaryFileName).TrimStart('.').ToLowerInvariant();
        string sampleDirName = $"{sampleName}_{extSuffix}";
        string targetSubdir = Path.Combine(exportDir, isDual ? "dual" : "single", sampleDirName);
        Directory.CreateDirectory(targetSubdir);

        string imgDest = Path.Combine(targetSubdir, $"{sampleName}_primary{Path.GetExtension(bundle.PrimaryImage.Path)}");
        File.Copy(bundle.PrimaryImage.Path, imgDest, overwrite: true);

        string? vidDest = null;
        if (bundle.MotionVideo != null)
        {
            vidDest = Path.Combine(targetSubdir, $"{sampleName}_video{Path.GetExtension(bundle.MotionVideo.Path)}");
            File.Copy(bundle.MotionVideo.Path, vidDest, overwrite: true);
        }

        string? gmDest = null;
        if (bundle.GainMap != null)
        {
            gmDest = Path.Combine(targetSubdir, $"{sampleName}_gainmap{Path.GetExtension(bundle.GainMap.Path)}");
            File.Copy(bundle.GainMap.Path, gmDest, overwrite: true);
        }

        var summary = new
        {
            Sample = primaryFileName,
            SecondarySample = secondaryFileName,
            IsDual = isDual,
            Protocol = bundle.SourceFacts.Protocol.ToString(),
            PrimaryImage = new
            {
                Container = bundle.SourceFacts.PrimaryImage.Container.ToString(),
                Offset = bundle.SourceFacts.PrimaryImage.ByteOffset,
                Length = bundle.PrimaryImage.ByteLength,
                Sha256 = bundle.PrimaryImage.Sha256,
                Width = bundle.SourceFacts.PrimaryImage.Width,
                Height = bundle.SourceFacts.PrimaryImage.Height,
                ExportFile = Path.GetFileName(imgDest)
            },
            MotionVideo = bundle.MotionVideo == null ? null : new
            {
                Container = bundle.SourceFacts.MotionVideo?.Container.ToString(),
                Offset = bundle.SourceFacts.MotionVideo?.ByteOffset,
                Length = bundle.MotionVideo.ByteLength,
                Sha256 = bundle.MotionVideo.Sha256,
                SourceIndex = bundle.SourceFacts.MotionVideo?.SourceIndex,
                Width = bundle.SourceFacts.MotionVideo?.Width,
                Height = bundle.SourceFacts.MotionVideo?.Height,
                DurationSeconds = bundle.SourceFacts.MotionVideo?.DurationSeconds,
                ExportFile = vidDest != null ? Path.GetFileName(vidDest) : null
            },
            GainMap = bundle.GainMap == null ? null : new
            {
                Container = bundle.SourceFacts.GainMap?.Container.ToString(),
                Offset = bundle.SourceFacts.GainMap?.ByteOffset,
                Length = bundle.GainMap.ByteLength,
                Sha256 = bundle.GainMap.Sha256,
                ExportFile = gmDest != null ? Path.GetFileName(gmDest) : null
            }
        };

        string json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(targetSubdir, "extraction_summary.json"), json);
    }

    private static async Task AssertImageDecodableAndDimensionsMatchAsync(string imagePath, ImageFacts facts)
    {
        Assert.True(File.Exists(imagePath));
        Assert.True(new FileInfo(imagePath).Length > 0);

        using var fileStream = File.OpenRead(imagePath);
        using var mem = new MemoryStream();
        await fileStream.CopyToAsync(mem);
        mem.Position = 0;
        using var randomStream = mem.AsRandomAccessStream();
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(randomStream);
        Assert.True(decoder.PixelWidth > 0);
        Assert.True(decoder.PixelHeight > 0);
        if (facts.Width > 0 && facts.Height > 0)
        {
            bool dimsMatch = (decoder.PixelWidth == facts.Width && decoder.PixelHeight == facts.Height) ||
                             (decoder.PixelWidth == facts.Height && decoder.PixelHeight == facts.Width);
            Assert.True(dimsMatch, $"Decoded dimensions {decoder.PixelWidth}x{decoder.PixelHeight} do not match facts {facts.Width}x{facts.Height}");
        }
    }

    private static async Task AssertVideoProbedValidAsync(string videoPath, VideoFacts expectedFacts)
    {
        Assert.True(File.Exists(videoPath));
        Assert.True(new FileInfo(videoPath).Length > 0);

        var probed = await NativeMediaService.ProbeVideoAsync(videoPath);
        Assert.True(probed.IsPresent);
        Assert.True(probed.Width > 0, $"Probed video width must be > 0, got {probed.Width}");
        Assert.True(probed.Height > 0, $"Probed video height must be > 0, got {probed.Height}");
        Assert.True(probed.DurationSeconds > 0, $"Probed video duration must be > 0, got {probed.DurationSeconds}");
        if (expectedFacts.Width > 0 && expectedFacts.Height > 0)
        {
            Assert.Equal(expectedFacts.Width, probed.Width);
            Assert.Equal(expectedFacts.Height, probed.Height);
        }
    }
}

// ==================== Merged from Media/ExtractorScaleTests.cs ====================

[Trait("Category", "Extended")]
public sealed partial class ExtractorScaleTests
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    private static async Task<string> ComputeSliceSha256Async(string filePath, long offset, long length)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        fs.Seek(offset, SeekOrigin.Begin);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await fs.ReadAsync(buffer.AsMemory(0, toRead));
            if (read == 0) break;
            sha.AppendData(buffer, 0, read);
            remaining -= read;
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    [Fact]
    public async Task Extract_SparseFileOver4Gb_CorrectlyExtracts64BitOffsetWithoutTruncation()
    {
        using var tempDir = new DisposableTempDirectory();
        string sparsePath = Path.Combine(tempDir.Path, "sparse_source.jpg");

        // Offset > 4GB (4,500,000,000 bytes > 4,294,967,296)
        long imgOffset = 4_500_000_000L;
        long imgLen = 1024;
        long vidOffset = 4_500_001_024L;
        long vidLen = 2048;
        long totalLogicalSize = 4_500_005_000L;

        byte[] imgData = new byte[imgLen];
        imgData[0] = 0xFF;
        imgData[1] = 0xD8;
        for (int i = 2; i < imgLen; i++) imgData[i] = 0x77;

        byte[] vidData = new byte[vidLen];
        vidData[4] = (byte)'f';
        vidData[5] = (byte)'t';
        vidData[6] = (byte)'y';
        vidData[7] = (byte)'p';
        for (int i = 8; i < vidLen; i++) vidData[i] = 0x88;

        using (var fs = new FileStream(sparsePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            // Mark file as sparse so NTFS doesn't actually allocate 4.5 GB of disk blocks
            if (!DeviceIoControl(fs.SafeFileHandle, FSCTL_SET_SPARSE, nint.Zero, 0, nint.Zero, 0, out _, nint.Zero))
            {
                throw Xunit.Sdk.SkipException.ForSkip("The current volume does not support NTFS sparse files.");
            }

            fs.SetLength(totalLogicalSize);

            fs.Seek(imgOffset, SeekOrigin.Begin);
            await fs.WriteAsync(imgData);

            fs.Seek(vidOffset, SeekOrigin.Begin);
            await fs.WriteAsync(vidData);

            await fs.FlushAsync();
        }

        using var workspace = new TestFixtureWorkspace();
        string sparseSha = await workspace.ComputeFileSha256Async(sparsePath);

        var facts = new SourceMediaFacts
        {
            Protocol = SourceProtocol.GoogleMicroVideoV1,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                ByteOffset = imgOffset,
                ByteLength = imgLen
            },
            MotionVideo = new VideoFacts
            {
                IsPresent = true,
                Container = VideoContainer.Mp4,
                ByteOffset = vidOffset,
                ByteLength = vidLen,
                SourceIndex = 0
            },
            PrimarySha256 = sparseSha
        };

        var extractor = new SourceExtractor();

        var bundle = await TestFactsExtractor.ExtractAsync(facts, sparsePath, null, workspace);

        // 1. Image assertions
        Assert.NotNull(bundle.PrimaryImage);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        Assert.Equal(imgLen, bundle.PrimaryImage.ByteLength);
        byte[] extractedImg = await File.ReadAllBytesAsync(bundle.PrimaryImage.Path);
        Assert.Equal(imgData, extractedImg);

        // 2. Video assertions
        Assert.NotNull(bundle.MotionVideo);
        Assert.True(File.Exists(bundle.MotionVideo.Path));
        Assert.Equal(vidLen, bundle.MotionVideo.ByteLength);
        byte[] extractedVid = await File.ReadAllBytesAsync(bundle.MotionVideo.Path);
        Assert.Equal(vidData, extractedVid);

        // 3. Exact SHA match
        string expectedImgSha = await ComputeSliceSha256Async(sparsePath, imgOffset, imgLen);
        Assert.Equal(expectedImgSha, bundle.PrimaryImage.Sha256);
        string expectedVidSha = await ComputeSliceSha256Async(sparsePath, vidOffset, vidLen);
        Assert.Equal(expectedVidSha, bundle.MotionVideo.Sha256);
    }

    private sealed class DisposableTempDirectory : IDisposable
    {
        public string Path { get; }

        public DisposableTempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lpb_scale_" + Guid.NewGuid().ToString("N"));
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

// ==================== Merged from Media/ExtractorW2RealSampleTests.cs ====================

public sealed class ExtractorW2RealSampleTests
{
    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task OppoOriginalAuxiliary_UsesGenericMaterializedChannelWithoutDuplication()
    {
        W2SampleSnapshot sample = await W2SampleEvidence.CacheAsync("一加-改了封面照片.jpg");
        string beforeCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string beforeDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);

        using var workspace = new W2EvidenceWorkspace("oppo-original");
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sample.CachePath);
        SourceMediaFacts facts = inspected.Facts;
        Assert.Equal(SourceProtocol.OppoLivePhoto, facts.Protocol);

        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            sample.CachePath,
            null,
            workspace);

        AuxiliaryMediaDescriptor original = Assert.Single(
            bundle.AuxiliaryMedia,
            descriptor => descriptor.Semantic == "Original");
        Assert.Equal(MediaArtifactKind.AuxiliaryItem, original.ArtifactRole);
        Assert.Equal(AuxiliaryRepresentation.Materialized, original.Representation);
        Assert.NotNull(original.MaterializedArtifact);
        Assert.Equal(MediaArtifactKind.AuxiliaryItem, original.MaterializedArtifact!.Kind);
        Assert.True(File.Exists(original.MaterializedArtifact.Path));
        Assert.Equal(original.SourceSha256, original.MaterializedArtifact.Sha256);
        Assert.Equal(3176955, original.SourceOffset);
        Assert.Equal(11355276 - 3176955, original.SourceLength);

        string independentlyHashedSlice = await W2IndependentMediaEvidence.ComputeSliceSha256Async(
            sample.CachePath,
            original.SourceOffset,
            original.SourceLength);
        Assert.Equal(independentlyHashedSlice, original.SourceSha256);
        AssertNoDuplicateSourceRelationships(facts, bundle.AuxiliaryMedia);

        string afterCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string afterDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);
        Assert.Equal(beforeCacheSha, afterCacheSha);
        Assert.Equal(beforeDesignSha, afterDesignSha);
        Assert.Equal(beforeCacheSha, facts.PrimarySha256, ignoreCase: true);

        await W2EvidenceWriter.WriteAsync(
            workspace,
            sample,
            facts,
            bundle,
            beforeCacheSha,
            afterCacheSha,
            new
            {
                channel = "generic-materialized-auxiliary",
                originalRangeSha256 = independentlyHashedSlice,
                outputDirectory = Directory.GetFiles(workspace.RootDirectory).Select(Path.GetFileName).OrderBy(x => x).ToArray()
            });
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task SamsungJpeg_PreservesNonMotionSefEntriesAndIndexTrailerAsCarriers()
    {
        W2SampleSnapshot sample = await W2SampleEvidence.CacheAsync("三星.jpg");
        string beforeCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string beforeDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);

        using var workspace = new W2EvidenceWorkspace("samsung-jpeg-carriers");
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sample.CachePath);
        SourceMediaFacts facts = inspected.Facts;
        Assert.Equal(SourceProtocol.SamsungMotionPhotoJpeg, facts.Protocol);

        byte[] sourceBytes = await File.ReadAllBytesAsync(sample.CachePath);
        Assert.True(
            W2IndependentMediaEvidence.TryParseSamsungSef(
                sourceBytes,
                facts.PrimaryImage.ByteOffset + facts.PrimaryImage.ByteLength,
                out SamsungSefEvidence independentSef));

        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            sample.CachePath,
            null,
            workspace);

        Assert.NotEmpty(bundle.PreservationCarriers);
        PreservationCarrier indexCarrier = Assert.Single(
            bundle.PreservationCarriers,
            carrier => carrier.StableIdentity == "samsung:sef:index-trailer");
        Assert.Equal(independentSef.SeffHeaderOffset, indexCarrier.SourceOffset);
        Assert.Equal(independentSef.IndexTrailerLength, indexCarrier.SourceLength);
        Assert.Equal(
            await W2IndependentMediaEvidence.ComputeSliceSha256Async(
                sample.CachePath,
                indexCarrier.SourceOffset,
                indexCarrier.SourceLength),
            indexCarrier.SourceSha256);

        foreach (SamsungSefEntryEvidence entry in independentSef.PreservedEntries)
        {
            string identity = $"samsung:sef:entry:{entry.Marker}:{entry.Name}";
            PreservationCarrier carrier = Assert.Single(
                bundle.PreservationCarriers,
                candidate => candidate.StableIdentity == identity);
            Assert.Equal(entry.PayloadOffset, carrier.SourceOffset);
            Assert.Equal(entry.PayloadLength, carrier.SourceLength);
            Assert.Equal(
                await W2IndependentMediaEvidence.ComputeSliceSha256Async(
                    sample.CachePath,
                    entry.PayloadOffset,
                    entry.PayloadLength),
                carrier.SourceSha256);
        }

        Assert.DoesNotContain(bundle.PreservationCarriers, carrier => carrier.Semantic == "GainMap");
        string afterCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string afterDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);
        Assert.Equal(beforeCacheSha, afterCacheSha);
        Assert.Equal(beforeDesignSha, afterDesignSha);

        await W2EvidenceWriter.WriteAsync(
            workspace,
            sample,
            facts,
            bundle,
            beforeCacheSha,
            afterCacheSha,
            independentSef);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task SamsungHeic_ExposesHdrGainMapRelationshipWithoutPseudoFile()
    {
        W2SampleSnapshot sample = await W2SampleEvidence.CacheAsync("三星.heic");
        string beforeCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string beforeDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);

        using var workspace = new W2EvidenceWorkspace("samsung-heic-embedded-aux");
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sample.CachePath);
        SourceMediaFacts facts = inspected.Facts;
        AuxiliaryMediaFacts samsungAuxiliary = Assert.Single(
            facts.AuxiliaryItems,
            item => item.Relationship == "urn:com:samsung:photo:2024:aux:hdrgainmap");
        Assert.Equal("GainMap", samsungAuxiliary.Semantic);
        Assert.Equal(AuxiliaryRepresentation.Embedded, samsungAuxiliary.Representation);
        Assert.Equal(AuxiliaryOwnership.Primary, samsungAuxiliary.Ownership);
        Assert.Equal("primary:0", samsungAuxiliary.OwnerIdentity);
        Assert.Equal("grid", samsungAuxiliary.ItemType);
        Assert.True(samsungAuxiliary.GraphComplete);
        Assert.Equal(4, samsungAuxiliary.Dependencies.Count);

        byte[] sourceBytes = await File.ReadAllBytesAsync(sample.CachePath);
        Assert.True(
            W2IndependentMediaEvidence.TryFindSamsungHdrGainMapAuxiliary(
                sourceBytes,
                out HeifAuxiliaryEvidence independentHeif));
        Assert.Equal("urn:com:samsung:photo:2024:aux:hdrgainmap", independentHeif.Relationship);
        Assert.True(independentHeif.HasAuxlReference);
        Assert.True(independentHeif.HasPrimaryItemBox);
        Assert.True(independentHeif.HasItemInfoBox);

        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            sample.CachePath,
            null,
            workspace);
        AuxiliaryMediaDescriptor descriptor = Assert.Single(
            bundle.AuxiliaryMedia,
            item => item.Relationship == "urn:com:samsung:photo:2024:aux:hdrgainmap");
        Assert.Equal(MediaArtifactKind.GainMap, descriptor.ArtifactRole);
        Assert.Equal(AuxiliaryOwnership.Primary, descriptor.Ownership);
        Assert.Equal("primary:0", descriptor.OwnerIdentity);
        Assert.Null(descriptor.MaterializedArtifact);
        Assert.Null(bundle.GainMap);
        Assert.DoesNotContain(
            Directory.EnumerateFiles(workspace.RootDirectory),
            path => Path.GetFileName(path).StartsWith("aux-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            await W2IndependentMediaEvidence.ComputeSliceSha256Async(
                sample.CachePath,
                descriptor.SourceOffset,
                descriptor.SourceLength),
            descriptor.SourceSha256);

        string afterCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string afterDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);
        Assert.Equal(beforeCacheSha, afterCacheSha);
        Assert.Equal(beforeDesignSha, afterDesignSha);

        await W2EvidenceWriter.WriteAsync(
            workspace,
            sample,
            facts,
            bundle,
            beforeCacheSha,
            afterCacheSha,
            independentHeif);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    [Trait("Category", "RealSamples")]
    public async Task VivoJpegGainMap_IsMaterializedByteExactOnce()
    {
        W2SampleSnapshot sample = await W2SampleEvidence.CacheAsync("vivo.jpg");
        string beforeCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string beforeDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);

        using var workspace = new W2EvidenceWorkspace("vivo-jpeg-gainmap");
        using InspectedSource inspected = await new SourceInspector().InspectWithPlanAsync(sample.CachePath);
        SourceMediaFacts facts = inspected.Facts;
        Assert.NotNull(facts.GainMap);

        ExtractedMediaBundle bundle = await new SourceExtractor().ExtractAsync(
            inspected.ExtractionPlan,
            sample.CachePath,
            null,
            workspace);
        AuxiliaryMediaDescriptor gainMap = Assert.Single(
            bundle.AuxiliaryMedia,
            descriptor => descriptor.ArtifactRole == MediaArtifactKind.GainMap);
        Assert.NotNull(gainMap.MaterializedArtifact);
        Assert.NotNull(bundle.GainMap);
        Assert.Equal(bundle.GainMap!.Path, gainMap.MaterializedArtifact!.Path);
        Assert.Equal(gainMap.SourceSha256, gainMap.MaterializedArtifact.Sha256);
        Assert.Equal(facts.GainMap!.ByteOffset, gainMap.SourceOffset);
        Assert.Equal(facts.GainMap.ByteLength, gainMap.SourceLength);
        Assert.Equal(
            await W2IndependentMediaEvidence.ComputeSliceSha256Async(
                sample.CachePath,
                gainMap.SourceOffset,
                gainMap.SourceLength),
            gainMap.SourceSha256);
        W2IndependentMediaEvidence.AssertJpegRange(
            await File.ReadAllBytesAsync(sample.CachePath),
            gainMap.SourceOffset,
            gainMap.SourceLength);
        Assert.Equal(
            1,
            Directory.EnumerateFiles(workspace.RootDirectory)
                .Count(path => Path.GetFileName(path).StartsWith("gainmap", StringComparison.OrdinalIgnoreCase)));
        Assert.Single(bundle.AuxiliaryMedia, item => item.Semantic == "GainMap");

        string afterCacheSha = await W2SampleEvidence.ComputeSha256Async(sample.CachePath);
        string afterDesignSha = await W2SampleEvidence.ComputeSha256Async(sample.OriginalPath);
        Assert.Equal(beforeCacheSha, afterCacheSha);
        Assert.Equal(beforeDesignSha, afterDesignSha);

        await W2EvidenceWriter.WriteAsync(
            workspace,
            sample,
            facts,
            bundle,
            beforeCacheSha,
            afterCacheSha,
            new
            {
                channel = "typed-jpeg-gainmap",
                sourceRangeSha256 = gainMap.SourceSha256
            });
    }

    private static void AssertNoDuplicateSourceRelationships(
        SourceMediaFacts facts,
        IReadOnlyList<AuxiliaryMediaDescriptor> descriptors)
    {
        var ranges = new HashSet<(int SourceIndex, long Offset, long Length)>();
        ranges.Add((0, facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength));
        if (facts.MotionVideo is { IsPresent: true } video)
        {
            Assert.True(ranges.Add((video.SourceIndex, video.ByteOffset, video.ByteLength)));
        }
        if (facts.GainMap is { IsPresent: true } gainMap)
        {
            Assert.True(ranges.Add((0, gainMap.ByteOffset, gainMap.ByteLength)));
        }
        foreach (AuxiliaryMediaDescriptor descriptor in descriptors)
        {
            bool isTypedGainMap = facts.GainMap is { IsPresent: true } typedGainMap &&
                descriptor.ArtifactRole == MediaArtifactKind.GainMap &&
                descriptor.SourceIndex == 0 &&
                descriptor.SourceOffset == typedGainMap.ByteOffset &&
                descriptor.SourceLength == typedGainMap.ByteLength;
            if (!isTypedGainMap)
            {
                Assert.True(ranges.Add((descriptor.SourceIndex, descriptor.SourceOffset, descriptor.SourceLength)));
            }
        }
    }
}
