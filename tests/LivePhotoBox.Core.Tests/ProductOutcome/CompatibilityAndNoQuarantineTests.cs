using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

/// <summary>
/// 兼容性与去隔离回归测试：
/// 验证“宽进严出”设计下，常见普通照片与视频都能被直接接纳并输出至用户指定目录，
/// 绝不会因为无害尾部填充、标准 72/300 DPI JFIF、Orientation=0、缺失 colr 盒等正常文件特征而被误判或丢进 Quarantine 目录。
/// </summary>
public sealed class CompatibilityAndNoQuarantineTests
{
    private static readonly Lazy<byte[]> s_sampleVideo = new(() =>
        File.ReadAllBytes(TestSampleResolver.ResolveSyntheticFixture("bframes-silent-cfr.mp4")));

    private static byte[] CreateStandardJpeg(int dpi = 72)
    {
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.CornflowerBlue, 128, 96);
        image.Density = new ImageMagick.Density(dpi, dpi, ImageMagick.DensityUnit.PixelsPerInch);
        var exif = new ImageMagick.ExifProfile();
        exif.SetValue(ImageMagick.ExifTag.Orientation, (ushort)1);
        image.SetProfile(exif);
        image.Orientation = ImageMagick.OrientationType.TopLeft;
        image.Format = ImageMagick.MagickFormat.Jpeg;
        return image.ToByteArray();
    }

    private static byte[] CreateMinimalExifApp1(ushort orientation)
    {
        // Little-endian TIFF header + 1 IFD0 entry (Tag 0x0112 Orientation, Type SHORT=3, Count=1, Value=orientation)
        byte[] payload = new byte[6 + 8 + 2 + 12 + 4];
        Encoding.ASCII.GetBytes("Exif\0\0").CopyTo(payload, 0);
        int t = 6;
        payload[t + 0] = (byte)'I'; payload[t + 1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(t + 2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(t + 4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(t + 8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(t + 10), 0x0112);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(t + 12), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(t + 14), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(t + 18), orientation);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(t + 22), 0);

        byte[] segment = new byte[4 + payload.Length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(payload.Length + 2));
        payload.CopyTo(segment, 4);
        return segment;
    }

    private static byte[] StripAllApp1AndInsert(byte[] jpeg, params byte[][] app1Segments)
    {
        using var output = new MemoryStream();
        Assert.True(jpeg.Length >= 4 && jpeg[0] == 0xFF && jpeg[1] == 0xD8);
        output.Write(jpeg, 0, 2);
        foreach (byte[] seg in app1Segments)
            output.Write(seg, 0, seg.Length);

        int pos = 2;
        while (pos + 2 <= jpeg.Length)
        {
            if (jpeg[pos] != 0xFF) break;
            byte marker = jpeg[pos + 1];
            if (marker == 0xDA || marker == 0xD9)
            {
                output.Write(jpeg, pos, jpeg.Length - pos);
                break;
            }
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                output.Write(jpeg, pos, 2);
                pos += 2;
                continue;
            }
            int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(pos + 2));
            int total = 2 + length;
            if (marker != 0xE1)
                output.Write(jpeg, pos, total);
            pos += total;
        }
        return output.ToArray();
    }

    [Fact]
    public async Task OrdinaryJpegWithHarmlessTrailingPadding_InspectsAsNonLiveAndMergesDirectlyWithoutQuarantine()
    {
        using var workspace = new TestFixtureWorkspace();
        byte[] cleanJpeg = CreateStandardJpeg(72);
        byte[] paddedJpeg = [.. cleanJpeg, .. new byte[24]]; // 常见相机/社交 App 产生的无害 0x00 尾部填充

        string imagePath = Path.Combine(workspace.RootDirectory, "padded.jpg");
        string videoPath = Path.Combine(workspace.RootDirectory, "clip.mp4");
        string outputDir = Path.Combine(workspace.RootDirectory, "out");
        File.WriteAllBytes(imagePath, paddedJpeg);
        File.WriteAllBytes(videoPath, s_sampleVideo.Value);

        byte[] imageHashBefore = SHA256.HashData(paddedJpeg);
        byte[] videoHashBefore = SHA256.HashData(s_sampleVideo.Value);

        var facts = await new SourceInspector().InspectAsync(imagePath);
        Assert.Equal(SourceProtocol.NonLive, facts.Protocol);
        Assert.Equal(cleanJpeg.Length, facts.PrimaryImage.ByteLength);

        ProductOperationOutcome outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            imagePath,
            videoPath,
            "padded",
            1,
            new LivePhotoMergeRunOptions
            {
                OutputDirectory = outputDir,
                OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
            },
            CancellationToken.None);

        Assert.Equal(ProductOperationStatus.Success, outcome.Status);
        Assert.True(outcome.IsSuccess, outcome.Details);
        Assert.Null(outcome.IsolationDirectory);
        Assert.False(Directory.Exists(Path.Combine(outputDir, "Quarantine")));
        string exportedPath = Assert.Single(outcome.CommittedOutputs).Path;
        Assert.Equal(Path.GetFullPath(outputDir), Path.GetFullPath(Path.GetDirectoryName(exportedPath)!), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(imageHashBefore, SHA256.HashData(File.ReadAllBytes(imagePath)));
        Assert.Equal(videoHashBefore, SHA256.HashData(File.ReadAllBytes(videoPath)));
    }

    [Theory]
    [InlineData(72)]
    [InlineData(96)]
    [InlineData(300)]
    public async Task StandardDpiJfifJpeg_ConvertsCleanlyToHeic(int dpi)
    {
        using var workspace = new TestFixtureWorkspace();
        string inputJpeg = Path.Combine(workspace.RootDirectory, $"photo_{dpi}dpi.jpg");
        string inputVideo = Path.Combine(workspace.RootDirectory, $"clip_{dpi}dpi.mp4");
        string outputDir = Path.Combine(workspace.RootDirectory, $"out_{dpi}dpi");
        File.WriteAllBytes(inputJpeg, CreateStandardJpeg(dpi));
        File.WriteAllBytes(inputVideo, s_sampleVideo.Value);

        // 通过完整的 Apple Live Photo (HEIC + MOV) 合成链路验证 72/96/300 DPI JFIF JPEG 可正常转换为 HEIC 且不被隔离。
        ProductOperationOutcome outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            inputJpeg,
            inputVideo,
            $"photo_{dpi}dpi",
            1,
            new LivePhotoMergeRunOptions
            {
                OutputDirectory = outputDir,
                OutputProfile = OutputProfile.Create(TargetProtocol.AppleLivePhoto, OutputMediaFormat.HeicMov)
            },
            CancellationToken.None);

        Assert.Equal(ProductOperationStatus.Success, outcome.Status);
        Assert.True(outcome.IsSuccess, outcome.Details);
        Assert.Null(outcome.IsolationDirectory);
        Assert.False(Directory.Exists(Path.Combine(outputDir, "Quarantine")));
        var heicOutput = Assert.Single(outcome.CommittedOutputs, x => x.Path.EndsWith(".heic", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(heicOutput.Path) && new FileInfo(heicOutput.Path).Length > 0);
    }

    [Fact]
    public async Task JpegWithOrientationZeroOrDuplicateApp1Exif_ObservedAsUprightAndMergesWithoutQuarantine()
    {
        using var workspace = new TestFixtureWorkspace();
        byte[] baseJpeg = CreateStandardJpeg(72);

        // Case A: EXIF Orientation = 0（部分相机与修图工具常见）
        byte[] zeroOrientJpeg = StripAllApp1AndInsert(baseJpeg, CreateMinimalExifApp1(0));
        string zeroPath = Path.Combine(workspace.RootDirectory, "orient_zero.jpg");
        File.WriteAllBytes(zeroPath, zeroOrientJpeg);

        // Case B: 重复 APP1 Exif 段（Photoshop / 手机相册二次编辑常见）
        byte[] dupApp1Jpeg = StripAllApp1AndInsert(baseJpeg, CreateMinimalExifApp1(1), CreateMinimalExifApp1(1));
        string dupPath = Path.Combine(workspace.RootDirectory, "dup_app1.jpg");
        File.WriteAllBytes(dupPath, dupApp1Jpeg);

        string videoPath = Path.Combine(workspace.RootDirectory, "clip.mp4");
        File.WriteAllBytes(videoPath, s_sampleVideo.Value);

        using var nativeContext = NativeContext.Create();
        foreach (string imagePath in new[] { zeroPath, dupPath })
        {
            var obs = new NativeImageOrientationObservationV1
            {
                StructSize = (uint)Marshal.SizeOf<NativeImageOrientationObservationV1>(),
                ApiVersion = 1
            };
            NativeResult res = NativeMethods.ObserveImageOrientationV1(nativeContext.Handle, imagePath, (int)ImageContainer.Jpeg, ref obs);
            Assert.Equal(NativeResult.Ok, res);
            Assert.Equal(NativeImageOrientationStatus.Verified, obs.Status);
            Assert.Equal(0, obs.ClockwiseRotationDegrees);

            string outDir = Path.Combine(workspace.RootDirectory, Path.GetFileNameWithoutExtension(imagePath) + "_out");
            ProductOperationOutcome outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
                imagePath,
                videoPath,
                Path.GetFileNameWithoutExtension(imagePath),
                1,
                new LivePhotoMergeRunOptions
                {
                    OutputDirectory = outDir,
                    OutputProfile = OutputProfile.Create(TargetProtocol.OppoLivePhoto, OutputMediaFormat.JpegMp4)
                },
                CancellationToken.None);

            Assert.Equal(ProductOperationStatus.Success, outcome.Status);
            Assert.True(outcome.IsSuccess, outcome.Details);
            Assert.Null(outcome.IsolationDirectory);
            Assert.False(Directory.Exists(Path.Combine(outDir, "Quarantine")));
        }
    }

    [Fact]
    public async Task StandardMp4WithoutColrBox_MergesDirectlyWithoutQuarantine()
    {
        using var workspace = new TestFixtureWorkspace();
        byte[] videoBytes = (byte[])s_sampleVideo.Value.Clone();
        // 将 MP4 内部任何 colr 盒替换为合法的 free 盒，模拟不带 colr 盒的普通网络/手机录屏 MP4。
        int colrIdx = videoBytes.AsSpan().IndexOf("colr"u8);
        while (colrIdx >= 4)
        {
            "free"u8.CopyTo(videoBytes.AsSpan(colrIdx, 4));
            int next = videoBytes.AsSpan(colrIdx + 4).IndexOf("colr"u8);
            colrIdx = next >= 0 ? colrIdx + 4 + next : -1;
        }
        Assert.Equal(-1, videoBytes.AsSpan().IndexOf("colr"u8));

        string imagePath = Path.Combine(workspace.RootDirectory, "still.jpg");
        string videoPath = Path.Combine(workspace.RootDirectory, "no_colr.mp4");
        string outputDir = Path.Combine(workspace.RootDirectory, "out");
        File.WriteAllBytes(imagePath, CreateStandardJpeg(72));
        File.WriteAllBytes(videoPath, videoBytes);

        ProductOperationOutcome outcome = await LivePhotoMergeRunnerService.ProcessSinglePairWithOutcomeAsync(
            imagePath,
            videoPath,
            "no_colr",
            1,
            new LivePhotoMergeRunOptions
            {
                OutputDirectory = outputDir,
                OutputProfile = OutputProfile.Create(TargetProtocol.GoogleMotionPhotoV2, OutputMediaFormat.JpegMp4)
            },
            CancellationToken.None);

        Assert.Equal(ProductOperationStatus.Success, outcome.Status);
        Assert.True(outcome.IsSuccess, outcome.Details);
        Assert.Null(outcome.IsolationDirectory);
        Assert.False(Directory.Exists(Path.Combine(outputDir, "Quarantine")));
        string exportedPath = Assert.Single(outcome.CommittedOutputs).Path;
        Assert.Equal(Path.GetFullPath(outputDir), Path.GetFullPath(Path.GetDirectoryName(exportedPath)!), StringComparer.OrdinalIgnoreCase);
    }
}
