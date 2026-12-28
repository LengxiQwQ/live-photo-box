using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class EditGifExportTests
{
    private static string WriteGradientBmp(string path, int width, int height, byte rBias, byte gBias, byte bBias)
    {
        int rowStride = ((width * 3) + 3) & ~3;
        int pixelDataSize = rowStride * height;
        int fileSize = 54 + pixelDataSize;
        byte[] data = new byte[fileSize];

        data[0] = (byte)'B';
        data[1] = (byte)'M';
        BitConverter.GetBytes(fileSize).CopyTo(data, 2);
        BitConverter.GetBytes(54).CopyTo(data, 10);
        BitConverter.GetBytes(40).CopyTo(data, 14);
        BitConverter.GetBytes(width).CopyTo(data, 18);
        BitConverter.GetBytes(height).CopyTo(data, 22);
        BitConverter.GetBytes((short)1).CopyTo(data, 26);
        BitConverter.GetBytes((short)24).CopyTo(data, 28);
        BitConverter.GetBytes(pixelDataSize).CopyTo(data, 34);

        for (int y = 0; y < height; y++)
        {
            int rowStart = 54 + y * rowStride;
            for (int x = 0; x < width; x++)
            {
                data[rowStart + x * 3 + 0] = (byte)((bBias + x * 2) & 0xFF);
                data[rowStart + x * 3 + 1] = (byte)((gBias + y * 2) & 0xFF);
                data[rowStart + x * 3 + 2] = (byte)((rBias + x + y) & 0xFF);
            }
        }

        File.WriteAllBytes(path, data);
        return path;
    }

    private static List<ushort> ParseGifGceDelaysCs(byte[] bytes)
    {
        var delays = new List<ushort>();
        for (int i = 0; i + 7 < bytes.Length; i++)
        {
            if (bytes[i] == 0x21 && bytes[i + 1] == 0xF9 && bytes[i + 2] == 0x04)
            {
                ushort cs = (ushort)(bytes[i + 4] | (bytes[i + 5] << 8));
                delays.Add(cs);
            }
        }
        return delays;
    }

    [Fact]
    public async Task TryEncodeGifAsync_ImageSequence_WritesValidGif89aWithCustomDelaysAndLoop()
    {
        using var ws = new TestFixtureWorkspace();
        string f1 = WriteGradientBmp(Path.Combine(ws.RootDirectory, "g1.bmp"), 120, 80, 20, 10, 200);
        string f2 = WriteGradientBmp(Path.Combine(ws.RootDirectory, "g2.bmp"), 80, 120, 200, 30, 40);
        string f3 = WriteGradientBmp(Path.Combine(ws.RootDirectory, "g3.bmp"), 120, 80, 30, 200, 60);

        string outGif = Path.Combine(ws.RootDirectory, "sequence.gif");
        var attempt = await NativeMediaService.TryEncodeGifAsync(
            outGif,
            new NativeMediaService.EncodeGifOptions(
                MaxDimension: 480,
                FitMode: 0,
                RotationDegrees: 0,
                FlipHorizontal: false,
                LoopCount: 0,
                Dither: true),
            [
                new NativeMediaService.GifFrameInput(f1, 200_000L), // 20 cs
                new NativeMediaService.GifFrameInput(f2, 500_000L), // 50 cs
                new NativeMediaService.GifFrameInput(f3, 100_000L)  // 10 cs
            ],
            CancellationToken.None);

        Assert.True(attempt.Succeeded, attempt.Diagnostic);
        Assert.True(File.Exists(outGif));

        byte[] bytes = await File.ReadAllBytesAsync(outGif);
        Assert.True(bytes.Length > 100);
        Assert.Equal("GIF89a", Encoding.ASCII.GetString(bytes, 0, 6));
        Assert.Equal(0x3B, bytes[^1]);
        Assert.Contains("NETSCAPE2.0", Encoding.ASCII.GetString(bytes));

        var delays = ParseGifGceDelaysCs(bytes);
        Assert.Equal([20, 50, 10], delays);

        // Also test play-once + 90-degree rotation (dimensions swap 120x80 -> 80x120)
        string outOnceGif = Path.Combine(ws.RootDirectory, "once_rot90.gif");
        var onceAttempt = await NativeMediaService.TryEncodeGifAsync(
            outOnceGif,
            new NativeMediaService.EncodeGifOptions(
                MaxDimension: 480,
                FitMode: 1,
                RotationDegrees: 90,
                FlipHorizontal: true,
                LoopCount: 1,
                Dither: false),
            [
                new NativeMediaService.GifFrameInput(f1, 150_000L),
                new NativeMediaService.GifFrameInput(f2, 150_000L)
            ],
            CancellationToken.None);

        Assert.True(onceAttempt.Succeeded, onceAttempt.Diagnostic);
        byte[] onceBytes = await File.ReadAllBytesAsync(outOnceGif);
        Assert.Equal("GIF89a", Encoding.ASCII.GetString(onceBytes, 0, 6));
        Assert.DoesNotContain("NETSCAPE2.0", Encoding.ASCII.GetString(onceBytes));
        ushort logicalW = BitConverter.ToUInt16(onceBytes, 6);
        ushort logicalH = BitConverter.ToUInt16(onceBytes, 8);
        Assert.Equal((ushort)80, logicalW);
        Assert.Equal((ushort)120, logicalH);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task TryEncodeGifAsync_RealLivePhotoExtractedFrames_ProducesValidGif89a()
    {
        using var ws = new TestFixtureWorkspace();
        string samplePath = TestSampleResolver.ResolveSample("oppo.jpg");
        var facts = await new LivePhotoBox.Media.Inspection.SourceInspector()
            .InspectAsync(samplePath, null, CancellationToken.None);
        Assert.True(facts.MotionVideo is { IsPresent: true, ByteLength: > 0 });

        string tempMp4 = Path.Combine(ws.RootDirectory, "motion.mp4");
        await using (var src = File.OpenRead(samplePath))
        await using (var dst = File.Create(tempMp4))
        {
            src.Position = facts.MotionVideo!.ByteOffset;
            byte[] buf = new byte[64 * 1024];
            long rem = facts.MotionVideo.ByteLength;
            while (rem > 0)
            {
                int n = await src.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, rem)));
                if (n <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n));
                rem -= n;
            }
        }

        var created = LivePhotoBox.Media.Workspace.MediaWorkspace.TryCreate(parentDirectory: ws.RootDirectory);
        Assert.Null(created.Failure);
        var editorWorkspace = created.Workspace!;
        string editorRoot = editorWorkspace.RootDirectory;
        var gifInputs = new List<NativeMediaService.GifFrameInput>();
        for (int i = 0; i < 4; i++)
        {
            string framePath = Path.Combine(editorRoot, $"f_{i}.jpg");
            var ex = await NativeMediaService.TryExtractVideoFrameAsync(
                tempMp4, framePath, ImageContainer.Jpeg, targetPtsUs: i * 100_000L, targetFrameIndex: -1,
                metadataSourceImagePath: null, maxDimension: 480, quality: 90, token: CancellationToken.None);
            Assert.True(ex.Succeeded, ex.Diagnostic);
            gifInputs.Add(new NativeMediaService.GifFrameInput(framePath, 83_333L));
        }

        var batch = await NativeMediaService.TryExtractVideoTimelineFramesAsync(
            tempMp4, editorRoot, 480, 4, 90);
        Assert.True(batch.Succeeded, batch.Diagnostic);
        Assert.Equal(await File.ReadAllBytesAsync(gifInputs[0].ImagePath), await File.ReadAllBytesAsync(batch.Frames[0].FilePath));
        string outGif = Path.Combine(editorRoot, "oppo_export.gif");
        var gifAttempt = await NativeMediaService.TryEncodeGifAsync(
            outGif,
            new NativeMediaService.EncodeGifOptions(MaxDimension: 480, LoopCount: 0, Dither: true),
            gifInputs,
            CancellationToken.None);

        Assert.True(gifAttempt.Succeeded, gifAttempt.Diagnostic);
        byte[] bytes = await File.ReadAllBytesAsync(outGif);
        Assert.Equal("GIF89a", Encoding.ASCII.GetString(bytes, 0, 6));
        Assert.Equal(0x3B, bytes[^1]);
        Assert.Equal(4, ParseGifGceDelaysCs(bytes).Count);
        editorWorkspace.Dispose();
        Assert.False(Directory.Exists(editorRoot));
    }
}
