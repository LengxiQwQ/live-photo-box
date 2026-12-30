using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using LivePhotoBox.Core.Tests.Support;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Image;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Video;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Media;
using LivePhotoBox.Protocols.Cleaning;
using LivePhotoBox.Services;
using Xunit.Abstractions;
using Xunit;

namespace LivePhotoBox.Core.Tests.Media;

// ==================== Merged from Media/ImageConverterTests.cs ====================

public sealed class ImageConverterTests
{
    private readonly ITestOutputHelper _output;

    public ImageConverterTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData("vivo.jpg", ImageContainer.Heic, false)]
    [InlineData("三星.heic", ImageContainer.Jpeg, false)]
    [InlineData("vivo.jpg", ImageContainer.Heic, true)]
    public async Task BoundHdrProductConversionDoesNotThrowExpectedEvents(string name, ImageContainer target, bool stale)
    {
        using var workspace = new MediaWorkspace();
        var bundle = await new NeutralMediaService().CreateNeutralBundleAsync(ResolveSample(name), null, workspace);
        var binding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        if (stale) binding = CloneBindingWithMutation(binding, "source-hash");
        var facts = await NativeMediaService.InspectMediaAsync(bundle.PrimaryImage.Path);
        var events = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        ImageConversionResult result;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            result = await new ImageConverter().TryConvertAsync(new ImageConversionRequest
            {
                SourceArtifact = bundle.PrimaryImage, TargetContainer = target, TargetDirectory = workspace.RootDirectory,
                PreservationPolicy = PreservationPolicy.Strict, TrustedSourceFacts = ImageConversionEligibility.ToConversionFacts(facts),
                TrustedHdrGainMapBinding = binding, TargetHdrGainMapSemantic = target == ImageContainer.Jpeg
                    ? ImageHdrGainMapTargetSemantic.JpegIsoGainMap : ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary
            });
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.Empty(events);
        Assert.Equal(!stale, result.Success);
        if (stale)
        {
            Assert.Null(result.OutputArtifact);
            Assert.Equal(ConversionFailureCategory.TrustedFactsMismatch, result.ExecutionRecord.Truth.FailureCategory);
        }
        else Assert.True(File.Exists(result.OutputArtifact!.Path));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ProductConversion_ExpectedInspectionFailureOrCancellation_ReturnsWithoutFirstChanceException(bool heic, bool cancelled)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, heic ? "bad.heic" : "bad.jpg");
        await File.WriteAllBytesAsync(source, new byte[32]);
        using var cancellation = new System.Threading.CancellationTokenSource();
        if (cancelled) cancellation.Cancel();
        var events = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> observer = (_, e) => events.Enqueue(e.Exception);
        ImageConversionResult result;
        AppDomain.CurrentDomain.FirstChanceException += observer;
        try
        {
            result = await new ImageConverter().TryConvertAsync(new ImageConversionRequest
            {
                SourceArtifact = new MediaArtifact { Path = source, Kind = MediaArtifactKind.PrimaryImage,
                    ImageContainer = heic ? ImageContainer.Heic : ImageContainer.Jpeg },
                TargetContainer = ImageContainer.Jpeg, TargetDirectory = workspace.RootDirectory
            }, cancellation.Token);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= observer; }
        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(cancelled ? ConversionFailureCategory.Cancelled : ConversionFailureCategory.SourceInspection,
            result.ExecutionRecord.Truth.FailureCategory);
        Assert.Empty(events);
        Assert.Equal(new[] { source }, Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Convert_PngSource_IsRejectedAsUnsupportedProductInput()
    {
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "source.png");
        File.WriteAllBytes(source,
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
            0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01
        ]);

        var result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = source,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/png",
                ImageContainer = ImageContainer.Unknown,
                ByteLength = new FileInfo(source).Length
            },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = outputWorkspace.RootDirectory
        });

        Assert.False(result.Success);
        Assert.Contains("JPEG and HEIC", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.ExecutionRecord.PixelReencoded);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_WhenCancelled_LeavesNoPublishedImageOutput()
    {
        string sample = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();
        using var cts = new System.Threading.CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ImageConverter().ConvertAsync(new ImageConversionRequest
            {
                SourceArtifact = new MediaArtifact
                {
                    Path = sample,
                    Kind = MediaArtifactKind.PrimaryImage,
                    MimeType = "image/jpeg",
                    ImageContainer = ImageContainer.Jpeg,
                    ByteLength = new FileInfo(sample).Length
                },
                TargetContainer = ImageContainer.Heic,
                TargetDirectory = workspace.RootDirectory
            }, cts.Token));

        Assert.Empty(Directory.GetFiles(workspace.RootDirectory, "img-conv-*"));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task AppleMakerNoteInjection_CreatesOrUpdatesHeifExifItem()
    {
        string sample = ResolveSample("oppo.jpg");
        string sourceHashBefore = await ComputeSha256Async(sample);
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string neutral = await CreateNeutralOrdinaryJpegPrimaryAsync(workspace, "ordinary-for-makernote.jpg");
        var result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = neutral,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = new FileInfo(neutral).Length
            },
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = outputWorkspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        byte[] heic = await File.ReadAllBytesAsync(result.OutputArtifact!.Path);
        const string contentId = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000";
        byte[] makerNote = NativeAppleMakerNoteWriter.BuildContentIdentifierMakerNote(contentId);

        Assert.True(
            NativeAppleMakerNoteWriter.TryInjectMakerNoteIntoHeic(
                heic, makerNote, out byte[]? rewritten, out string? error), error);
        Assert.NotNull(rewritten);
        Assert.True(
            NativeHeifBoxParser.TryLocateExifItem(
                rewritten!, out long exifOffset, out long exifLength, out string? parserError),
            parserError);
        Assert.True(exifOffset >= 0);
        Assert.True(exifLength > 0);
        Assert.Contains("Apple iOS", System.Text.Encoding.ASCII.GetString(rewritten!), StringComparison.Ordinal);
        Assert.Contains(contentId, System.Text.Encoding.ASCII.GetString(rewritten!), StringComparison.Ordinal);
        string rewrittenPath = Path.Combine(workspace.RootDirectory, "apple-makernote.heic");
        await File.WriteAllBytesAsync(rewrittenPath, rewritten!);
        await AssertReadableByExifToolAsync(rewrittenPath);
        Assert.Equal(sourceHashBefore, await ComputeSha256Async(sample));
    }

    [Fact]
    public async Task Convert_MissingHeicForJpegTarget_ReturnsClassifiedSourceInspectionFailure()
    {
        using var workspace = new MediaWorkspace();
        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = Path.Combine(workspace.RootDirectory, "missing.heic"),
                Kind = MediaArtifactKind.PrimaryImage,
                ImageContainer = ImageContainer.Heic
            },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = workspace.RootDirectory
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ConversionFailureStage.SourceInspection, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.SourceInspection, result.ExecutionRecord.Truth.FailureCategory);
    }

    private static string ResolveSample(string fileName) => TestSampleResolver.ResolveSample(fileName);

    private static async Task<string> CreateNeutralOrdinaryJpegPrimaryAsync(IMediaWorkspace workspace, string fileName)
    {
        // The Huawei JPEG primary is a compound MPF image. Ordinary codec
        // fixtures must instead use an actual source-to-Neutral singleton.
        string source = ResolveSample("oppo.jpg");
        string sourceHash = await ComputeSha256Async(source);
        NeutralMediaBundle bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, null, workspace);
        Assert.Null(bundle.GainMap);
        Assert.Empty(bundle.AuxiliaryMedia);
        SourceMediaFacts facts = await NativeMediaService.InspectMediaAsync(bundle.PrimaryImage.Path);
        Assert.Equal(ImageContainer.Jpeg, facts.PrimaryImage.Container);
        Assert.Null(facts.GainMap);
        Assert.DoesNotContain(facts.AuxiliaryItems, item => item.IsPresent);
        Assert.Equal(SourceProtocol.NonLive, facts.Protocol);
        Assert.Null(facts.MotionVideo);
        Assert.Equal(new FileInfo(bundle.PrimaryImage.Path).Length, facts.PrimaryImage.ByteLength);
        string neutralPath = Path.Combine(workspace.RootDirectory, fileName);
        await CopyRangeAsync(bundle.PrimaryImage.Path, neutralPath, 0, facts.PrimaryImage.ByteLength);
        Assert.Equal(sourceHash, await ComputeSha256Async(source));
        return neutralPath;
    }

    private static async Task<string> CreateNeutralOrdinaryHeicPrimaryAsync(IMediaWorkspace workspace, string fileName)
    {
        // Real 华为Mate80.heic carries a genuine ISO/IEC 21496-1 tmap HDR GainMap,
        // so ordinary non-GainMap HEIC codec tests build a clean neutral SDR HEIC
        // with preserved EXIF + Display P3 ICC (no XMP) and 16-multiple dimensions (4608x3456)
        // from cleaned vivo双文件.jpg so perfect lossless JPEG DCT transforms also apply.
        string source = ResolveSample("vivo双文件.jpg");
        string companion = ResolveSample("vivo双文件.mp4");
        NeutralMediaBundle bundle = await new NeutralMediaService().CreateNeutralBundleAsync(source, companion, workspace);
        Assert.Null(bundle.GainMap);
        string heicPath = Path.Combine(workspace.RootDirectory, fileName);
        await NativeMediaService.ConvertImageAsync(bundle.PrimaryImage.Path, heicPath, ImageContainer.Heic, quality: 92);
        SourceMediaFacts facts = await NativeMediaService.InspectMediaAsync(heicPath);
        Assert.Equal(ImageContainer.Heic, facts.PrimaryImage.Container);
        Assert.Null(facts.GainMap);
        Assert.DoesNotContain(facts.AuxiliaryItems, item => item.IsPresent);
        return heicPath;
    }

    private static async Task<string> CreateDimensionedOrdinaryJpegPrimaryAsync(IMediaWorkspace workspace, bool conflictWidth = false, bool conflictHeight = false)
    {
        string source = await CreateNeutralOrdinaryJpegPrimaryAsync(workspace, "ordinary-dimension-source.jpg");
        var (rasterWidth, rasterHeight) = await ReadDimensionsWithExifToolAsync(source);
        Assert.InRange(rasterWidth, 1U, 65535U); Assert.InRange(rasterHeight, 1U, 65535U);
        byte[] bytes = await File.ReadAllBytesAsync(source);
        string sourceHash = await ComputeSha256Async(source);
        int position = 2, patched = 0;
        while (position < bytes.Length)
        {
            Assert.Equal(0xff, bytes[position++]);
            int marker = bytes[position++];
            if (marker == 0xda) break;
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(position));
            Assert.InRange(length, 2, bytes.Length - position);
            int payload = position + 2, end = position + length;
            if (marker == 0xe1 && bytes.AsSpan(payload, Math.Min(6, end - payload)).SequenceEqual("Exif\0\0"u8))
            {
                int tiff = payload + 6;
                bool little = bytes[tiff] == (byte)'I';
                ushort U16(int at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at));
                uint U32(int at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
                int root = checked(tiff + (int)U32(tiff + 4)), exif = 0;
                for (int i = 0; i < U16(root); i++)
                {
                    int at = root + 2 + i * 12;
                    Assert.InRange(at, tiff, end - 12);
                    if (U16(at) == 0x8769) { Assert.Equal(4, U16(at + 2)); Assert.Equal(1U, U32(at + 4)); exif = checked(tiff + (int)U32(at + 8)); }
                }
                Assert.InRange(exif, tiff, end - 2);
                for (int i = 0; i < U16(exif); i++)
                {
                    int at = exif + 2 + i * 12;
                    Assert.InRange(at, tiff, end - 12);
                    ushort tag = U16(at);
                    if (tag is not (0xa002 or 0xa003)) continue;
                    Assert.Equal(4, U16(at + 2)); Assert.Equal(1U, U32(at + 4));
                    uint value = tag == 0xa002 ? rasterWidth + (conflictWidth ? 1U : 0U) : rasterHeight + (conflictHeight ? 1U : 0U);
                    if (little) BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 8), value);
                    else BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at + 8), value);
                    patched++;
                }
            }
            position = end;
        }
        Assert.Equal(2, patched);
        string result = Path.Combine(workspace.RootDirectory, "derived-ordinary-explicit-dimensions.jpg");
        Assert.False(File.Exists(result)); await File.WriteAllBytesAsync(result, bytes);
        Assert.Equal(sourceHash, await ComputeSha256Async(source));
        Assert.Equal((rasterWidth + (conflictWidth ? 1U : 0U)).ToString(), await ReadExifToolTextTagAsync(result, "-ExifImageWidth"));
        Assert.Equal((rasterHeight + (conflictHeight ? 1U : 0U)).ToString(), await ReadExifToolTextTagAsync(result, "-ExifImageHeight"));
        return result;
    }

    [Theory]
    [Trait("Category", "RealSamplesAndDerived")]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NativeDctTransform_ConflictingActiveExifDimensionsFailBeforePublication(bool width, bool height)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = await CreateDimensionedOrdinaryJpegPrimaryAsync(workspace, width, height);
        string before = await ComputeSha256Async(source), output = Path.Combine(workspace.RootDirectory, "refused-dct.jpg");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeMediaService.TransformJpegLosslesslyAsync(source, output, transform: 0));
        Assert.Contains("EXIF dimensions", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output));
        Assert.Equal(before, await ComputeSha256Async(source));
    }

    [Theory]
    [Trait("Category", "RealSamplesAndDerived")]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    public async Task NativeDctTransform_DeclaredDimensionsMatchRasterAndEveryOtherExifByteIsExact(int transform, bool swaps)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = await CreateDimensionedOrdinaryJpegPrimaryAsync(workspace);
        string before = await ComputeSha256Async(source), output = Path.Combine(workspace.RootDirectory, "mapped-dct.jpg");
        var (width, height) = await ReadDimensionsWithExifToolAsync(source);
        uint targetWidth = swaps ? height : width, targetHeight = swaps ? width : height;
        byte[] expected = await ReadExifToolBinaryTagAsync(source, "-EXIF");
        bool little = expected[0] == (byte)'I';
        ushort U16(int at) => little ? BinaryPrimitives.ReadUInt16LittleEndian(expected.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(expected.AsSpan(at));
        uint U32(int at) => little ? BinaryPrimitives.ReadUInt32LittleEndian(expected.AsSpan(at)) : BinaryPrimitives.ReadUInt32BigEndian(expected.AsSpan(at));
        int root = checked((int)U32(4)), exif = 0, mapped = 0;
        void Map(int offset, bool primary)
        {
            for (int i = 0; i < U16(offset); i++)
            {
                int at = offset + 2 + i * 12; ushort tag = U16(at);
                if (primary && tag == 0x8769) exif = checked((int)U32(at + 8));
                bool horizontal = tag == (primary ? 0x100 : 0xa002), vertical = tag == (primary ? 0x101 : 0xa003);
                if (!horizontal && !vertical) continue;
                Assert.Equal(1U, U32(at + 4)); ushort type = U16(at + 2); Assert.True(type is 3 or 4);
                Assert.Equal(horizontal ? width : height, type == 3 ? U16(at + 8) : U32(at + 8));
                uint value = horizontal ? targetWidth : targetHeight;
                if (type == 3) { if (little) BinaryPrimitives.WriteUInt16LittleEndian(expected.AsSpan(at + 8), checked((ushort)value)); else BinaryPrimitives.WriteUInt16BigEndian(expected.AsSpan(at + 8), checked((ushort)value)); }
                else { if (little) BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(at + 8), value); else BinaryPrimitives.WriteUInt32BigEndian(expected.AsSpan(at + 8), value); }
                mapped++;
            }
        }
        Map(root, true); Assert.True(exif > 0); Map(exif, false); Assert.Equal(4, mapped);
        await NativeMediaService.TransformJpegLosslesslyAsync(source, output, transform);
        Assert.Equal((targetWidth, targetHeight), await ReadDimensionsWithExifToolAsync(output));
        Assert.Equal(targetWidth.ToString(), await ReadExifToolTextTagAsync(output, "-ExifImageWidth"));
        Assert.Equal(targetHeight.ToString(), await ReadExifToolTextTagAsync(output, "-ExifImageHeight"));
        Assert.Equal(expected, await ReadExifToolBinaryTagAsync(output, "-EXIF"));
        Assert.Equal(await ReadExifToolBinaryTagAsync(source, "-icc_profile"), await ReadExifToolBinaryTagAsync(output, "-icc_profile"));
        Assert.Equal(await ReadExifToolBinaryTagAsync(source, "-XMP"), await ReadExifToolBinaryTagAsync(output, "-XMP"));
        Assert.Equal(before, await ComputeSha256Async(source));
        if (Environment.GetEnvironmentVariable("LIVEPHOTOBOX_P9_DCT_GEOMETRY_SNAPSHOTS") is { Length: > 0 } snapshots)
        {
            string folder = Path.Combine(snapshots, "operation-" + transform); Assert.False(Directory.Exists(folder)); Directory.CreateDirectory(folder);
            File.Copy(source, Path.Combine(folder, "source.jpg")); File.Copy(output, Path.Combine(folder, "output.jpg"));
            var native = Assert.Single(Process.GetCurrentProcess().Modules.Cast<ProcessModule>(), m => m.ModuleName == "LivePhotoBox.Native.dll");
            await File.WriteAllTextAsync(Path.Combine(folder, "identity.json"), JsonSerializer.Serialize(new { transform, swaps, sourceSha256 = before,
                outputSha256 = await ComputeSha256Async(output), nativeSha256 = await ComputeSha256Async(native.FileName) }));
        }
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public void FormalHeicRealSampleInventory_IsExplicitAndComplete()
    {
        // The cache can contain auxiliary generated files for other tests.
        // Formal evidence is the explicit device allow-list, not every HEIC
        // co-located in that cache; in particular it never includes the
        // synthetic malformed-XMP fixture.
        string[] actual = RealSampleCorpusManifest.R5HeicExpectations
            .Select(expectation => expectation.Filename)
            .Select(ResolveSample)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            RealSampleCorpusManifest.R5HeicExpectations
                .Select(expectation => expectation.Filename)
                .OrderBy(name => name, StringComparer.Ordinal),
            actual);
    }

    private static async Task CopyRangeAsync(string sourcePath, string destinationPath, long offset, long length)
    {
        Assert.True(offset >= 0 && length > 0);
        await using FileStream source = File.OpenRead(sourcePath);
        await using FileStream destination = File.Create(destinationPath);
        source.Position = offset;
        byte[] buffer = new byte[64 * 1024];
        long remaining = length;
        while (remaining > 0)
        {
            int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
            Assert.True(read > 0, "The inspector-confirmed JPEG range ended early.");
            await destination.WriteAsync(buffer.AsMemory(0, read));
            remaining -= read;
        }
    }

    // ExifTool is verification-only. It is never invoked by the production
    // encoder; this test ensures an independent reader accepts its JPEG output.
    private static async Task AssertReadableByExifToolAsync(string imagePath)
    {
        (uint width, uint height) = await ReadDimensionsWithExifToolAsync(imagePath);
        Assert.True(width > 0 && height > 0);
    }

    private static async Task<(uint Width, uint Height)> ReadDimensionsWithExifToolAsync(string imagePath)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        string? exiftool = path?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => Path.Combine(directory, "exiftool.exe"))
            .FirstOrDefault(File.Exists);
        Assert.False(string.IsNullOrWhiteSpace(exiftool), "exiftool.exe is required for this independent JPEG validation.");

        var startInfo = new ProcessStartInfo(exiftool!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-s3");
        startInfo.ArgumentList.Add("-ImageWidth");
        startInfo.ArgumentList.Add("-ImageHeight");
        startInfo.ArgumentList.Add(imagePath);
        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start exiftool.");
        string output = await process.StandardOutput.ReadToEndAsync();
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"ExifTool rejected Native JPEG output: {error}");
        string[] dimensions = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, dimensions.Length);
        Assert.True(uint.TryParse(dimensions[0], out uint width), "ExifTool did not emit a numeric image width.");
        Assert.True(uint.TryParse(dimensions[1], out uint height), "ExifTool did not emit a numeric image height.");
        return (width, height);
    }

    private static async Task<string> ReadExifToolTextTagAsync(string imagePath, string tag)
    {
        using Process process = StartExifTool("-s3", tag, imagePath);
        string output = await process.StandardOutput.ReadToEndAsync();
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"ExifTool could not read {tag}: {error}");
        return output.Trim();
    }

    private static async Task<byte[]> ReadExifToolBinaryTagAsync(string imagePath, string tag)
    {
        using Process process = StartExifTool("-b", tag, imagePath);
        using var output = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(output);
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"ExifTool could not read {tag}: {error}");
        return output.ToArray();
    }

    private static async Task AssertExifToolOutcomesMatchAsync(
        string sourcePath,
        string outputPath,
        ConversionExecutionTruth truth,
        bool mapOrdinaryJpegPrimaryMime = false)
    {
        await AssertReadableByExifToolAsync(outputPath);

        ImageContainer sourceContainer = Path.GetExtension(sourcePath).Equals(".heic", StringComparison.OrdinalIgnoreCase)
            ? ImageContainer.Heic
            : ImageContainer.Jpeg;
        PreservationObservation sourceObservation = await NativeMediaService.CapturePreservationObservationAsync(
            sourcePath, SourceProtocol.Unknown, sourceContainer);
        PreservationObservation outputObservation = await NativeMediaService.CapturePreservationObservationAsync(
            outputPath,
            SourceProtocol.Unknown,
            Path.GetExtension(outputPath).Equals(".heic", StringComparison.OrdinalIgnoreCase)
                ? ImageContainer.Heic
                : ImageContainer.Jpeg);

        string[] sourceMetadata = await ReadExifToolMetadataTagsAsync(sourcePath);
        string[] outputMetadata = await ReadExifToolMetadataTagsAsync(outputPath);
        if (mapOrdinaryJpegPrimaryMime)
        {
            // Contract28 permits only the actual Primary MIME mapping here.
            // Preserve every other independently decoded tag and whole packet.
            Assert.Equal(ImageContainer.Jpeg, sourceContainer);
            Assert.Equal(".heic", Path.GetExtension(outputPath));
            const string beforeMime = "XMP-GContainer:DirectoryItemMime=\"image/jpeg\"";
            const string afterMime = "XMP-GContainer:DirectoryItemMime=\"image/heic\"";
            Assert.Single(sourceMetadata, tag => tag == beforeMime);
            Assert.Single(outputMetadata, tag => tag == afterMime);
            sourceMetadata = sourceMetadata.Select(tag => tag == beforeMime ? afterMime : tag)
                .OrderBy(tag => tag, StringComparer.Ordinal).ToArray();
            Assert.Equal(await ReadExifToolBinaryTagAsync(sourcePath, "-EXIF"),
                await ReadExifToolBinaryTagAsync(outputPath, "-EXIF"));
            byte[] sourceXml = await ReadExifToolBinaryTagAsync(sourcePath, "-XMP");
            string xml = Encoding.UTF8.GetString(sourceXml);
            Assert.Equal(1, xml.Split("image/jpeg", StringSplitOptions.None).Length - 1);
            byte[] expectedXml = Encoding.UTF8.GetBytes(xml.Replace("image/jpeg", "image/heic", StringComparison.Ordinal));
            Assert.Equal(expectedXml, await ReadExifToolBinaryTagAsync(outputPath, "-XMP"));
        }
        ConversionComponentOutcome metadataOutcome = sourceMetadata.Length == 0
            ? ConversionComponentOutcome.NotApplicable
            : sourceMetadata.SequenceEqual(outputMetadata, StringComparer.Ordinal)
                ? ConversionComponentOutcome.Preserved
                : outputMetadata.Length > 0
                    ? ConversionComponentOutcome.Degraded
                    : ConversionComponentOutcome.Lost;
        Assert.True(metadataOutcome == truth.Metadata,
            $"Independent EXIF/XMP outcome was {metadataOutcome}, converter reported {truth.Metadata}; " +
            $"Native source HasExif={sourceObservation.HasExif}, parseError={sourceObservation.ExifParseError}, " +
            $"DateTimeOriginal='{sourceObservation.DateTimeOriginal}', output HasExif={outputObservation.HasExif}, " +
            $"parseError={outputObservation.ExifParseError}, DateTimeOriginal='{outputObservation.DateTimeOriginal}'.");

        string sourceOrientation = await ReadExifToolTextTagAsync(sourcePath, "-Orientation");
        string outputOrientation = await ReadExifToolTextTagAsync(outputPath, "-Orientation");
        ConversionComponentOutcome orientationOutcome = string.IsNullOrEmpty(sourceOrientation)
            ? string.IsNullOrEmpty(outputOrientation)
                ? ConversionComponentOutcome.NotApplicable
                : ConversionComponentOutcome.Lost
            : string.Equals(sourceOrientation, outputOrientation, StringComparison.Ordinal)
                ? ConversionComponentOutcome.Preserved
                : ConversionComponentOutcome.Lost;
        Assert.True(orientationOutcome == truth.Orientation,
            $"Independent orientation outcome was {orientationOutcome} ({sourceOrientation} -> {outputOrientation}), " +
            $"converter reported {truth.Orientation}; Native values {sourceObservation.Orientation} -> {outputObservation.Orientation}.");

        byte[] sourceIcc = await ReadExifToolBinaryTagAsync(sourcePath, "-icc_profile");
        byte[] outputIcc = await ReadExifToolBinaryTagAsync(outputPath, "-icc_profile");
        ConversionComponentOutcome iccOutcome = sourceIcc.Length == 0
            ? ConversionComponentOutcome.NotApplicable
            : SHA256.HashData(sourceIcc).AsSpan().SequenceEqual(SHA256.HashData(outputIcc))
                ? ConversionComponentOutcome.Preserved
                : ConversionComponentOutcome.Lost;
        Assert.True(iccOutcome == truth.ColorIcc,
            $"Independent ICC outcome was {iccOutcome} ({sourceIcc.Length} -> {outputIcc.Length} bytes), " +
            $"converter reported {truth.ColorIcc}; Native flags 0x{sourceObservation.Flags:X8} -> 0x{outputObservation.Flags:X8}, " +
            $"hashes {sourceObservation.IccSha256} -> {outputObservation.IccSha256}.");
    }

    private static async Task<string[]> ReadExifToolMetadataTagsAsync(string imagePath)
    {
        using Process process = StartExifTool(
            "-json", "-G1", "-EXIF:all", "-XMP:all", "-IPTC:all", "-MakerNotes:all", imagePath);
        string output = await process.StandardOutput.ReadToEndAsync();
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"ExifTool could not independently read EXIF/XMP metadata: {error}");

        using JsonDocument document = JsonDocument.Parse(output);
        JsonElement tags = document.RootElement[0];
        return tags.EnumerateObject()
            .Where(property => !string.Equals(property.Name, "SourceFile", StringComparison.Ordinal))
            .Select(property => $"{property.Name}={property.Value.GetRawText()}")
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    private static Process StartExifTool(params string[] arguments)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        string? exiftool = path?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => Path.Combine(directory, "exiftool.exe"))
            .FirstOrDefault(File.Exists);
        Assert.False(string.IsNullOrWhiteSpace(exiftool), "exiftool.exe is required for independent R2 metadata validation.");

        var startInfo = new ProcessStartInfo(exiftool!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start exiftool.");
    }

    // Generated once with an independent libjpeg fixture tool, then embedded so
    // the test has no machine-local codec/tool dependency. The production path
    // below is Native libjpeg-turbo decode -> project-owned libheif HEIC encode.
    [Theory]
    [InlineData("grayscale", "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/wAALCAAIAAgBAREA/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/9oACAEBAAA/AOf/AOSX/wDFpvhN/wAjr/x6694ms/8AmCdntbZx/wAvfUPIP+PflV/f5Nv/AP/Z")]
    [InlineData("progressive", "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBT/wgARCAAIAAgDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAT/xAAVAQEBAAAAAAAAAAAAAAAAAAADBf/aAAwDAQACEAMQAAABvDyf/8QAFRABAQAAAAAAAAAAAAAAAAAAADT/2gAIAQEAAQUClf/EAB4RAAIBAwUAAAAAAAAAAAAAAAECBQMRMQBBQlHB/9oACAEDAQE/AZCRqxzhKQzfdxgkcGXrwWFhr//EABwRAAEDBQAAAAAAAAAAAAAAAAECA0EAERNRcf/aAAgBAgEBPwFhkPoyK3aI6DX/xAAgEAAABQMFAAAAAAAAAAAAAAABAgMRIRIiYRMjMUJD/9oACAEBAAY/AtBCxQsmOPlkeLowzdadr//EABcQAAMBAAAAAAAAAAAAAAAAAABRcfD/2gAIAQEAAT8hwaKFhH//2gAMAwEAAgADAAAAEPf/xAAZEQEAAgMAAAAAAAAAAAAAAAABESExQVH/2gAIAQMBAT8QnUFnKtDaGRjQh//EABgRAQEBAQEAAAAAAAAAAAAAAAERIQAx/9oACAECAQE/EKckQAQEQCD1u1da73//xAAZEAEAAgMAAAAAAAAAAAAAAAABACFBUbH/2gAIAQEAAT8Q6MOqhZqDBLGf/9k=")]
    public async Task Convert_GrayAndProgressiveJpegs_DecodeThroughNativeBackend(string name, string fixture)
    {
        using var workspace = new TestFixtureWorkspace();
        string input = Path.Combine(workspace.RootDirectory, $"{name}.jpg");
        string output = Path.Combine(workspace.RootDirectory, $"{name}.heic");
        await File.WriteAllBytesAsync(input, Convert.FromBase64String(fixture));

        bool reencoded = await NativeMediaService.ConvertImageAsync(input, output, ImageContainer.Heic, quality: 90);

        Assert.True(reencoded);
        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 0);
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果-双文件.JPG")]
    [InlineData("红米老款-GV1.JPG")]
    [InlineData("oppo.jpg")]
    [InlineData("vivo.jpg")]
    [InlineData("三星.jpg")]
    [InlineData("华为-Mate80.jpg")]
    [InlineData("荣耀.jpg")]
    [InlineData("小米.jpg")]
    [InlineData("一加.jpg")]
    public async Task Convert_RepresentativeVendorJpegs_DecodesThroughNativeBackend(string sampleName)
    {
        string source = ResolveSample(sampleName);
        string sourceHash = await ComputeSha256Async(source);
        using var workspace = new TestFixtureWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "native-decode.heic");

        // Exercise the codec staging primitive for every vendor, including
        // genuine HDR sources. Ordinary conversion must not silently discard
        // their auxiliary semantics; semantic HDR routes are tested separately.
        NativeHeicEncodedImagesInfo encoded = await NativeMediaService.EncodeHeicPrimaryAndSecondaryJpegsAsync(
            source, source, output, quality: 90);

        Assert.NotEqual(0u, encoded.PrimaryItemId);
        Assert.NotEqual(0u, encoded.SecondaryItemId);
        Assert.NotEqual(encoded.PrimaryItemId, encoded.SecondaryItemId);
        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 0);
        Assert.Equal(sourceHash, await ComputeSha256Async(source));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_JpegToJpeg_PerformsStructureCopyWithoutReencoding()
    {
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string sample = await CreateNeutralOrdinaryJpegPrimaryAsync(workspace, "neutral-source.jpg");
        string sourceHash = await ComputeSha256Async(sample);

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "image/jpeg",
            ImageContainer = ImageContainer.Jpeg,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new ImageConverter();
        var result = await converter.ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = outputWorkspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.False(result.ExecutionRecord.PixelReencoded);
        Assert.True(result.ExecutionRecord.MetadataCopied);
        Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.PreservationOutcome);
        Assert.Equal(ImageContainer.Jpeg, result.ExecutionRecord.InputContainer);
        Assert.Equal(ImageContainer.Jpeg, result.ExecutionRecord.OutputContainer);
        Assert.Equal(ConversionOperationKind.Passthrough, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Pixel);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Metadata);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Orientation);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.ColorIcc);
        Assert.Equal(sourceHash, await ComputeSha256Async(result.OutputArtifact.Path));
        await AssertExifToolOutcomesMatchAsync(sample, result.OutputArtifact.Path, result.ExecutionRecord.Truth);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_HeicToHeic_PerformsStructureCopyWithoutReencoding()
    {
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string neutralJpeg = await CreateNeutralOrdinaryJpegPrimaryAsync(workspace, "neutral-source.jpg");
        ImageConversionResult neutralHeic = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = neutralJpeg,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = new FileInfo(neutralJpeg).Length
            },
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = outputWorkspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.BestEffort
        });
        Assert.True(neutralHeic.Success, neutralHeic.ErrorMessage);
        string sample = neutralHeic.OutputArtifact!.Path;
        SourceMediaFacts neutralFacts = await NativeMediaService.InspectMediaAsync(sample);
        Assert.Null(neutralFacts.GainMap);
        Assert.DoesNotContain(neutralFacts.AuxiliaryItems, item => item.IsPresent);
        string sourceHash = await ComputeSha256Async(sample);

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "image/heic",
            ImageContainer = ImageContainer.Heic,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new ImageConverter();
        var result = await converter.ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = outputWorkspace.RootDirectory
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.False(result.ExecutionRecord.PixelReencoded);
        Assert.True(result.ExecutionRecord.MetadataCopied);
        Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.PreservationOutcome);
        Assert.Equal(ImageContainer.Heic, result.ExecutionRecord.InputContainer);
        Assert.Equal(ImageContainer.Heic, result.ExecutionRecord.OutputContainer);
        Assert.Equal(ConversionOperationKind.Passthrough, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Metadata);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Orientation);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.ColorIcc);
        Assert.Equal(sourceHash, await ComputeSha256Async(result.OutputArtifact.Path));
        await AssertReadableByExifToolAsync(result.OutputArtifact.Path);
    }

    [Fact]
    public async Task Convert_TransformOutsideJpegToJpeg_IsRejectedWithoutPublishingOutput()
    {
        string sample = ResolveSample("华为-Mate80.jpg");
        using var workspace = new MediaWorkspace();

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = workspace.RootDirectory,
            Transform = ImageTransformKind.Rotate180
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ConversionOperationKind.Unknown, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_JpegToJpeg_Rotate90_UsesPerfectDctAndPreservesObservedComponents()
    {
        string liveSource = ResolveSample("oppo.jpg");
        string liveSourceHash = await ComputeSha256Async(liveSource);
        SourceMediaFacts facts = await NativeMediaService.InspectMediaAsync(liveSource);
        Assert.Equal(ImageContainer.Jpeg, facts.PrimaryImage.Container);

        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string neutralPrimary = await CreateNeutralOrdinaryJpegPrimaryAsync(workspace, "ordinary-primary.jpg");
        (uint sourceWidth, uint sourceHeight) = await ReadDimensionsWithExifToolAsync(neutralPrimary);

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = neutralPrimary,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = new FileInfo(neutralPrimary).Length
            },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = outputWorkspace.RootDirectory,
            Transform = ImageTransformKind.Rotate90,
            PreservationPolicy = PreservationPolicy.BestEffort
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        (uint outputWidth, uint outputHeight) = await ReadDimensionsWithExifToolAsync(result.OutputArtifact.Path);
        Assert.Equal(sourceHeight, outputWidth);
        Assert.Equal(sourceWidth, outputHeight);
        Assert.False(result.ExecutionRecord.PixelReencoded);
        Assert.Equal(ConversionOperationKind.LosslessTransform, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.LosslessTransform, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.ImageLosslessTransform, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionCapability.ImageLosslessTransform, result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Pixel);
        Assert.Equal(ConversionComponentOutcome.Degraded, result.ExecutionRecord.Truth.Metadata);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Orientation);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.ColorIcc);
        Assert.Equal(PreservationOutcome.PartiallyPreserved, result.ExecutionRecord.PreservationOutcome);
        Assert.Equal(
            await ReadExifToolTextTagAsync(neutralPrimary, "-Orientation"),
            await ReadExifToolTextTagAsync(result.OutputArtifact.Path, "-Orientation"));
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(await ReadExifToolBinaryTagAsync(neutralPrimary, "-icc_profile"))),
            Convert.ToHexString(SHA256.HashData(await ReadExifToolBinaryTagAsync(result.OutputArtifact.Path, "-icc_profile"))));
        Assert.Equal(
            await ReadExifToolTextTagAsync(neutralPrimary, "-DateTimeOriginal"),
            await ReadExifToolTextTagAsync(result.OutputArtifact.Path, "-DateTimeOriginal"));
        Assert.Equal(liveSourceHash, await ComputeSha256Async(liveSource));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_JpegLosslessTransform_StrictFailsClosedWhenObservationFindsMetadataDegradation()
    {
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        // A real codec transform rewrites these explicit EXIF dimensions.
        // Keep this negative distinct from the zero-dimension ordinary positive.
        string neutralPrimary = await CreateDimensionedOrdinaryJpegPrimaryAsync(workspace);

        string observedTransform = Path.Combine(workspace.RootDirectory, "dimension-diagnostic-transform.jpg");
        await NativeMediaService.TransformJpegLosslesslyAsync(neutralPrimary, observedTransform, transform: 0);
        var sourceDimensions = await ReadDimensionsWithExifToolAsync(neutralPrimary);
        var outputDimensions = await ReadDimensionsWithExifToolAsync(observedTransform);
        string sourceExifWidth = await ReadExifToolTextTagAsync(neutralPrimary, "-ExifImageWidth");
        string sourceExifHeight = await ReadExifToolTextTagAsync(neutralPrimary, "-ExifImageHeight");
        string outputExifWidth = await ReadExifToolTextTagAsync(observedTransform, "-ExifImageWidth");
        string outputExifHeight = await ReadExifToolTextTagAsync(observedTransform, "-ExifImageHeight");
        Assert.Equal(sourceDimensions.Item1, outputDimensions.Item2);
        Assert.Equal(sourceDimensions.Item2, outputDimensions.Item1);
        Assert.Equal(outputDimensions.Item1.ToString(), outputExifWidth);
        Assert.Equal(outputDimensions.Item2.ToString(), outputExifHeight);
        var beforeObservation = await NativeMediaService.CapturePreservationObservationAsync(neutralPrimary, SourceProtocol.Unknown, ImageContainer.Jpeg);
        var afterObservation = await NativeMediaService.CapturePreservationObservationAsync(observedTransform, SourceProtocol.Unknown, ImageContainer.Jpeg);
        Assert.NotEqual(beforeObservation.ExifExifIfdSha256, afterObservation.ExifExifIfdSha256);
        Assert.NotEqual(beforeObservation.ExifIfd0NonPtrSha256, afterObservation.ExifIfd0NonPtrSha256);
        Assert.Equal(beforeObservation.IccSha256, afterObservation.IccSha256);
        Assert.Equal(beforeObservation.XmpNonprotocolSha256, afterObservation.XmpNonprotocolSha256);
        Assert.Equal(beforeObservation.MakernoteNonliveSha256, afterObservation.MakernoteNonliveSha256);
        _output.WriteLine(JsonSerializer.Serialize(new { sourceDimensions, outputDimensions, sourceExifWidth, sourceExifHeight, outputExifWidth, outputExifHeight,
            beforeObservation.ExifExifIfdSha256, afterExifHash = afterObservation.ExifExifIfdSha256,
            wholeSourceExifHash = Convert.ToHexString(SHA256.HashData(await ReadExifToolBinaryTagAsync(neutralPrimary, "-EXIF"))),
            wholeOutputExifHash = Convert.ToHexString(SHA256.HashData(await ReadExifToolBinaryTagAsync(observedTransform, "-EXIF"))) }, new JsonSerializerOptions { IncludeFields = true }));

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = neutralPrimary,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = new FileInfo(neutralPrimary).Length
            },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = outputWorkspace.RootDirectory,
            Transform = ImageTransformKind.Rotate90,
            PreservationPolicy = PreservationPolicy.Strict
        });

        Assert.False(result.Success);
        Assert.Equal(ConversionFailureStage.OutputValidation, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.OutputValidation, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionOperationKind.LosslessTransform, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionCapability.ImageLosslessTransform, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionOperationKind.Unknown, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Empty(Directory.EnumerateFiles(outputWorkspace.RootDirectory, "img-conv-*", SearchOption.TopDirectoryOnly));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果双文件.HEIC")]
    [InlineData("华为Mate80.heic")]
    // The Samsung source advertises a rotated stored grid. The libheif decode
    // contract reports the orientation-applied visual dimensions.
    [InlineData("三星.heic")]
    public async Task NativeHeicBackend_DecodesRealPrimaryPixelsWithoutMutatingSource(string sampleName)
    {
        string source = ResolveSample(sampleName);
        R5HeicExpectation expectation = RealSampleCorpusManifest.GetR5HeicExpectation(sampleName);
        CorpusSample sample = RealSampleCorpusManifest.GetRequiredSample(sampleName);
        string before = await ComputeSha256Async(source);
        NativeHeicPrimaryDecodeInfo info = await NativeMediaService.DecodeHeicPrimaryAsync(source);

        Assert.NotEqual(0u, info.PrimaryItemId);
        Assert.Equal(expectation.VisualDimensions[0], info.Width);
        Assert.Equal(expectation.VisualDimensions[1], info.Height);
        Assert.Equal(expectation.PrimaryBitDepth, info.SourceBitDepth);
        Assert.True(info.DecodedSignalBitDepth >= info.SourceBitDepth);
        Assert.Equal(expectation.PrimaryBitDepth, info.DecodedStorageBitDepth);
        Assert.Equal(sample.Sha256, before);
        Assert.Equal(before, await ComputeSha256Async(source));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果双文件.HEIC")]
    [InlineData("三星.heic")]
    public async Task NativeHeicBackend_DecodesRealAuxiliaryThroughStructuralItemIdentity(string sampleName)
    {
        string source = ResolveSample(sampleName);
        R5AuxiliaryExpectation expectation = Assert.IsType<R5AuxiliaryExpectation>(
            RealSampleCorpusManifest.GetR5HeicExpectation(sampleName).Auxiliary);
        string before = await ComputeSha256Async(source);
        (NativeResult graphResult, string? graphError, NativeAuxiliaryItemFacts[] auxiliaries) =
            W3NativeHeif.Enumerate(await File.ReadAllBytesAsync(source));
        Assert.Equal(NativeResult.Ok, graphResult);
        Assert.True(string.IsNullOrWhiteSpace(graphError), graphError);
        NativeAuxiliaryItemFacts auxiliary = Assert.Single(auxiliaries);

        using var context = NativeContext.Create();
        var decoded = new NativeHeicAuxiliaryInfo
        {
            StructSize = checked((uint)Marshal.SizeOf<NativeHeicAuxiliaryInfo>())
        };
        NativeResult result = NativeMethods.DecodeHeicAuxiliaryImage(
            context.Handle, source, auxiliary.ItemId, ref decoded);
        context.ThrowIfFailed(result);

        Assert.Equal(auxiliary.ItemId, decoded.ItemId);
        Assert.Equal(expectation.ItemId, decoded.ItemId);
        Assert.Equal(expectation.ItemId, auxiliary.ItemId);
        Assert.Equal(expectation.VisualDimensions[0], decoded.Width);
        Assert.Equal(expectation.VisualDimensions[1], decoded.Height);
        Assert.Equal(expectation.BitDepth, decoded.SourceBitDepth);
        Assert.Equal(expectation.BitDepth, decoded.DecodedSignalBitDepth);
        Assert.Equal(expectation.BitDepth, decoded.DecodedStorageBitDepth);
        Assert.Equal(before, await ComputeSha256Async(source));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_NonGainMapHeicToJpeg_ConvertsPixelsAndEmitsTruthfulRecord()
    {
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string sample = await CreateNeutralOrdinaryHeicPrimaryAsync(workspace, "neutral-ordinary-primary.heic");
        string before = await ComputeSha256Async(sample);
        byte[] sampleBytes = await File.ReadAllBytesAsync(sample);
        Assert.True(NativeHeifBoxParser.TryLocateExifItem(
            sampleBytes, out _, out _, out string? exifItemError), exifItemError);
        SourceMediaFacts facts = await NativeMediaService.InspectMediaAsync(sample);
        Assert.Null(facts.GainMap);
        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "image/heic",
            ImageContainer = ImageContainer.Heic,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new ImageConverter();
        var result = await converter.ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = outputWorkspace.RootDirectory,
            Quality = 90,
            PreservationPolicy = PreservationPolicy.BestEffort
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.True(result.ExecutionRecord.PixelReencoded);
        Assert.True(result.ExecutionRecord.MetadataCopied);
        Assert.Equal(PreservationOutcome.PartiallyPreserved, result.ExecutionRecord.PreservationOutcome);
        Assert.Equal(ImageContainer.Heic, result.ExecutionRecord.InputContainer);
        Assert.Equal(ImageContainer.Jpeg, result.ExecutionRecord.OutputContainer);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionComponentOutcome.Reencoded, result.ExecutionRecord.Truth.Pixel);
        Assert.NotEqual(ConversionComponentOutcome.NotEvaluated, result.ExecutionRecord.Truth.Metadata);
        Assert.NotEqual(ConversionComponentOutcome.NotEvaluated, result.ExecutionRecord.Truth.Orientation);
        Assert.NotEqual(ConversionComponentOutcome.NotEvaluated, result.ExecutionRecord.Truth.ColorIcc);
        await AssertExifToolOutcomesMatchAsync(sample, result.OutputArtifact.Path, result.ExecutionRecord.Truth);
        Assert.Equal(before, await ComputeSha256Async(sample));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeGainMapMetadata_InspectsAppleAndSamsungRealSampleMappings()
    {
        NativeGainMapMetadataV1 apple = await NativeMediaService.InspectGainMapMetadataAsync(
            ResolveSample("苹果双文件.HEIC"));
        Assert.Equal(1, apple.Kind);
        Assert.Equal(1.568873048, apple.AppleMakerNote33, 6);
        Assert.Equal(0.005930147133, apple.AppleMakerNote48, 8);

        NativeGainMapMetadataV1 samsung = await NativeMediaService.InspectGainMapMetadataAsync(
            ResolveSample("三星.heic"));
        Assert.Equal(2, samsung.Kind);
        Assert.Equal(0.0, samsung.GetGainMapMin(0), 8);
        Assert.Equal(2.3, samsung.GetGainMapMax(0), 5);
        Assert.Equal(1.0, samsung.GetGamma(0), 8);
        Assert.Equal(2.3, samsung.HdrCapacityMax, 5);
        Assert.Equal(0, samsung.BaseRenditionIsHdr);
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果双文件.HEIC", "苹果双文件.MOV")]
    [InlineData("三星.heic", null)]
    public async Task NeutralPipeline_HeicGainMapToJpeg_UsesBoundUltraHdrSemanticAndPreservesInputs(
        string sampleName,
        string? companionName)
    {
        string source = ResolveSample(sampleName);
        string? companion = companionName is null ? null : ResolveSample(companionName);
        string sourceHashBefore = await ComputeSha256Async(source);
        string? companionHashBefore = companion is null ? null : await ComputeSha256Async(companion);
        using var workspace = new MediaWorkspace();
        var imageConverter = new CapturingImageConverter(new ImageConverter());

        NeutralMediaBundle bundle = await new NeutralMediaService(imageConverter: imageConverter)
            .CreateNeutralBundleAsync(
                source,
                companion,
                workspace,
                new MediaFormatRequirement
                {
                    ImageContainer = ImageContainer.Jpeg,
                    VideoContainer = VideoContainer.Unknown
                },
                PreservationPolicy.BestEffort);

        Assert.NotNull(imageConverter.Request);
        Assert.NotNull(imageConverter.Result);
        Assert.True(imageConverter.Result!.Success, imageConverter.Result.ErrorMessage);
        Assert.Equal(ImageHdrGainMapTargetSemantic.JpegIsoGainMap,
            imageConverter.Request!.TargetHdrGainMapSemantic);
        Assert.NotNull(imageConverter.Request.TrustedHdrGainMapBinding);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion,
            imageConverter.Result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion,
            imageConverter.Result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.HdrGainMapConversion,
            imageConverter.Result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal(ConversionComponentOutcome.Reencoded, imageConverter.Result.ExecutionRecord.Truth.Pixel);
        Assert.Equal(ConversionComponentOutcome.Reencoded, imageConverter.Result.ExecutionRecord.Truth.HdrGainMap);
        Assert.False(imageConverter.Result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.False(imageConverter.Result.ExecutionRecord.Truth.FallbackAllowed);

        Assert.Equal(ImageContainer.Jpeg, bundle.PrimaryImage.ImageContainer);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        SourceMediaFacts outputFacts = await NativeMediaService.InspectMediaAsync(bundle.PrimaryImage.Path);
        Assert.NotNull(outputFacts.GainMap);
        Assert.True(outputFacts.GainMap!.IsPresent);
        AuxiliaryMediaFacts outputGainMap = Assert.Single(outputFacts.AuxiliaryItems,
            item => item.Semantic == "GainMap");
        Assert.Equal(AuxiliaryRepresentation.Embedded, outputGainMap.Representation);
        Assert.Equal(AuxiliaryOwnership.Primary, outputGainMap.Ownership);
        Assert.Equal(outputFacts.GainMap.ItemId, outputGainMap.ItemId);
        ImageHdrGainMapSourceBinding outputBinding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        Assert.Equal(Path.GetFullPath(bundle.PrimaryImage.Path), Path.GetFullPath(outputBinding.SourcePath));
        Assert.Equal(ImageContainer.Jpeg, outputBinding.SourceContainer);
        Assert.Equal(await ComputeSha256Async(bundle.PrimaryImage.Path), outputBinding.SourceSha256);
        Assert.Equal(outputFacts.PrimarySha256, outputBinding.PrimaryImageSha256);
        Assert.Equal(outputGainMap.ItemId, outputBinding.ItemId);
        Assert.Equal(outputFacts.GainMap.AuxiliaryIndex, outputBinding.AuxiliaryIndex);
        Assert.Equal(outputGainMap.ByteOffset, outputBinding.ByteOffset);
        Assert.Equal(outputGainMap.ByteLength, outputBinding.ByteLength);
        Assert.Equal(outputGainMap.Sha256, outputBinding.GainMapSha256);
        Assert.Equal(outputGainMap.StableIdentity, outputBinding.StableIdentity);
        Assert.Equal(outputGainMap.StableIdentity, outputBinding.InspectedStableIdentity);
        Assert.Equal(outputGainMap.OwnerIdentity, outputBinding.OwnerIdentity);
        Assert.Equal(outputGainMap.OwnerIdentity, outputBinding.InspectedOwnerIdentity);
        Assert.Equal(outputGainMap.Relationship, outputBinding.Relationship);
        AuxiliaryMediaDescriptor outputDescriptor = Assert.Single(bundle.AuxiliaryMedia,
            item => item.Semantic == "GainMap");
        Assert.Equal(outputGainMap.StableIdentity, outputDescriptor.StableIdentity);
        Assert.Equal(outputGainMap.OwnerIdentity, outputDescriptor.OwnerIdentity);
        Assert.Equal(outputGainMap.Relationship, outputDescriptor.Relationship);
        Assert.Equal(outputGainMap.Container, outputDescriptor.ImageContainer);
        Assert.Equal(outputGainMap.ByteOffset, outputDescriptor.SourceOffset);
        Assert.Equal(outputGainMap.ByteLength, outputDescriptor.SourceLength);
        Assert.Equal(outputGainMap.Sha256, outputDescriptor.SourceSha256);
        NeutralArtifactManifest gainMapManifest = Assert.Single(bundle.Manifest,
            item => item.Role == "GainMap");
        Assert.Equal(outputGainMap.StableIdentity, gainMapManifest.StableIdentity);
        Assert.Equal(outputGainMap.OwnerIdentity, gainMapManifest.OwnerIdentity);
        Assert.Equal(outputGainMap.Relationship, gainMapManifest.Relationship);
        Assert.Equal(outputGainMap.ByteOffset, gainMapManifest.SourceOffset);
        Assert.Equal(outputGainMap.ByteLength, gainMapManifest.SourceLength);
        Assert.Equal(outputGainMap.Sha256, gainMapManifest.SourceSha256);
        Assert.Equal(GainMapRepresentation.Embedded,
            Assert.Single(bundle.Manifest, item => item.Role == "PrimaryImage").GainMapRepresentation);

        NativeGainMapMetadataV1 outputMetadata = await NativeMediaService.InspectGainMapMetadataAsync(
            bundle.PrimaryImage.Path);
        Assert.Equal(2, outputMetadata.Kind);
        Assert.Equal(0, outputMetadata.BaseRenditionIsHdr);
        Assert.True(outputMetadata.HdrCapacityMax > outputMetadata.HdrCapacityMin);
        Assert.Equal(sourceHashBefore, await ComputeSha256Async(source));
        if (companion is not null)
            Assert.Equal(companionHashBefore, await ComputeSha256Async(companion));
        ExportP5R3EvidenceArtifactIfRequested(bundle, sampleName);
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("荣耀.jpg")]
    [InlineData("vivo.jpg")]
    public async Task NeutralPipeline_JpegGainMapToHeic_UsesBoundIsoAuxiliarySemanticAndPreservesInputs(
        string sampleName)
    {
        string source = ResolveSample(sampleName);
        string sourceHashBefore = await ComputeSha256Async(source);
        using var workspace = new MediaWorkspace();
        var imageConverter = new CapturingImageConverter(new ImageConverter());

        NeutralMediaBundle bundle = await new NeutralMediaService(imageConverter: imageConverter)
            .CreateNeutralBundleAsync(
                source,
                secondaryPath: null,
                workspace,
                new MediaFormatRequirement
                {
                    ImageContainer = ImageContainer.Heic,
                    VideoContainer = VideoContainer.Unknown
                },
                PreservationPolicy.BestEffort);

        Assert.NotNull(imageConverter.Request);
        Assert.NotNull(imageConverter.Result);
        Assert.True(imageConverter.Result!.Success, imageConverter.Result.ErrorMessage);
        Assert.Equal(ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary,
            imageConverter.Request!.TargetHdrGainMapSemantic);
        Assert.NotNull(imageConverter.Request.TrustedHdrGainMapBinding);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion,
            imageConverter.Result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion,
            imageConverter.Result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.HdrGainMapConversion,
            imageConverter.Result.ExecutionRecord.Truth.ActualCapability);
        Assert.Equal(ConversionComponentOutcome.Reencoded, imageConverter.Result.ExecutionRecord.Truth.Pixel);
        Assert.Equal(ConversionComponentOutcome.Reencoded, imageConverter.Result.ExecutionRecord.Truth.HdrGainMap);
        Assert.False(imageConverter.Result.ExecutionRecord.Truth.FallbackOccurred);

        Assert.Equal(ImageContainer.Heic, bundle.PrimaryImage.ImageContainer);
        Assert.True(File.Exists(bundle.PrimaryImage.Path));
        SourceMediaFacts outputFacts = await NativeMediaService.InspectMediaAsync(bundle.PrimaryImage.Path);
        Assert.NotNull(outputFacts.GainMap);
        Assert.True(outputFacts.GainMap!.IsPresent);
        AuxiliaryMediaFacts outputGainMap = Assert.Single(outputFacts.AuxiliaryItems,
            item => item.Semantic == "GainMap");
        Assert.Equal(AuxiliaryRepresentation.Embedded, outputGainMap.Representation);
        Assert.Equal(AuxiliaryOwnership.Primary, outputGainMap.Ownership);
        Assert.Equal("urn:com:photo:aux:hdrgainmap", outputGainMap.Relationship);
        Assert.Equal(outputFacts.GainMap.ItemId, outputGainMap.ItemId);

        ImageHdrGainMapSourceBinding outputBinding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        Assert.Equal(Path.GetFullPath(bundle.PrimaryImage.Path), Path.GetFullPath(outputBinding.SourcePath));
        Assert.Equal(ImageContainer.Heic, outputBinding.SourceContainer);
        Assert.Equal(await ComputeSha256Async(bundle.PrimaryImage.Path), outputBinding.SourceSha256);
        Assert.Equal(outputFacts.PrimarySha256, outputBinding.PrimaryImageSha256);
        Assert.Equal(outputGainMap.ItemId, outputBinding.ItemId);
        Assert.Equal(outputFacts.GainMap.AuxiliaryIndex, outputBinding.AuxiliaryIndex);
        Assert.Equal(outputGainMap.ByteOffset, outputBinding.ByteOffset);
        Assert.Equal(outputGainMap.ByteLength, outputBinding.ByteLength);
        Assert.Equal(outputGainMap.Sha256, outputBinding.GainMapSha256);
        Assert.Equal(outputGainMap.StableIdentity, outputBinding.InspectedStableIdentity);
        Assert.Equal(outputGainMap.OwnerIdentity, outputBinding.InspectedOwnerIdentity);
        Assert.Equal(outputGainMap.Relationship, outputBinding.Relationship);

        NativeGainMapMetadataV1 outputMetadata = await NativeMediaService.InspectGainMapMetadataAsync(
            bundle.PrimaryImage.Path);
        Assert.Equal(2, outputMetadata.Kind);
        Assert.InRange(outputMetadata.BaseRenditionIsHdr, 0, 1);
        Assert.True(outputMetadata.HdrCapacityMax > outputMetadata.HdrCapacityMin);
        Assert.Equal(sourceHashBefore, await ComputeSha256Async(source));
        ExportP5R3EvidenceArtifactIfRequested(bundle, sampleName);
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("source-hash")]
    [InlineData("primary-hash")]
    [InlineData("gainmap-hash")]
    [InlineData("byte-range")]
    [InlineData("byte-length")]
    [InlineData("item-id")]
    [InlineData("auxiliary-index")]
    [InlineData("source-file-identity")]
    [InlineData("inspected-identity")]
    [InlineData("semantic")]
    [InlineData("owner-identity")]
    [InlineData("relationship")]
    [InlineData("representation")]
    [InlineData("ownership")]
    [InlineData("owner-role")]
    public async Task Convert_JpegGainMapToHeic_RejectsStaleBoundIdentityWithoutPublishing(string mutation)
    {
        string sample = ResolveSample("vivo.jpg");
        string sourceHashBefore = await ComputeSha256Async(sample);
        using var workspace = new MediaWorkspace();
        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(sample, null, workspace);
        ImageHdrGainMapSourceBinding binding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        string neutralHashBefore = await ComputeSha256Async(bundle.PrimaryImage.Path);
        ImageHdrGainMapSourceBinding staleBinding = CloneBindingWithMutation(binding, mutation);

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = bundle.PrimaryImage,
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.BestEffort,
            TrustedSourceFacts = ImageConversionEligibility.ToConversionFacts(
                await NativeMediaService.InspectMediaAsync(bundle.PrimaryImage.Path)),
            TrustedHdrGainMapBinding = staleBinding,
            TargetHdrGainMapSemantic = ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionFailureCategory.TrustedFactsMismatch, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "img-hdr-conv-*", SearchOption.TopDirectoryOnly));
        Assert.Equal(sourceHashBefore, await ComputeSha256Async(sample));
        Assert.Equal(neutralHashBefore, await ComputeSha256Async(bundle.PrimaryImage.Path));
    }

    private static ImageHdrGainMapSourceBinding CloneBindingWithMutation(
        ImageHdrGainMapSourceBinding binding,
        string mutation) =>
        new(
            binding.SourcePath,
            mutation == "source-hash" ? new string('0', 64) : binding.SourceSha256,
            mutation == "primary-hash" ? new string('0', 64) : binding.PrimaryImageSha256,
            mutation == "source-file-identity"
                ? binding.SourceFileIdentity with { FileIndex = binding.SourceFileIdentity.FileIndex + 1 }
                : binding.SourceFileIdentity,
            binding.SourceContainer,
            binding.StableIdentity,
            mutation == "inspected-identity" ? binding.InspectedStableIdentity + ":stale" : binding.InspectedStableIdentity,
            mutation == "semantic" ? binding.Semantic + ":stale" : binding.Semantic,
            binding.OwnerIdentity,
            mutation == "owner-identity" ? binding.InspectedOwnerIdentity + ":stale" : binding.InspectedOwnerIdentity,
            mutation == "relationship" ? binding.Relationship + ":stale" : binding.Relationship,
            mutation == "gainmap-hash" ? new string('0', 64) : binding.GainMapSha256,
            mutation == "item-id" ? binding.ItemId + 1 : binding.ItemId,
            mutation == "auxiliary-index" ? binding.AuxiliaryIndex + 1 : binding.AuxiliaryIndex,
            binding.ByteOffset + (mutation == "byte-range" ? 1 : 0),
            binding.ByteLength + (mutation == "byte-length" ? 1 : 0),
            binding.SourceByteOffset,
            binding.SourceByteLength,
            mutation == "representation" ? AuxiliaryRepresentation.Detached : binding.Representation,
            mutation == "ownership" ? AuxiliaryOwnership.Auxiliary : binding.Ownership,
            mutation == "owner-role" ? MediaArtifactKind.AuxiliaryItem : binding.OwnerArtifactRole);

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("苹果双文件.HEIC")]
    [InlineData("三星.heic")]
    public async Task Convert_GainMapHeicToJpeg_FailsClosedWithoutPublishingOrMutatingSource(string sampleName)
    {
        string sample = ResolveSample(sampleName);
        string before = await ComputeSha256Async(sample);
        using var workspace = new MediaWorkspace();

        SourceMediaFacts facts = await NativeMediaService.InspectMediaAsync(sample);
        Assert.NotNull(facts.GainMap);
        Assert.True(facts.GainMap!.IsPresent);

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = workspace.RootDirectory,
            Quality = 90,
            PreservationPolicy = PreservationPolicy.BestEffort
        });

        Assert.False(result.Success);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.Unsupported, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Null(result.OutputArtifact);
        Assert.False(result.ExecutionRecord.PixelReencoded);
        Assert.Contains("GainMap", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("forbidden", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "*.jpg", SearchOption.TopDirectoryOnly));
        Assert.Equal(before, await ComputeSha256Async(sample));
    }

    [Theory]
    [InlineData("vivo.jpg", ImageContainer.Jpeg)]
    [InlineData("vivo.jpg", ImageContainer.Heic)]
    [InlineData("苹果双文件.HEIC", ImageContainer.Heic)]
    public async Task Convert_GainMapAnyOrdinaryRoute_FailsClosedWithoutPublishingOrMutatingSource(
        string sampleName,
        ImageContainer targetContainer)
    {
        string sample = ResolveSample(sampleName);
        string before = await ComputeSha256Async(sample);
        SourceMediaFacts facts = await NativeMediaService.InspectMediaAsync(sample);
        Assert.True(facts.GainMap is { IsPresent: true }, $"{sampleName} must be an inspected GainMap sample.");
        using var workspace = new MediaWorkspace();

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = facts.PrimaryImage.Container == ImageContainer.Heic ? "image/heic" : "image/jpeg",
                ImageContainer = facts.PrimaryImage.Container,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = targetContainer,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.BestEffort
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.Unsupported, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Contains("GainMap", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory));
        Assert.Equal(before, await ComputeSha256Async(sample));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_OrdinaryCallerFactsCannotHideGainMapFromNativeInspection()
    {
        string sample = ResolveSample("vivo.jpg");
        string before = await ComputeSha256Async(sample);
        using var workspace = new MediaWorkspace();

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = workspace.RootDirectory,
            TrustedSourceFacts = new ImageConversionSourceFacts
            {
                Container = ImageContainer.Jpeg,
                Codec = ImageCodec.Jpeg,
                HasGainMap = false,
                HasAuxiliaryMedia = false
            }
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Contains("GainMap", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory));
        Assert.Equal(before, await ComputeSha256Async(sample));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_GainMapStrictCrossContainer_PreservesR1SemanticRejectionTruth()
    {
        string sample = ResolveSample("苹果双文件.HEIC");
        string before = await ComputeSha256Async(sample);
        using var workspace = new MediaWorkspace();

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.Strict
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion, result.ExecutionRecord.Truth.RequestedOperationKind);
        Assert.Equal(ConversionOperationKind.Unsupported, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory));
        Assert.Equal(before, await ComputeSha256Async(sample));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("vivo.jpg", ImageContainer.Jpeg, ImageContainer.Heic, true)]
    [InlineData("三星.heic", ImageContainer.Heic, ImageContainer.Jpeg, true)]
    public async Task Convert_BoundGainMapStrict_PreservesHdrOrFailsClosedWithoutFallback(
        string sampleName,
        ImageContainer sourceContainer,
        ImageContainer targetContainer,
        bool expectedSuccess)
    {
        string source = ResolveSample(sampleName);
        string sourceHash = await ComputeSha256Async(source);
        using var workspace = new MediaWorkspace();
        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(source, secondaryPath: null, workspace);
        ImageHdrGainMapSourceBinding binding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        SourceMediaFacts facts = await NativeMediaService.InspectMediaAsync(bundle.PrimaryImage.Path);

        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = bundle.PrimaryImage,
            TargetContainer = targetContainer,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.Strict,
            TrustedSourceFacts = ImageConversionEligibility.ToConversionFacts(facts),
            TrustedHdrGainMapBinding = binding,
            TargetHdrGainMapSemantic = targetContainer == ImageContainer.Jpeg
                ? ImageHdrGainMapTargetSemantic.JpegIsoGainMap
                : ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary
        });

        Assert.Equal(sourceContainer, bundle.PrimaryImage.ImageContainer);
        Assert.False(result.ExecutionRecord.Truth.FallbackAllowed);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.True(result.Success == expectedSuccess,
            $"Strict outcome for {sampleName}: success={result.Success}; stage={result.ExecutionRecord.Truth.FailureStage}; " +
            $"category={result.ExecutionRecord.Truth.FailureCategory}; preservation={result.ExecutionRecord.PreservationOutcome}; " +
            $"metadata={result.ExecutionRecord.Truth.Metadata}; orientation={result.ExecutionRecord.Truth.Orientation}; " +
            $"icc={result.ExecutionRecord.Truth.ColorIcc}; error={result.ErrorMessage}");
        if (expectedSuccess)
        {
            MediaArtifact output = Assert.IsType<MediaArtifact>(result.OutputArtifact);
            Assert.True(File.Exists(output.Path));
            Assert.Equal(ConversionOperationKind.HdrGainMapConversion,
                result.ExecutionRecord.Truth.ActualOperationKind);
            Assert.Equal(ConversionComponentOutcome.Reencoded, result.ExecutionRecord.Truth.HdrGainMap);
            Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.PreservationOutcome);
            SourceMediaFacts outputFacts = await NativeMediaService.InspectMediaAsync(output.Path);
            Assert.True(outputFacts.GainMap is { IsPresent: true });
        }
        else
        {
            Assert.Null(result.OutputArtifact);
            Assert.Equal(ConversionFailureStage.OutputValidation, result.ExecutionRecord.Truth.FailureStage);
            Assert.Equal(ConversionFailureCategory.OutputValidation, result.ExecutionRecord.Truth.FailureCategory);
            Assert.Equal(ConversionOperationKind.Unknown, result.ExecutionRecord.Truth.ActualOperationKind);
            Assert.Equal(ConversionCapability.HdrGainMapConversion, result.ExecutionRecord.Truth.SelectedCapability);
            Assert.Equal(PreservationOutcome.PartiallyPreserved, result.ExecutionRecord.PreservationOutcome);
            Assert.Contains("Strict HDR/GainMap conversion could not prove", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "img-hdr-conv-*", SearchOption.TopDirectoryOnly));
        }

        Assert.Equal(sourceHash, await ComputeSha256Async(source));
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData("GainMapMix", PreservationPolicy.BestEffort, HdrOutputPolicy.AllowSdrDegradation)]
    [InlineData("GainMapMix", PreservationPolicy.AllowDiscard, HdrOutputPolicy.PreserveHdr)]
    [InlineData("GainMapMix", PreservationPolicy.Strict, HdrOutputPolicy.AllowSdrDegradation)]
    [InlineData("GainMapMin", PreservationPolicy.BestEffort, HdrOutputPolicy.PreserveHdr)]
    public async Task Convert_IncompleteOrAmbiguousIsoMetadata_FailsWithoutSdrFallbackOrPublication(
        string replacementTag,
        PreservationPolicy preservationPolicy,
        HdrOutputPolicy hdrOutputPolicy)
    {
        string sample = ResolveSample("vivo.jpg");
        string sampleHash = await ComputeSha256Async(sample);
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string malformedPath = workspace.AllocateFilePath("malformed-vivo-gainmap", ".jpg");
        File.Copy(sample, malformedPath);
        byte[] malformedBytes = await File.ReadAllBytesAsync(malformedPath);
        byte[] originalTag = Encoding.ASCII.GetBytes("GainMapMax");
        int tagOffset = malformedBytes.AsSpan().IndexOf(originalTag);
        Assert.True(tagOffset >= 0, "The canonical GainMap XMP packet must contain its complete Max field.");
        Assert.Equal(-1, malformedBytes.AsSpan(tagOffset + originalTag.Length).IndexOf(originalTag));
        byte[] replacement = Encoding.ASCII.GetBytes(replacementTag);
        Assert.Equal(originalTag.Length, replacement.Length);
        replacement.CopyTo(malformedBytes, tagOffset);
        await File.WriteAllBytesAsync(malformedPath, malformedBytes);

        // Current Native semantic inspection rejects this source before a bound
        // HDR conversion request can exist. Require that precise upstream failure;
        // never fabricate binding authority to force execution past the gate.
        SourceInspectionException error = await Assert.ThrowsAsync<SourceInspectionException>(() =>
            new NeutralMediaService().CreateNeutralBundleAsync(
                malformedPath, secondaryPath: null, workspace, preservationPolicy: preservationPolicy));
        Assert.Equal("GainMap metadata is malformed, duplicated, shadowed, or ambiguous.", error.Message);
        Assert.Equal(SourceInspectionFailureCategory.Malformed, error.Category);
        Assert.Equal(SourceInspectionStage.Metadata, error.Stage);

        // Also prove that a direct ordinary caller cannot bypass the semantic gate
        // under any of the original preservation/HDR policy combinations.
        ImageConversionResult result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact { Path = malformedPath,
                Kind = MediaArtifactKind.PrimaryImage, ImageContainer = ImageContainer.Jpeg,
                ByteLength = malformedBytes.Length },
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = outputWorkspace.RootDirectory,
            PreservationPolicy = preservationPolicy,
            HdrOutputPolicy = hdrOutputPolicy
        });

        Assert.False(result.Success);
        Assert.Null(result.OutputArtifact);
        Assert.Equal(ConversionFailureStage.PolicyRejection, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Equal(ConversionCapability.HdrGainMapConversion, result.ExecutionRecord.Truth.SelectedCapability);
        Assert.Equal(ConversionCapability.Unknown, result.ExecutionRecord.Truth.ActualCapability);
        Assert.False(result.ExecutionRecord.Truth.FallbackAllowed);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.NotEqual(ConversionOperationKind.DegradedOutput, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.NotEqual(PreservationOutcome.DegradedToSdr, result.ExecutionRecord.PreservationOutcome);
        Assert.Empty(Directory.EnumerateFiles(outputWorkspace.RootDirectory));
        Assert.Equal(sampleHash, await ComputeSha256Async(sample));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(malformedBytes)), await ComputeSha256Async(malformedPath));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task P7R3_ValidGainMapBinding_ReportsAllowedButUnusedFallback()
    {
        string sample = ResolveSample("vivo.jpg");
        string before = await ComputeSha256Async(sample);
        using var workspace = new MediaWorkspace();
        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(sample, null, workspace);
        var result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = bundle.PrimaryImage,
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.BestEffort,
            HdrOutputPolicy = HdrOutputPolicy.AllowSdrDegradation,
            TrustedHdrGainMapBinding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding),
            TargetHdrGainMapSemantic = ImageHdrGainMapTargetSemantic.HeicGainMapAuxiliary
        });
        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(result.ExecutionRecord.Truth.FallbackAllowed);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.Equal(ConversionOperationKind.HdrGainMapConversion, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionCapability.HdrGainMapConversion, result.ExecutionRecord.Truth.ActualCapability);
        Assert.NotEqual(PreservationOutcome.DegradedToSdr, result.ExecutionRecord.PreservationOutcome);
        Assert.Equal(before, await ComputeSha256Async(sample));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeHdrGainMapTransaction_AbortCleansStageAndRejectsTokenReplay()
    {
        string sample = ResolveSample("vivo.jpg");
        string sourceHash = await ComputeSha256Async(sample);
        using var workspace = new MediaWorkspace();
        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(sample, secondaryPath: null, workspace);
        ImageHdrGainMapSourceBinding binding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        string outputPath = Path.Combine(workspace.RootDirectory, "aborted-gainmap.heic");

        using NativeHdrGainMapConversionTransaction transaction = await NativeMediaService.StageJpegGainMapToHeicAsync(
            bundle.PrimaryImage.Path, outputPath, binding, bundle.PrimaryImage.ByteLength, 90,
            HdrOutputPolicy.PreserveHdr);
        string stagePath = transaction.StagingPath;
        ulong token = transaction.Result.TransactionToken;
        Assert.True(File.Exists(stagePath));

        transaction.Abort();

        Assert.False(File.Exists(stagePath));
        Assert.False(File.Exists(outputPath));
        FieldInfo contextField = typeof(NativeHdrGainMapConversionTransaction)
            .GetField("_context", BindingFlags.Instance | BindingFlags.NonPublic)!;
        NativeContext context = Assert.IsType<NativeContext>(contextField.GetValue(transaction));
        NativeResult replayedCommit = NativeMethods.CommitHdrGainMapV1(context.Handle, token);
        Assert.NotEqual(NativeResult.Ok, replayedCommit);
        Assert.Throws<InvalidOperationException>(() => transaction.Inspect());
        Assert.Equal(sourceHash, await ComputeSha256Async(sample));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeHdrGainMapTransaction_NoReplaceCollisionKeepsExistingTargetAndCleansStage()
    {
        string sample = ResolveSample("vivo.jpg");
        string sourceHash = await ComputeSha256Async(sample);
        using var workspace = new TestFixtureWorkspace();
        NeutralMediaBundle bundle = await new NeutralMediaService()
            .CreateNeutralBundleAsync(sample, secondaryPath: null, workspace);
        ImageHdrGainMapSourceBinding binding = Assert.IsType<ImageHdrGainMapSourceBinding>(bundle.HdrGainMapBinding);
        string outputPath = Path.Combine(workspace.RootDirectory, "existing-target.heic");
        byte[] sentinel = Encoding.ASCII.GetBytes("existing-user-target");
        await File.WriteAllBytesAsync(outputPath, sentinel);

        using (NativeHdrGainMapConversionTransaction transaction = await NativeMediaService.StageJpegGainMapToHeicAsync(
            bundle.PrimaryImage.Path, outputPath, binding, bundle.PrimaryImage.ByteLength, 90,
            HdrOutputPolicy.PreserveHdr))
        {
            string stagePath = transaction.StagingPath;
            Assert.True(File.Exists(stagePath));
            Assert.ThrowsAny<Exception>(() => transaction.Commit());
            transaction.Abort();
            Assert.False(File.Exists(stagePath));
        }

        Assert.Equal(sentinel, await File.ReadAllBytesAsync(outputPath));
        Assert.Equal(sourceHash, await ComputeSha256Async(sample));
    }

    [Fact]
    public void ImagePostValidation_OrientationWithoutTag_IsNotApplicableEvenWhenExifExists()
    {
        var before = new PreservationObservation { Flags = 0x00000001u, Orientation = 0 };
        var after = new PreservationObservation { Flags = 0x00000001u, Orientation = 0 };

        Assert.Equal(
            ConversionComponentOutcome.NotApplicable,
            ImagePostValidator.OrientationOutcome(before, after));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_NonGainMapHeicToJpeg_UsesNativeCodecAndSupportsPerfectDctTransform()
    {
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        // Ordinary image conversion consumes the inspected primary container,
        // not the original live container with its appended motion payload.
        string sample = await CreateNeutralOrdinaryHeicPrimaryAsync(workspace, "neutral-ordinary.heic");
        var converted = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = sample,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/heic",
                ImageContainer = ImageContainer.Heic,
                ByteLength = new FileInfo(sample).Length
            },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = outputWorkspace.RootDirectory,
            Quality = 90,
            PreservationPolicy = PreservationPolicy.BestEffort
        });

        Assert.True(converted.Success, converted.ErrorMessage);
        await AssertReadableByExifToolAsync(converted.OutputArtifact!.Path);
        string transformed = Path.Combine(workspace.RootDirectory, "rotated-lossless.jpg");
        await NativeMediaService.TransformJpegLosslesslyAsync(
            converted.OutputArtifact.Path, transformed, transform: 1);

        byte[] bytes = await File.ReadAllBytesAsync(transformed);
        Assert.True(bytes.Length > 4);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xD8, bytes[1]);
        Assert.Equal(0xFF, bytes[^2]);
        Assert.Equal(0xD9, bytes[^1]);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Transform_HuaweiRasterCodestream_PreservesMetadataAndRejectsWholeCompoundPrimary()
    {
        string source = ResolveSample("华为-Mate80.jpg");
        string beforeHash = await ComputeSha256Async(source);
        var facts = await NativeMediaService.InspectMediaAsync(source);
        Assert.Equal(SourceProtocol.HuaweiMovingPhoto, facts.Protocol);
        Assert.Equal(ImageContainer.Jpeg, facts.PrimaryImage.Container);

        using var workspace = new TestFixtureWorkspace();
        string compoundPath = Path.Combine(workspace.RootDirectory, "huawei-compound.jpg");
        await CopyRangeAsync(source, compoundPath, facts.PrimaryImage.ByteOffset, facts.PrimaryImage.ByteLength);
        string compoundHash = await ComputeSha256Async(compoundPath);
        string refused = Path.Combine(workspace.RootDirectory, "refused-transform.jpg");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NativeMediaService.TransformJpegLosslesslyAsync(compoundPath, refused, transform: 1));
        Assert.Contains("structural reassembly", failure.Message);
        Assert.False(File.Exists(refused));
        Assert.Equal(compoundHash, await ComputeSha256Async(compoundPath));
        string primary = Path.Combine(workspace.RootDirectory, "huawei-primary.jpg");
        // This primitive transforms one JPEG raster. The extraction primary
        // now correctly includes the MPF secondary and ordinary camera data.
        // The MPF declaration remains in this derived raster codestream; this
        // fixture is not a valid singleton Neutral primary or MPF graph.
        long rasterLength = Assert.Single(facts.AuxiliaryItems.Where(a => a.Semantic == "GainMap")).ByteOffset
            - facts.PrimaryImage.ByteOffset;
        Assert.InRange(rasterLength, 1, facts.PrimaryImage.ByteLength - 1);
        await CopyRangeAsync(source, primary, facts.PrimaryImage.ByteOffset, rasterLength);
        PreservationObservation before = await NativeMediaService.CapturePreservationObservationAsync(
            primary, SourceProtocol.HuaweiMovingPhoto, ImageContainer.Jpeg);
        Assert.Equal((ushort)1, before.Orientation);
        Assert.True(before.HasExif);
        Assert.True(before.HasIcc);

        string output = Path.Combine(workspace.RootDirectory, "huawei-lossless-180.jpg");
        await NativeMediaService.TransformJpegLosslesslyAsync(primary, output, transform: 1);

        PreservationObservation after = await NativeMediaService.CapturePreservationObservationAsync(
            output, SourceProtocol.HuaweiMovingPhoto, ImageContainer.Jpeg);
        Assert.Equal(before.Orientation, after.Orientation);
        Assert.Equal(before.HasExif, after.HasExif);
        Assert.Equal(before.HasIcc, after.HasIcc);
        Assert.Equal(before.HasXmp, after.HasXmp);
        Assert.Equal(before.ExifIfd0NonPtrSha256, after.ExifIfd0NonPtrSha256);
        Assert.Equal(before.ExifExifIfdSha256, after.ExifExifIfdSha256);
        Assert.Equal(before.IccSha256, after.IccSha256);
        Assert.Equal(before.XmpNonprotocolSha256, after.XmpNonprotocolSha256);
        Assert.Equal(before.MakernoteNonliveSha256, after.MakernoteNonliveSha256);
        Assert.Equal(beforeHash, await ComputeSha256Async(source));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Transform_ProtocolTailedJpeg_FailsClosedWithoutPublishingOutput()
    {
        string source = ResolveSample("华为-Mate80.jpg");
        using var workspace = new MediaWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "must-not-drop-tail.jpg");

        await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.TransformJpegLosslesslyAsync(
            source, output, transform: 1));
        Assert.False(File.Exists(output));
    }

    [Fact]
    [Trait("Category", "P7-R1-A")]
    [Trait("EvidenceClass", "RealSample-derived Synthetic")]
    public async Task Convert_TruncatedJpeg_FailsWithoutPublishingOutput()
    {
        string source = ResolveSample("华为-Mate80.jpg");
        string sourceFullPath = Path.GetFullPath(source);
        long sourceLength = new FileInfo(sourceFullPath).Length;
        string sourceHashBefore;
        await using (FileStream sample = File.OpenRead(sourceFullPath))
        {
            sourceHashBefore = Convert.ToHexString(await SHA256.HashDataAsync(sample));
        }
        Assert.True(sourceLength >= 1024, "The approved Huawei JPEG sample must contain at least the 1024-byte truncation prefix.");

        using var workspace = new TestFixtureWorkspace();
        string truncated = Path.Combine(workspace.RootDirectory, "truncated.jpg");
        string output = Path.Combine(workspace.RootDirectory, "must-not-publish.heic");
        await using (FileStream input = File.OpenRead(source))
        await using (FileStream destination = File.Create(truncated))
        {
            byte[] prefix = new byte[1024];
            int count = await input.ReadAsync(prefix);
            Assert.Equal(prefix.Length, count);
            await destination.WriteAsync(prefix.AsMemory(0, count));
        }

        string derivedHash;
        await using (FileStream derived = File.OpenRead(truncated))
        {
            derivedHash = Convert.ToHexString(await SHA256.HashDataAsync(derived));
        }

        Exception exception = await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ConvertImageAsync(
            truncated, output, ImageContainer.Heic, quality: 90));
        string sourceHashAfter;
        await using (FileStream sample = File.OpenRead(sourceFullPath))
        {
            sourceHashAfter = Convert.ToHexString(await SHA256.HashDataAsync(sample));
        }
        string[] workspaceFiles = Directory.GetFiles(workspace.RootDirectory, "*", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        Assert.Equal(sourceHashBefore, sourceHashAfter);
        Assert.Equal(sourceLength, new FileInfo(sourceFullPath).Length);
        Assert.Equal(1024, new FileInfo(truncated).Length);
        Assert.False(File.Exists(output));
        Assert.Equal(new[] { Path.GetFullPath(truncated) }, workspaceFiles);
        _output.WriteLine(
            $"R1A_REAL_SAMPLE_DERIVED|sourcePath={sourceFullPath}|sourceBytes={sourceLength}|sourceSha256Before={sourceHashBefore}|sourceSha256After={sourceHashAfter}|derivedBytes=1024|derivedSha256={derivedHash}|operation=NativeMediaService.ConvertImageAsync|result=throws|exceptionType={exception.GetType().FullName}|outputExists=false|workspaceFiles={string.Join(",", workspaceFiles)}");
    }

    [Theory]
    [Trait("Category", "RealSamples")]
    [InlineData(PreservationPolicy.BestEffort)]
    [InlineData(PreservationPolicy.Strict)]
    public async Task Convert_JpegToHeic_ConvertsPixelsAndEmitsTruthfulRecord(PreservationPolicy policy)
    {
        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string sample = await CreateNeutralOrdinaryJpegPrimaryAsync(workspace, "neutral-jpeg-to-heic.jpg");
        string sourceHash = await ComputeSha256Async(sample);

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "image/jpeg",
            ImageContainer = ImageContainer.Jpeg,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new ImageConverter();
        var result = await converter.ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = outputWorkspace.RootDirectory,
            PreservationPolicy = policy
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.True(File.Exists(result.OutputArtifact.Path));
        Assert.True(result.ExecutionRecord.PixelReencoded);
        Assert.True(result.ExecutionRecord.MetadataCopied);
        Assert.Equal(PreservationOutcome.Preserved, result.ExecutionRecord.PreservationOutcome);
        var proof = Assert.IsType<ImageOrdinaryConversionEvidence>(result.ExecutionRecord.OrdinaryConversionEvidence);
        Assert.Equal(sourceHash, proof.SourceSha256);
        Assert.Equal(await ComputeSha256Async(result.OutputArtifact.Path), proof.OutputSha256);
        Assert.Equal(proof.MappedSourceMetadataSha256, proof.OutputMetadataSha256);
        Assert.Equal(1U, proof.OutputOrientation);
        Assert.Equal(policy, result.ExecutionRecord.Truth.PreservationPolicy);
        Assert.False(result.ExecutionRecord.Truth.FallbackOccurred);
        Assert.Equal(ImageContainer.Jpeg, result.ExecutionRecord.InputContainer);
        Assert.Equal(ImageContainer.Heic, result.ExecutionRecord.OutputContainer);
        Assert.Equal(ConversionFactsOrigin.CompatibilityInspectionOrProbe, result.ExecutionRecord.Truth.FactsOrigin);
        Assert.Equal(ConversionOperationKind.LossyReencode, result.ExecutionRecord.Truth.ActualOperationKind);
        Assert.Equal(ConversionComponentOutcome.Reencoded, result.ExecutionRecord.Truth.Pixel);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Metadata);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.Orientation);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.ColorIcc);
        await AssertExifToolOutcomesMatchAsync(sample, result.OutputArtifact.Path, result.ExecutionRecord.Truth,
            mapOrdinaryJpegPrimaryMime: true);

        using var context = NativeContext.Create();
        var facts = new NativeHeicImageInfo
        {
            StructSize = checked((uint)Marshal.SizeOf<NativeHeicImageInfo>())
        };
        NativeResult inspection = NativeMethods.InspectHeicImage(context.Handle, result.OutputArtifact.Path, ref facts);
        context.ThrowIfFailed(inspection);
        Assert.True(facts.Width > 0 && facts.Height > 0);
        Assert.Equal(8u, facts.SourceBitDepth);
        Assert.Equal(1, facts.HasIcc);
        Assert.True(facts.HasNclx == 1 || facts.HasIcc == 1);
        Assert.Equal(sourceHash, await ComputeSha256Async(sample));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_VivoJpegIccIgnoresBytesBeyondDeclaredProfile()
    {
        const string expectedDeclaredIccSha = "D2CA36B1E85BD83C5F257869E63299FE41FBA4334F0404825436FF0883706E7D";
        string source = ResolveSample("vivo双文件.jpg");
        string companion = ResolveSample("vivo双文件.mp4");
        string sourceHash = await ComputeSha256Async(source);
        string companionHash = await ComputeSha256Async(companion);
        SourceMediaFacts sourceFacts = await NativeMediaService.InspectMediaAsync(source, companion);
        Assert.Equal(ImageContainer.Jpeg, sourceFacts.PrimaryImage.Container);
        Assert.Null(sourceFacts.GainMap);

        using var workspace = new TestFixtureWorkspace();
        using var outputWorkspace = new MediaWorkspace();
        string primaryPath = Path.Combine(workspace.RootDirectory, "vivo-primary.jpg");
        await CopyRangeAsync(source, primaryPath,
            sourceFacts.PrimaryImage.ByteOffset, sourceFacts.PrimaryImage.ByteLength);
        var sourceColor = await NativeMediaService.CapturePreservationObservationAsync(
            primaryPath, SourceProtocol.Unknown, ImageContainer.Jpeg);
        Assert.True(sourceColor.HasIcc);
        Assert.False(sourceColor.IccParseError);
        Assert.Equal(expectedDeclaredIccSha, sourceColor.IccSha256);

        var result = await new ImageConverter().ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact
            {
                Path = primaryPath,
                Kind = MediaArtifactKind.PrimaryImage,
                MimeType = "image/jpeg",
                ImageContainer = ImageContainer.Jpeg,
                ByteLength = new FileInfo(primaryPath).Length
            },
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = outputWorkspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.BestEffort
        });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.OutputArtifact);
        Assert.Equal(ConversionComponentOutcome.Preserved, result.ExecutionRecord.Truth.ColorIcc);
        var outputColor = await NativeMediaService.CapturePreservationObservationAsync(
            result.OutputArtifact!.Path, SourceProtocol.Unknown, ImageContainer.Heic);
        Assert.True(outputColor.HasIcc);
        Assert.False(outputColor.IccParseError);
        Assert.Equal(expectedDeclaredIccSha, outputColor.IccSha256);

        NativeHeicPrimaryDecodeInfo decoded = await NativeMediaService.DecodeHeicPrimaryAsync(result.OutputArtifact.Path);
        Assert.Equal((byte)1, decoded.HasIcc);
        Assert.Equal((byte)0, decoded.HasNclx);
        Assert.Equal(sourceHash, await ComputeSha256Async(source));
        Assert.Equal(companionHash, await ComputeSha256Async(companion));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task NativeHeicBackend_EncodesSecondCodecImageForProjectOwnedAuxiliaryAssembly()
    {
        string source = ResolveSample("oppo.jpg");
        string before = await ComputeSha256Async(source);
        using var workspace = new TestFixtureWorkspace();
        string output = Path.Combine(workspace.RootDirectory, "two-coded-images.heic");

        // This deliberately proves codec staging, not an invented GainMap
        // semantic: a project-owned writer must still validate and establish
        // auxC/auxl before this second image can be called an auxiliary.
        NativeHeicEncodedImagesInfo encoded = await NativeMediaService.EncodeHeicPrimaryAndSecondaryJpegsAsync(
            source, source, output, quality: 90);

        Assert.True(File.Exists(output));
        Assert.NotEqual(0u, encoded.PrimaryItemId);
        Assert.NotEqual(0u, encoded.SecondaryItemId);
        Assert.NotEqual(encoded.PrimaryItemId, encoded.SecondaryItemId);
        await AssertReadableByExifToolAsync(output);

        W3IndependentHeifGraph graph = W3IndependentHeifParser.Parse(await File.ReadAllBytesAsync(output));
        Assert.Equal(encoded.PrimaryItemId, graph.PrimaryItemId);
        W3IndependentHeifItem secondary = Assert.Single(graph.Items, item => item.ItemId == encoded.SecondaryItemId);
        Assert.Equal("hvc1", secondary.ItemType);
        Assert.NotEmpty(secondary.Ranges);
        Assert.All(secondary.Ranges, range => Assert.True(range.Length > 0));
        Assert.Empty(graph.Auxiliaries);
        Assert.Equal(before, await ComputeSha256Async(source));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_TruncatedHeic_FailsClosedWithoutPublishingOutputOrMutatingSource()
    {
        string source = ResolveSample("苹果双文件.HEIC");
        string before = await ComputeSha256Async(source);
        using var workspace = new TestFixtureWorkspace();
        string truncated = Path.Combine(workspace.RootDirectory, "truncated.heic");
        string output = Path.Combine(workspace.RootDirectory, "must-not-publish.jpg");
        await using (FileStream input = File.OpenRead(source))
        await using (FileStream destination = File.Create(truncated))
        {
            byte[] prefix = new byte[1024];
            int count = await input.ReadAsync(prefix);
            await destination.WriteAsync(prefix.AsMemory(0, count));
        }

        await Assert.ThrowsAnyAsync<Exception>(() => NativeMediaService.ConvertImageAsync(
            truncated, output, ImageContainer.Jpeg, quality: 90));
        Assert.False(File.Exists(output));
        Assert.Equal(before, await ComputeSha256Async(source));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task HeicConverter_HdrGainMapWithoutP5SemanticEngine_FailsClosedInsteadOfPlainSdrFallback()
    {
        string source = ResolveSample("苹果双文件.HEIC");
        string before = await ComputeSha256Async(source);
        using var workspace = new MediaWorkspace();

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => HeicConverterService.ConvertToJpegAsync(source, workspace.RootDirectory));

        Assert.Contains("plain JPEG fallback is forbidden", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory, "*.jpg", SearchOption.TopDirectoryOnly));
        Assert.Equal(before, await ComputeSha256Async(source));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_RawLiveJpegStrictCrossContainer_RequiresNeutralPreparation()
    {
        string sample = ResolveSample("oppo.jpg");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "image/jpeg",
            ImageContainer = ImageContainer.Jpeg,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new ImageConverter();
        var result = await converter.ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.Strict
        });

        Assert.False(result.Success);
        Assert.Equal(ConversionFailureStage.PolicyRejection, result.ExecutionRecord.Truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.Unsupported, result.ExecutionRecord.Truth.FailureCategory);
        Assert.Null(result.ExecutionRecord.OrdinaryConversionEvidence);
        Assert.Equal(PreservationOutcome.PartiallyPreserved, result.ExecutionRecord.PreservationOutcome);
        Assert.Empty(Directory.EnumerateFiles(workspace.RootDirectory));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Convert_Mp4AsInput_IsNotFalselyIdentifiedAsHeic()
    {
        string sample = ResolveSample("vivo双文件.mp4");
        using var workspace = new MediaWorkspace();

        var artifact = new MediaArtifact
        {
            Path = sample,
            Kind = MediaArtifactKind.PrimaryImage,
            MimeType = "video/mp4",
            ImageContainer = ImageContainer.Unknown,
            ByteLength = new FileInfo(sample).Length
        };

        var converter = new ImageConverter();
        // An MP4 video is never a JPEG/HEIC image input for the Native codec boundary.
        var result = await converter.ConvertAsync(new ImageConversionRequest
        {
            SourceArtifact = artifact,
            TargetContainer = ImageContainer.Heic,
            TargetDirectory = workspace.RootDirectory,
            PreservationPolicy = PreservationPolicy.AllowDiscard
        });

        Assert.False(result.Success);
    }

    private static void ExportP5R3EvidenceArtifactIfRequested(NeutralMediaBundle bundle, string sampleName)
    {
        string? outputDirectory = Environment.GetEnvironmentVariable("LPB_P5_R3_OUTPUT_DIR");
        if (string.IsNullOrWhiteSpace(outputDirectory)) return;

        string outputName = sampleName switch
        {
            "荣耀.jpg" => "honor-jpeg-to-heic.heic",
            "vivo.jpg" => "vivo-jpeg-to-heic.heic",
            "苹果双文件.HEIC" => "apple-heic-to-jpeg.jpg",
            "三星.heic" => "samsung-heic-to-jpeg.jpg",
            _ => throw new InvalidOperationException($"Unexpected P5-R3 evidence source '{sampleName}'.")
        };

        Directory.CreateDirectory(outputDirectory);
        string outputPath = Path.Combine(outputDirectory, outputName);
        if (File.Exists(outputPath))
            throw new IOException($"Refusing to overwrite existing P5-R3 evidence artifact '{outputPath}'.");
        File.Copy(bundle.PrimaryImage.Path, outputPath, overwrite: false);
    }

    private static async Task<string> ComputeSha256Async(string path)
    {
        await using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private sealed class CapturingImageConverter(IImageConverter inner) : IImageConverter
    {
        public ImageConversionRequest? Request { get; private set; }
        public ImageConversionResult? Result { get; private set; }

        public async Task<ImageConversionResult> ConvertAsync(
            ImageConversionRequest request,
            System.Threading.CancellationToken cancellationToken = default)
        {
            Request = request;
            Result = await inner.ConvertAsync(request, cancellationToken);
            return Result;
        }
    }
}

// ==================== Merged from Media/ConverterContractTests.cs ====================

public sealed class ConverterContractTests
{
    [Theory]
    [InlineData(typeof(DllNotFoundException))]
    [InlineData(typeof(EntryPointNotFoundException))]
    [InlineData(typeof(BadImageFormatException))]
    public void NativeLoadFailures_AreRecognizedAsBackendUnavailable(Type exceptionType)
    {
        Exception exception = (Exception)Activator.CreateInstance(exceptionType)!;
        Assert.True(IsBackendUnavailable(typeof(ImageConverter), exception));
        Assert.True(IsBackendUnavailable(typeof(VideoConverter), exception));
    }

    [Fact]
    public void ExecutionTruth_DefaultsToNoFallbackAndNoFailure()
    {
        var truth = new ConversionExecutionTruth();
        Assert.False(truth.FallbackAllowed);
        Assert.False(truth.FallbackOccurred);
        Assert.Equal(ConversionFailureStage.None, truth.FailureStage);
        Assert.Equal(ConversionFailureCategory.None, truth.FailureCategory);
    }

    [Fact]
    public void PublicConversionModels_DoNotExposeInteropOrProviderSpecificTypes()
    {
        Type[] publicModels = [typeof(ImageConversionRequest), typeof(ImageExecutionRecord), typeof(VideoConversionRequest), typeof(VideoExecutionRecord), typeof(ConversionExecutionTruth)];
        foreach (Type model in publicModels)
        {
            foreach (var property in model.GetProperties())
            {
                Assert.DoesNotContain("Interop", property.PropertyType.Namespace ?? string.Empty, StringComparison.Ordinal);
                Assert.DoesNotContain("libheif", property.PropertyType.FullName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("MediaFoundation", property.PropertyType.FullName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void GainMapBinding_CannotBeConstructedOrRewrittenByExternalCallers()
    {
        Type binding = typeof(ImageHdrGainMapSourceBinding);

        Assert.Empty(binding.GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.All(binding.GetProperties(BindingFlags.Public | BindingFlags.Instance), property =>
            Assert.False(property.SetMethod?.IsPublic == true, $"{property.Name} must be read-only."));
    }

    [Fact]
    public void ImageTransformRequest_DefaultsToBackendNeutralNone()
    {
        var request = new ImageConversionRequest
        {
            SourceArtifact = new MediaArtifact { Path = "source.jpg", Kind = MediaArtifactKind.PrimaryImage },
            TargetContainer = ImageContainer.Jpeg,
            TargetDirectory = "output"
        };

        Assert.Equal(ImageTransformKind.None, request.Transform);
        Assert.Equal(
            [
                ImageTransformKind.None,
                ImageTransformKind.Rotate90,
                ImageTransformKind.Rotate180,
                ImageTransformKind.Rotate270,
                ImageTransformKind.FlipHorizontal,
                ImageTransformKind.FlipVertical,
                ImageTransformKind.Transpose,
                ImageTransformKind.Transverse
            ],
            Enum.GetValues<ImageTransformKind>());
    }

    [Fact]
    public void PreservationAggregateCannotBePreservedWhenRequiredComponentsAreNotEvaluated()
    {
        var truth = new ConversionExecutionTruth
        {
            Metadata = ConversionComponentOutcome.NotEvaluated,
            ColorIcc = ConversionComponentOutcome.NotEvaluated,
            Audio = ConversionComponentOutcome.NotEvaluated,
            Timing = ConversionComponentOutcome.NotEvaluated,
            Orientation = ConversionComponentOutcome.NotEvaluated,
            PreservationOutcome = PreservationOutcome.PartiallyPreserved
        };

        Assert.NotEqual(PreservationOutcome.Preserved, truth.PreservationOutcome);
    }

    private static bool IsBackendUnavailable(Type converterType, Exception exception)
    {
        MethodInfo classifier = converterType.GetMethod(
            "IsBackendUnavailable",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return Assert.IsType<bool>(classifier.Invoke(null, [exception]));
    }
}

// ==================== Merged from Media/AuxiliaryChannelContractTests.cs ====================

public sealed unsafe class AuxiliaryChannelContractTests
{
    [Fact]
    [Trait("Category", "Extractor")]
    public void MultipleAuxiliaryItems_PreserveIndependentIdentityAndRelationship()
    {
        SourceMediaFacts facts = CreateFacts(
            CreateAuxiliary(1, 4096, 128, "Thumbnail", "aux:thumbnail", "thumb-rel"),
            CreateAuxiliary(2, 4224, 128, "Depth", "aux:depth", "depth-rel"));

        NativeSourceMediaFacts native = NativeMediaService.MapToNativeFacts(facts);

        Assert.Equal(2u, native.AuxiliaryCount);
        Assert.Equal(0, native.Auxiliary0.SourceIndex);
        Assert.Equal(0, native.Auxiliary1.SourceIndex);
        Assert.Equal(1u, native.Auxiliary0.ItemId);
        Assert.Equal(2u, native.Auxiliary1.ItemId);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public void DuplicateStableIdentity_FailsClosedBeforeNativeMapping()
    {
        SourceMediaFacts facts = CreateFacts(
            CreateAuxiliary(1, 4096, 128, "Thumbnail", "aux:duplicate", "thumb-rel"),
            CreateAuxiliary(2, 4224, 128, "Depth", "aux:duplicate", "depth-rel"));

        ExtractionException error = Assert.Throws<ExtractionException>(
            () => NativeMediaService.MapToNativeFacts(facts));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, error.Category);
        Assert.Contains("stable identity", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public void ReorderedGainMapRelationship_WithoutRebindingIndex_FailsClosed()
    {
        AuxiliaryMediaFacts gainMap = CreateAuxiliary(
            7,
            8192,
            256,
            "GainMap",
            "aux:gainmap",
            "urn:test:gainmap") with
        {
            Representation = AuxiliaryRepresentation.Materialized
        };
        AuxiliaryMediaFacts thumbnail = CreateAuxiliary(
            8,
            8448,
            128,
            "Thumbnail",
            "aux:thumbnail",
            "thumb-rel");

        SourceMediaFacts facts = CreateFacts(gainMap, thumbnail) with
        {
            GainMap = new GainMapFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                Representation = AuxiliaryRepresentation.Materialized,
                Ownership = AuxiliaryOwnership.Primary,
                OwnerArtifactRole = MediaArtifactKind.PrimaryImage,
                AuxiliaryIndex = 0,
                ItemId = gainMap.ItemId,
                ByteOffset = gainMap.ByteOffset,
                ByteLength = gainMap.ByteLength,
                Relationship = gainMap.Relationship
            }
        };

        SourceMediaFacts reordered = facts with
        {
            AuxiliaryItems = new[] { thumbnail, gainMap }
        };

        ExtractionException error = Assert.Throws<ExtractionException>(
            () => NativeMediaService.MapToNativeFacts(reordered));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, error.Category);
        Assert.Contains("GainMap", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public void GainMapRepresentationMismatch_FailsClosed()
    {
        AuxiliaryMediaFacts gainMap = CreateAuxiliary(
            9,
            8192,
            256,
            "GainMap",
            "aux:gainmap-representation",
            "urn:test:gainmap") with
        {
            Representation = AuxiliaryRepresentation.Embedded
        };

        SourceMediaFacts facts = CreateFacts(gainMap) with
        {
            GainMap = new GainMapFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                Representation = AuxiliaryRepresentation.Materialized,
                Ownership = AuxiliaryOwnership.Primary,
                OwnerArtifactRole = MediaArtifactKind.PrimaryImage,
                AuxiliaryIndex = 0,
                ItemId = gainMap.ItemId,
                ByteOffset = gainMap.ByteOffset,
                ByteLength = gainMap.ByteLength,
                Relationship = gainMap.Relationship
            }
        };

        ExtractionException error = Assert.Throws<ExtractionException>(
            () => NativeMediaService.MapToNativeFacts(facts));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, error.Category);
        Assert.Contains("GainMap", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public void AuxiliaryOwnerMismatch_FailsClosed()
    {
        AuxiliaryMediaFacts invalid = CreateAuxiliary(
            3,
            4096,
            128,
            "Depth",
            "aux:depth",
            "depth-rel") with
        {
            Ownership = AuxiliaryOwnership.Auxiliary,
            OwnerIdentity = "primary:0"
        };

        ExtractionException error = Assert.Throws<ExtractionException>(
            () => NativeMediaService.MapToNativeFacts(CreateFacts(invalid)));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, error.Category);
        Assert.Contains("owner", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Extractor")]
    public void EmbeddedAndMaterializedDuplicateSourceRelationship_FailsClosed()
    {
        AuxiliaryMediaFacts embedded = CreateAuxiliary(
            4,
            4096,
            128,
            "Thumbnail",
            "aux:embedded-thumbnail",
            "thumbnail-rel");
        AuxiliaryMediaFacts materialized = embedded with
        {
            ItemId = 5,
            StableIdentity = "aux:materialized-thumbnail",
            Representation = AuxiliaryRepresentation.Materialized
        };

        ExtractionException error = Assert.Throws<ExtractionException>(
            () => NativeMediaService.MapToNativeFacts(CreateFacts(embedded, materialized)));

        Assert.Equal(ExtractionFailureCategory.InvalidFacts, error.Category);
        Assert.Contains("source range", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static SourceMediaFacts CreateFacts(params AuxiliaryMediaFacts[] auxiliaryItems) =>
        new()
        {
            Protocol = SourceProtocol.NonLive,
            PrimaryImage = new ImageFacts
            {
                IsPresent = true,
                Container = ImageContainer.Jpeg,
                ByteOffset = 0,
                ByteLength = 4096
            },
            AuxiliaryItems = auxiliaryItems,
            PrimarySha256 = new string('1', 64)
        };

    private static AuxiliaryMediaFacts CreateAuxiliary(
        uint itemId,
        long offset,
        long length,
        string semantic,
        string stableIdentity,
        string relationship) =>
        new()
        {
            IsPresent = true,
            Container = ImageContainer.Jpeg,
            Representation = AuxiliaryRepresentation.Embedded,
            Ownership = AuxiliaryOwnership.Primary,
            ItemId = itemId,
            ByteOffset = offset,
            ByteLength = length,
            Relationship = relationship,
            StableIdentity = stableIdentity,
            Semantic = semantic,
            OwnerIdentity = "primary:0",
            Sha256 = itemId.ToString("X").PadLeft(64, '0'),
            Codec = AuxiliaryCodec.Jpeg,
            SourceIndex = 0
        };
}

// ==================== Merged from Media/P5FacadeRegressionTests.cs ====================

public sealed class P5FacadeRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImagePublication_ChangedContent_RejectsWithoutTouchingCallerFile(bool changeLength)
    {
        using var workspace = new TestFixtureWorkspace();
        string staged = Path.Combine(workspace.RootDirectory, "img-conv-change.jpg");
        string final = Path.Combine(workspace.RootDirectory, "final.jpg");
        File.WriteAllBytes(staged, [1, 2, 3, 4]);
        var artifact = new MediaArtifact { Path = staged, Kind = MediaArtifactKind.PrimaryImage,
            FileIdentity = WindowsFileIdentity.Capture(staged), ByteLength = 4, Sha256 = Hash(staged) };
        File.WriteAllBytes(final, [8, 9]);
        File.WriteAllBytes(staged, changeLength ? [5, 6, 7] : [5, 6, 7, 8]);
        Assert.Throws<IOException>(() => ConverterArtifactPublisher.PublishNoReplace(artifact, final));
        Assert.Equal(new byte[] { 8, 9 }, File.ReadAllBytes(final));
        Assert.False(File.Exists(staged));
        Assert.Single(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    public void ImagePublication_CancelledAtCommit_CleansStageAndPreservesCancellation()
    {
        using var workspace = new TestFixtureWorkspace();
        string staged = Path.Combine(workspace.RootDirectory, "img-conv-cancel.jpg");
        string final = Path.Combine(workspace.RootDirectory, "final.jpg");
        File.WriteAllBytes(staged, [1, 2, 3, 4]);
        var artifact = new MediaArtifact { Path = staged, Kind = MediaArtifactKind.PrimaryImage,
            FileIdentity = WindowsFileIdentity.Capture(staged), ByteLength = 4, Sha256 = Hash(staged) };
        using var cts = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ConverterArtifactPublisher.PublishNoReplace(artifact, final, cts.Token, cts.Cancel));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Theory]
    [InlineData("荣耀.jpg")]
    [InlineData("vivo.jpg")]
    [Trait("Category", "RealSamples")]
    public async Task NativeOrdinaryImageConversion_CannotDiscardEmbeddedGainMap(string filename)
    {
        using var workspace = new TestFixtureWorkspace();
        string source = TestSampleResolver.ResolveSample(filename);
        string before = Hash(source);
        string output = Path.Combine(workspace.RootDirectory, "ordinary.heic");
        Assert.True((await NativeMediaService.InspectMediaAsync(source)).GainMap?.IsPresent);
        Exception? failure = await Record.ExceptionAsync(() =>
            NativeMediaService.ConvertImageAsync(source, output, ImageContainer.Heic, 90));
        Assert.NotNull(failure);
        Assert.Contains("semantic", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
        Assert.Equal(before, Hash(source));
    }

    [Fact]
    public async Task ImageExport_InvalidQuality_IsRejectedBeforeOpeningSource()
    {
        using var workspace = new TestFixtureWorkspace();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ImageFormatService.ConvertImageAsync(
            Path.Combine(workspace.RootDirectory, "missing.jpg"),
            Path.Combine(workspace.RootDirectory, "output.heic"), quality: 0));
        Assert.Empty(Directory.GetFiles(workspace.RootDirectory));
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task ImageExport_RequestedQuality_ChangesActualCrossContainerOutput()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = TestSampleResolver.ResolveSample("oppo.jpg");
        string before = Hash(source);
        string low = Path.Combine(workspace.RootDirectory, "low.heic");
        string high = Path.Combine(workspace.RootDirectory, "high.heic");
        await ImageFormatService.ConvertImageAsync(source, low, quality: 10);
        await ImageFormatService.ConvertImageAsync(source, high, quality: 95);
        Assert.NotEqual(Hash(low), Hash(high));
        Assert.True(new FileInfo(low).Length < new FileInfo(high).Length,
            "The requested lower quality must reach the encoder rather than using one fixed quality.");
        Assert.Equal(before, Hash(source));
    }

    [Fact]
    [Trait("Category", "Synthetic")]
    public async Task HeicFacade_HighBitDepthSdrCollision_DoesNotDeleteExistingCallerDestination()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = Path.Combine(workspace.RootDirectory, "source.heic");
        File.Copy(TestSampleResolver.ResolveSyntheticFixture("tenbit-main10-sdr.heic"), source);
        string destination = Path.ChangeExtension(source, ".jpg");
        byte[] original = [1, 3, 5, 7, 9];
        File.WriteAllBytes(destination, original);
        string before = Hash(source);

        await Assert.ThrowsAnyAsync<Exception>(() => HeicConverterService.ConvertToJpegAsync(source));

        Assert.True(File.Exists(destination), "A rejected conversion deleted the caller's existing file.");
        Assert.Equal(original, File.ReadAllBytes(destination));
        Assert.Equal(before, Hash(source));
        Assert.Equal(2, Directory.GetFiles(workspace.RootDirectory).Length);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task HeicFacade_SuccessfulEncode_CollisionPreservesDestinationAndCleansStage()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = await CreateOrdinaryHeicAsync(workspace.RootDirectory);
        string destination = Path.ChangeExtension(source, ".jpg");
        byte[] original = [2, 4, 6, 8];
        File.WriteAllBytes(destination, original);

        await Assert.ThrowsAnyAsync<Exception>(() => HeicConverterService.ConvertToJpegAsync(source));

        Assert.True(File.Exists(destination), "No-replace failure deleted the caller's existing file.");
        Assert.Equal(original, File.ReadAllBytes(destination));
        Assert.Equal(2, Directory.GetFiles(workspace.RootDirectory).Length);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task HeicFacade_OrdinaryRoutes_UseValidatedArtifactsWithoutChangingSources()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = await CreateOrdinaryHeicAsync(workspace.RootDirectory);
        string sourceHash = Hash(source);
        string jpeg = await HeicConverterService.ConvertToJpegAsync(source);
        Assert.Equal(Path.ChangeExtension(source, ".jpg"), jpeg);
        Assert.Equal(ImageContainer.Jpeg, (await NativeMediaService.InspectMediaAsync(jpeg)).PrimaryImage.Container);
        string jpegHash = Hash(jpeg);
        string heic = await HeicConverterService.ConvertToHeicAsync(jpeg, workspace.RootDirectory);
        Assert.Equal(ImageContainer.Heic, (await NativeMediaService.InspectMediaAsync(heic)).PrimaryImage.Container);
        Assert.Equal(sourceHash, Hash(source));
        Assert.Equal(jpegHash, Hash(jpeg));
        Assert.Equal(3, Directory.GetFiles(workspace.RootDirectory).Length);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task HeicFacade_AlreadyCancelled_DoesNotTouchDestination()
    {
        using var workspace = new TestFixtureWorkspace();
        string source = await CreateOrdinaryHeicAsync(workspace.RootDirectory);
        string destination = Path.ChangeExtension(source, ".jpg");
        File.WriteAllBytes(destination, [7, 8, 9]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => HeicConverterService.ConvertToJpegAsync(source, cts.Token));
        Assert.Equal(new byte[] { 7, 8, 9 }, File.ReadAllBytes(destination));
        Assert.Equal(2, Directory.GetFiles(workspace.RootDirectory).Length);
    }

    private static async Task<string> CreateOrdinaryHeicAsync(string directory)
    {
        string input = TestSampleResolver.ResolveSample("苹果-双文件.JPG");
        string output = Path.Combine(directory, "ordinary.heic");
        Assert.True(await NativeMediaService.ConvertImageAsync(input, output, ImageContainer.Heic, 90));
        Assert.Null((await NativeMediaService.InspectMediaAsync(output)).GainMap);
        return output;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}

// ==================== Merged from Media/P5R6ConverterIntegrationTests.cs ====================

public sealed class P5R6ConverterIntegrationTests
{
    private static readonly MergeCell[] MergeCells =
    [
        // TargetProtocol.MotionPhotoFusion (0) remains a hidden placeholder (FRZ-05B) and is unsupported in OutputProfile.
        new(1, 0, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy),
        new(1, 1, ImageContainer.Jpeg, VideoContainer.Mov, VideoCodec.Copy),
        new(2, 0, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy),
        new(2, 1, ImageContainer.Jpeg, VideoContainer.Mov, VideoCodec.Copy),
        new(2, 3, ImageContainer.Heic, VideoContainer.Mov, VideoCodec.Copy),
        new(3, 0, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy),
        new(4, 0, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy),
        new(5, 0, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy),
        new(5, 2, ImageContainer.Heic, VideoContainer.Mp4, VideoCodec.Copy),
        new(6, 0, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy),
        new(6, 2, ImageContainer.Heic, VideoContainer.Mp4, VideoCodec.Copy),
        new(6, 4, ImageContainer.Heic, VideoContainer.Mp4, VideoCodec.Hevc),
        // d1ebad7f added structured AppleLivePhoto (7) and VivoLegacyDualFile (8) to OutputProfile/ProtocolFormatMatrix.
        new(7, 1, ImageContainer.Jpeg, VideoContainer.Mov, VideoCodec.Copy),
        new(7, 3, ImageContainer.Heic, VideoContainer.Mov, VideoCodec.Copy),
        new(8, 0, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy)
    ];

    private static readonly SplitCell[] SplitCells =
    [
        new(0, 0, ImageContainer.Unknown, VideoContainer.Unknown, VideoCodec.Copy),
        new(0, 1, ImageContainer.Jpeg, VideoContainer.Mov, VideoCodec.Hevc),
        new(0, 2, ImageContainer.Heic, VideoContainer.Mov, VideoCodec.Hevc),
        new(0, 3, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.H264),
        // d1ebad7f (OutputProfile.cs:101-103): Apple/Vivo split protocols delegate to OutputProfile (VideoCodec.Copy).
        new(1, 1, ImageContainer.Jpeg, VideoContainer.Mov, VideoCodec.Copy),
        new(1, 2, ImageContainer.Heic, VideoContainer.Mov, VideoCodec.Copy),
        new(2, 3, ImageContainer.Jpeg, VideoContainer.Mp4, VideoCodec.Copy)
    ];

    public static IEnumerable<object[]> MergeAvailableRows => MergeCells.Select(static cell =>
        new object[] { cell.ProtocolIndex, cell.FormatIndex, cell.ImageContainer, cell.VideoContainer, cell.VideoCodec });

    public static IEnumerable<object[]> SplitAvailableRows => SplitCells.Select(static cell =>
        new object[] { cell.ProtocolIndex, cell.FormatIndex, cell.ImageContainer, cell.VideoContainer, cell.VideoCodec });

    public static IEnumerable<object[]> MergeUnavailableRows => GetUnavailableRows(ProtocolFormatMatrix.Matrix);

    public static IEnumerable<object[]> SplitUnavailableRows => GetUnavailableRows(ProtocolFormatMatrix.SplitMatrix);

    [Theory]
    [MemberData(nameof(MergeAvailableRows))]
    public void P5R6_MergeAvailableCell_MapsToFrozenRequirement(
        int protocolIndex,
        int formatIndex,
        ImageContainer expectedImageContainer,
        VideoContainer expectedVideoContainer,
        VideoCodec expectedVideoCodec)
    {
        Assert.True(ProtocolFormatMatrix.IsAvailable(protocolIndex, formatIndex));

        MediaFormatRequirement requirement = ProtocolMediaRequirements.GetMergeRequirement(protocolIndex, formatIndex);

        Assert.Equal(expectedImageContainer, requirement.ImageContainer);
        Assert.Equal(expectedVideoContainer, requirement.VideoContainer);
        Assert.Equal(expectedVideoCodec, requirement.VideoCodec);
        Assert.Null(requirement.TargetFps);
    }

    [Theory]
    [MemberData(nameof(SplitAvailableRows))]
    public void P5R6_SplitAvailableCell_MapsToFrozenRequirement(
        int protocolIndex,
        int formatIndex,
        ImageContainer expectedImageContainer,
        VideoContainer expectedVideoContainer,
        VideoCodec expectedVideoCodec)
    {
        Assert.True(ProtocolFormatMatrix.IsSplitAvailable(protocolIndex, formatIndex));

        MediaFormatRequirement requirement = ProtocolMediaRequirements.GetSplitRequirement(protocolIndex, formatIndex);

        Assert.Equal(expectedImageContainer, requirement.ImageContainer);
        Assert.Equal(expectedVideoContainer, requirement.VideoContainer);
        Assert.Equal(expectedVideoCodec, requirement.VideoCodec);
        Assert.Null(requirement.TargetFps);
        if (formatIndex == ProtocolFormatMatrix.SplitFormatKeep)
        {
            Assert.True(requirement.KeepSourceIfSame);
        }
    }

    [Fact]
    public void P5R6_MergeAvailableSet_MatchesFrozenFourteenCells()
    {
        // ProtocolFormatMatrix.Matrix keeps 9 protocol rows (index 0 is the hidden MotionPhotoFusion placeholder,
        // returning false for all formats -> 15 genuinely writable cells across protocols 1..8).
        Assert.Equal(9, ProtocolFormatMatrix.Matrix.Length);
        Assert.Equal(Enumerable.Repeat(5, 9), ProtocolFormatMatrix.Matrix.Select(static row => row.Length));

        (int ProtocolIndex, int FormatIndex)[] expected = MergeCells
            .Select(static cell => (cell.ProtocolIndex, cell.FormatIndex))
            .OrderBy(static cell => cell.ProtocolIndex)
            .ThenBy(static cell => cell.FormatIndex)
            .ToArray();
        (int ProtocolIndex, int FormatIndex)[] actual = GetAvailableCells(ProtocolFormatMatrix.Matrix);

        Assert.Equal(15, actual.Length);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void P5R6_SplitAvailableSet_MatchesFrozenSevenCells()
    {
        Assert.Equal(3, ProtocolFormatMatrix.SplitMatrix.Length);
        Assert.Equal(new[] { 4, 4, 4 }, ProtocolFormatMatrix.SplitMatrix.Select(static row => row.Length));

        (int ProtocolIndex, int FormatIndex)[] expected = SplitCells
            .Select(static cell => (cell.ProtocolIndex, cell.FormatIndex))
            .OrderBy(static cell => cell.ProtocolIndex)
            .ThenBy(static cell => cell.FormatIndex)
            .ToArray();
        (int ProtocolIndex, int FormatIndex)[] actual = GetAvailableCells(ProtocolFormatMatrix.SplitMatrix);

        Assert.Equal(7, actual.Length);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(MergeUnavailableRows))]
    public void P5R6_MergeUnavailableInRangeCell_Rejects(int protocolIndex, int formatIndex)
    {
        Assert.False(ProtocolFormatMatrix.IsAvailable(protocolIndex, formatIndex));
        Assert.ThrowsAny<System.ArgumentException>(() =>
            ProtocolMediaRequirements.GetMergeRequirement(protocolIndex, formatIndex));
    }

    [Theory]
    [MemberData(nameof(SplitUnavailableRows))]
    public void P5R6_SplitUnavailableInRangeCell_Rejects(int protocolIndex, int formatIndex)
    {
        Assert.False(ProtocolFormatMatrix.IsSplitAvailable(protocolIndex, formatIndex));
        Assert.ThrowsAny<System.ArgumentException>(() =>
            ProtocolMediaRequirements.GetSplitRequirement(protocolIndex, formatIndex));
    }

    [Fact]
    public void P5R6_MergeRepresentativeOutOfRangeIndices_Reject()
    {
        Assert.ThrowsAny<System.ArgumentException>(() => ProtocolMediaRequirements.GetMergeRequirement(-1, 0));
        Assert.ThrowsAny<System.ArgumentException>(() => ProtocolMediaRequirements.GetMergeRequirement(0, -1));
        Assert.ThrowsAny<System.ArgumentException>(() =>
            ProtocolMediaRequirements.GetMergeRequirement(ProtocolFormatMatrix.Matrix.Length, 0));
        Assert.ThrowsAny<System.ArgumentException>(() =>
            ProtocolMediaRequirements.GetMergeRequirement(0, ProtocolFormatMatrix.Matrix[0].Length));
    }

    [Fact]
    public void P5R6_SplitRepresentativeOutOfRangeIndices_Reject()
    {
        Assert.ThrowsAny<System.ArgumentException>(() => ProtocolMediaRequirements.GetSplitRequirement(-1, 0));
        Assert.ThrowsAny<System.ArgumentException>(() => ProtocolMediaRequirements.GetSplitRequirement(0, -1));
        Assert.ThrowsAny<System.ArgumentException>(() =>
            ProtocolMediaRequirements.GetSplitRequirement(ProtocolFormatMatrix.SplitMatrix.Length, 0));
        Assert.ThrowsAny<System.ArgumentException>(() =>
            ProtocolMediaRequirements.GetSplitRequirement(0, ProtocolFormatMatrix.SplitMatrix[0].Length));
    }

    [Fact]
    public void P5R6_MergeEqualTypedRequirements_AreProtocolIndexIndependent()
    {
        foreach (IGrouping<(ImageContainer, VideoContainer, VideoCodec), MergeCell> group in MergeCells
                     .GroupBy(static cell => (cell.ImageContainer, cell.VideoContainer, cell.VideoCodec)))
        {
            RequirementShape[] actualShapes = group
                .Select(static cell => ToShape(ProtocolMediaRequirements.GetMergeRequirement(cell.ProtocolIndex, cell.FormatIndex)))
                .Distinct()
                .ToArray();

            Assert.Single(actualShapes);
        }
    }

    [Fact]
    public void P5R6_SplitEqualTypedRequirements_AreProtocolIndexIndependent()
    {
        foreach (IGrouping<(ImageContainer, VideoContainer, VideoCodec), SplitCell> group in SplitCells
                     .GroupBy(static cell => (cell.ImageContainer, cell.VideoContainer, cell.VideoCodec)))
        {
            RequirementShape[] actualShapes = group
                .Select(static cell => ToShape(ProtocolMediaRequirements.GetSplitRequirement(cell.ProtocolIndex, cell.FormatIndex)))
                .Distinct()
                .ToArray();

            Assert.Single(actualShapes);
        }
    }

    private static IEnumerable<object[]> GetUnavailableRows(bool[][] matrix)
    {
        for (int protocolIndex = 0; protocolIndex < matrix.Length; protocolIndex++)
        {
            for (int formatIndex = 0; formatIndex < matrix[protocolIndex].Length; formatIndex++)
            {
                if (!matrix[protocolIndex][formatIndex])
                {
                    yield return new object[] { protocolIndex, formatIndex };
                }
            }
        }
    }

    private static (int ProtocolIndex, int FormatIndex)[] GetAvailableCells(bool[][] matrix)
    {
        var cells = new List<(int ProtocolIndex, int FormatIndex)>();
        for (int protocolIndex = 0; protocolIndex < matrix.Length; protocolIndex++)
        {
            for (int formatIndex = 0; formatIndex < matrix[protocolIndex].Length; formatIndex++)
            {
                if (matrix[protocolIndex][formatIndex])
                {
                    cells.Add((protocolIndex, formatIndex));
                }
            }
        }

        return cells.ToArray();
    }

    private static RequirementShape ToShape(MediaFormatRequirement requirement) =>
        new(requirement.ImageContainer, requirement.VideoContainer, requirement.VideoCodec, requirement.TargetFps);

    private readonly record struct RequirementShape(
        ImageContainer ImageContainer,
        VideoContainer VideoContainer,
        VideoCodec VideoCodec,
        int? TargetFps);

    private sealed record MergeCell(
        int ProtocolIndex,
        int FormatIndex,
        ImageContainer ImageContainer,
        VideoContainer VideoContainer,
        VideoCodec VideoCodec);

    private sealed record SplitCell(
        int ProtocolIndex,
        int FormatIndex,
        ImageContainer ImageContainer,
        VideoContainer VideoContainer,
        VideoCodec VideoCodec);
}
