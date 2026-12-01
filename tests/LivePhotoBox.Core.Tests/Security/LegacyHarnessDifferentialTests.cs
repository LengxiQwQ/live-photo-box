using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System;
using LivePhotoBox.Core.Tests.Protocols;
using LivePhotoBox.Interop;
using LivePhotoBox.Models;
using LivePhotoBox.Services.Protocols;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests;

// ==================== Merged from Mp4MdtaKeyStripperDifferentialTests.cs ====================

[Trait("Evidence", "HistoricalAlgorithm")]
public sealed class Mp4MdtaKeyStripperDifferentialTests
{
    private static byte[] BuildBox(byte[] type, byte[] payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        type.CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    private static byte[] BuildBox(string type, byte[] payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        box[4] = (byte)type[0];
        box[5] = (byte)type[1];
        box[6] = (byte)type[2];
        box[7] = (byte)type[3];
        payload.CopyTo(box, 8);
        return box;
    }

    private static byte[] BuildFullBox(string type, byte version, uint flags, byte[] payload)
    {
        byte[] fullPayload = new byte[4 + payload.Length];
        fullPayload[0] = version;
        fullPayload[1] = (byte)(flags >> 16);
        fullPayload[2] = (byte)(flags >> 8);
        fullPayload[3] = (byte)flags;
        payload.CopyTo(fullPayload, 4);
        return BuildBox(type, fullPayload);
    }

    [Fact]
    public void StripStsdTracks_IsByteIdenticalToLegacyParser()
    {
        // Construct a valid metadata trak with tkhd and mebx
        byte[] keyName = Encoding.UTF8.GetBytes("com.apple.quicktime.live-photo-info");
        byte[] keydPayload = [.. Encoding.ASCII.GetBytes("mdta"), .. keyName];
        byte[] keyd = BuildBox("keyd", keydPayload);
        byte[] keyItem = BuildBox(new byte[] { 0, 0, 0, 1 }, keyd);
        byte[] keys = BuildBox("keys", keyItem);
        
        byte[] mebxPayload = [0, 0, 0, 0, 0, 0, 0, 1, .. keys];
        byte[] mebx = BuildBox("mebx", mebxPayload);
        
        byte[] stsdPayload = [0, 0, 0, 1, .. mebx];
        byte[] stsd = BuildFullBox("stsd", 0, 0, stsdPayload);
        byte[] stbl = BuildBox("stbl", stsd);
        
        byte[] hdlrPayload = new byte[20];
        hdlrPayload[4] = (byte)'m';
        hdlrPayload[5] = (byte)'e';
        hdlrPayload[6] = (byte)'t';
        hdlrPayload[7] = (byte)'a';
        byte[] hdlr = BuildFullBox("hdlr", 0, 0, hdlrPayload);

        byte[] minf = BuildBox("minf", stbl);
        byte[] mdia = BuildBox("mdia", [.. hdlr, .. minf]);
        
        byte[] tkhdPayload1 = new byte[92];
        BinaryPrimitives.WriteUInt32BigEndian(tkhdPayload1.AsSpan(8), 1);
        byte[] tkhd1 = BuildFullBox("tkhd", 0, 0, tkhdPayload1);
        byte[] trak = BuildBox("trak", [.. tkhd1, .. mdia]);

        byte[] tkhdPayload2 = new byte[92];
        BinaryPrimitives.WriteUInt32BigEndian(tkhdPayload2.AsSpan(8), 2);
        byte[] tkhd2 = BuildFullBox("tkhd", 0, 0, tkhdPayload2);
        
        byte[] hdlrPayloadVide = new byte[20];
        hdlrPayloadVide[4] = (byte)'v';
        hdlrPayloadVide[5] = (byte)'i';
        hdlrPayloadVide[6] = (byte)'d';
        hdlrPayloadVide[7] = (byte)'e';
        byte[] hdlrVide = BuildFullBox("hdlr", 0, 0, hdlrPayloadVide);
        byte[] mdiaVide = BuildBox("mdia", [.. hdlrVide, .. BuildBox("minf", [])]);
        byte[] trakKeep = BuildBox("trak", [.. tkhd2, .. mdiaVide]);

        byte[] moov = BuildBox("moov", [.. trakKeep, .. trak]);
        byte[] fileData = [.. BuildBox("ftyp", new byte[16]), .. moov, .. new byte[100]];

        bool nativeSuccess = Interop.NativeMp4MdtaKeyStripper.TryStripTracks(
            fileData, ["com.apple.quicktime.live-photo-info"], out byte[]? nativeResult, out string? nativeError);

        // We run the legacy manually by invoking it on a file and bypassing Native.
        // But since TryStripTracks currently tries Native first, we'll temporarly rename or just use reflection to call StripTracksWithKeys
        var legacyMethod = typeof(LegacyMp4MdtaKeyStripper).GetMethod("StripTracksWithKeys", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        byte[]? legacyResult = (byte[]?)legacyMethod!.Invoke(null, new object[] { fileData, new string[] { "com.apple.quicktime.live-photo-info" } });

        Assert.True(nativeSuccess, nativeError);
        Assert.NotNull(legacyResult);
        Assert.Equal(legacyResult, nativeResult);
    }
}

// ==================== Merged from VivoNativeMetadataDifferentialTests.cs ====================

[Trait("Evidence", "HistoricalAlgorithm")]
public sealed class VivoNativeMetadataDifferentialTests
{
    private static readonly byte[] Json = Encoding.UTF8.GetBytes(
        "vivo{\"com.android.camera.imageTime\":39," +
        "\"com.android.camera.livephoto\":\"00112233445566778899aabbccdd\"," +
        "\"version\":2104}");

    [Fact]
    public void ImageAppend_IsByteIdenticalToLegacyWriter()
    {
        byte[] input = [0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9];
        byte[] expected = [.. input, .. BuildLegacyTail(Json)];

        Assert.True(TestVivoLegacyMetadata.TryRewriteImage(
            input, Json, replaceExisting: false, out byte[] actual, out string? error), error);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void EditedImageReplacement_IsByteIdenticalToLegacyWriter()
    {
        byte[] prefix = [0xFF, 0xD8, 0x33, 0x44, 0xFF, 0xD9];
        byte[] oldJson = Encoding.UTF8.GetBytes(
            "vivo{\"com.android.camera.livephoto\":\"old-id\",\"version\":2104}");
        byte[] input = [.. prefix, .. BuildLegacyTail(oldJson)];
        byte[] expected = [.. prefix, .. BuildLegacyTail(Json)];

        Assert.True(TestVivoLegacyMetadata.TryRewriteImage(
            input, Json, replaceExisting: true, out byte[] actual, out string? error), error);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void EditedImageReplacement_DoesNotTruncateAnUnrelatedVivoMarker()
    {
        byte[] prefix = [0xFF, 0xD8, .. "ordinary vivo{ text"u8, 0xFF, 0xD9];
        byte[] input = [.. prefix];

        Assert.True(TestVivoLegacyMetadata.TryRewriteImage(
            input, Json, replaceExisting: true, out byte[] actual, out string? error), error);
        Assert.Equal(input, actual.AsSpan(0, input.Length).ToArray());
        Assert.Equal(BuildLegacyTail(Json), actual.AsSpan(input.Length).ToArray());
    }

    [Fact]
    public void VideoUuidReplacementAndChunkOffset_IsByteIdenticalToLegacyWriter()
    {
        byte[] oldJson = Encoding.UTF8.GetBytes(
            "vivo{\"com.android.camera.livephoto\":\"old-id\",\"version\":2104}");
        byte[] oldUuid = BuildUuidBox(BuildLegacyTail(oldJson));
        byte[] ftyp = Box("ftyp", []);
        byte[] mdat = Box("mdat", [1, 2, 3, 4]);

        // stco points at the mdat payload in the original layout. The old uuid box
        // sits between moov and mdat, so both implementations must subtract it.
        byte[] placeholderMoov = BuildMoov(chunkOffset: 0);
        int chunkOffset = ftyp.Length + placeholderMoov.Length + oldUuid.Length + 8;
        byte[] moov = BuildMoov(chunkOffset);
        byte[] input = [.. ftyp, .. moov, .. oldUuid, .. mdat];

        string directory = Path.Combine(
            Path.GetTempPath(), "LivePhotoBox", "test-workspaces", $"lpb_native_vivo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string legacyPath = Path.Combine(directory, "legacy.mp4");
        try
        {
            File.WriteAllBytes(legacyPath, input);
            Assert.True(LegacyMp4MdtaKeyStripper.TryStripUuidBox(
                legacyPath, "vivoMediaExtInfo", out string? stripError), stripError);
            byte[] expected = [.. File.ReadAllBytes(legacyPath), .. BuildUuidBox(BuildLegacyTail(Json))];

            Assert.True(TestVivoLegacyMetadata.TryRewriteVideo(
                input, Json, out byte[] actual, out string? error), error);
            Assert.Equal(expected, actual);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MissingLivePhotoId_IsRejectedWithoutOutput()
    {
        byte[] invalidJson = "vivo{\"version\":2104}"u8.ToArray();

        Assert.False(TestVivoLegacyMetadata.TryRewriteImage(
            [0xFF, 0xD8, 0xFF, 0xD9], invalidJson, false,
            out byte[] output, out string? error));
        Assert.Empty(output);
        Assert.Contains("livephoto ID", error);
    }

    private static byte[] BuildLegacyTail(byte[] json)
    {
        byte[] key = "\"com.android.camera.livephoto\":\""u8.ToArray();
        int keyStart = json.AsSpan().IndexOf(key);
        Assert.True(keyStart >= 0);
        int idStart = keyStart + key.Length;
        int idEnd = json.AsSpan(idStart).IndexOf((byte)'"') + idStart;
        int idLength = idEnd - idStart;

        using var stream = new MemoryStream();
        stream.Write(json);
        WriteBe32(stream, json.Length - 4);
        stream.Write("cameralbum!"u8);
        WriteBe32(stream, 19 + idLength);
        stream.Write(json, idStart, idLength);
        stream.Write([0xFF, 0xFF, 0xFF, 0xFF]);
        stream.Write([0x1B, 0x2A, 0x39, 0x48, 0x57, 0x66, 0x75, 0x84, 0x93, 0xA2, 0xB3]);
        return stream.ToArray();
    }

    private static byte[] BuildUuidBox(byte[] payload)
    {
        byte[] result = new byte[24 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
        "uuid"u8.CopyTo(result.AsSpan(4));
        "vivoMediaExtInfo"u8.CopyTo(result.AsSpan(8));
        payload.CopyTo(result.AsSpan(24));
        return result;
    }

    private static byte[] BuildMoov(int chunkOffset)
    {
        byte[] stcoPayload = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(stcoPayload.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32BigEndian(stcoPayload.AsSpan(8), chunkOffset);
        return Box("moov", Box("trak", Box("mdia", Box("minf", Box("stbl", Box("stco", stcoPayload))))));
    }

    private static byte[] Box(string type, byte[] payload)
    {
        byte[] result = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
        payload.CopyTo(result, 8);
        return result;
    }

    private static void WriteBe32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Live Photo Box.sln")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Live Photo Box repository root was not found.");
    }
}

// ==================== Merged from NativeAppleMakerNoteRealSampleTests.cs ====================

/// <summary>
/// Exercises the frozen historical Apple MakerNote algorithm against an untouched real HEIC copy.
/// This is algorithm regression evidence, not production target Writer acceptance.
/// The source sample is never modified; each invocation creates its own disposable copy.
/// </summary>
[Trait("Category", "RealSamples")]
[Trait("Evidence", "HistoricalAlgorithm")]
public sealed class NativeAppleMakerNoteRealSampleTests
{
    [Fact]
    public void StripThenRewrite_RealAppleHeic_PreservesContainerLengthAndReadableContentIdentifier()
    {
        const string replacementContentId = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000";
        string workDirectory = Path.Combine(Path.GetTempPath(), "lpb_apple_makernote", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        string copyPath = Path.Combine(workDirectory, "苹果双文件.HEIC");

        try
        {
            File.Copy(ResolveSample("苹果双文件.HEIC"), copyPath);
            long originalLength = new FileInfo(copyPath).Length;

            Assert.True(
                AppleMakerNoteWriter.TryReadContentIdentifierFromImage(copyPath, out string? originalContentId, out string? readError),
                $"Could not read the source ContentIdentifier: {readError}");
            Assert.False(string.IsNullOrWhiteSpace(originalContentId));

            Assert.True(
                LegacyAppleMakerNoteWriter.TryStripAppleLivePhotoEntries(copyPath, out string? stripError),
                $"Could not strip the source Apple MakerNote: {stripError}");
            Assert.False(
                AppleMakerNoteWriter.TryReadContentIdentifierFromImage(copyPath, out _, out _),
                "ContentIdentifier must no longer be readable after stripping the real HEIC copy.");

            Assert.True(
                LegacyAppleMakerNoteWriter.TryWriteContentIdentifier(copyPath, replacementContentId, out string? writeError),
                $"Could not rewrite the stripped Apple MakerNote: {writeError}");
            Assert.Equal(originalLength, new FileInfo(copyPath).Length);

            Assert.True(
                AppleMakerNoteWriter.TryReadContentIdentifierFromImage(copyPath, out string? rewrittenContentId, out string? rewrittenReadError),
                $"Could not read the rewritten ContentIdentifier: {rewrittenReadError}");
            Assert.Equal(replacementContentId, rewrittenContentId);
        }
        finally
        {
            try { Directory.Delete(workDirectory, recursive: true); } catch { /* Do not hide test failures. */ }
        }
    }

    [Fact]
    public async Task InjectMakerNote_RealAppleHeic_RemainsDetectableAsApplePair()
    {
        string workDirectory = Path.Combine(Path.GetTempPath(), "lpb_apple_makernote", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDirectory);
        // Keep the independent Perl-based validator's disposable path ASCII;
        // source identity and the production Unicode-path test above are unchanged.
        string copyPath = Path.Combine(workDirectory, "apple-pair.HEIC");

        try
        {
            File.Copy(ResolveSample("苹果双文件.HEIC"), copyPath);
            Assert.True(
                AppleMakerNoteWriter.TryReadContentIdentifierFromImage(copyPath, out string? contentId, out string? readError),
                $"Could not read the source ContentIdentifier: {readError}");

            Assert.True(
                LegacyAppleMakerNoteWriter.TryInjectAppleMakerNoteIntoHeic(copyPath, contentId!, out string? injectError),
                $"Could not inject the Apple MakerNote into the real HEIC copy: {injectError}");
            Assert.True(
                AppleMakerNoteWriter.TryReadContentIdentifierFromImage(copyPath, out string? rewrittenContentId, out string? rewrittenReadError),
                $"Could not read the injected ContentIdentifier: {rewrittenReadError}");
            Assert.Equal(contentId, rewrittenContentId);

            string externalContentIdentifier = await ReadContentIdentifierWithExifToolAsync(copyPath);
            Assert.Contains(contentId!, externalContentIdentifier, StringComparison.OrdinalIgnoreCase);

            LivePhotoProtocolType protocol = await LivePhotoMetadataMatcher.DetectDualFileProtocolAsync(
                copyPath,
                ResolveSample("苹果双文件.MOV"),
                token: CancellationToken.None);
            Assert.Equal(LivePhotoProtocolType.Apple, protocol);
        }
        finally
        {
            try { Directory.Delete(workDirectory, recursive: true); } catch { /* Do not hide test failures. */ }
        }
    }

    private static string ResolveSample(string fileName) => TestSampleResolver.ResolveSample(fileName);

    private static string? FindExifToolOnPath()
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, "exiftool.exe");
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(dir, "exiftool");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static async Task<string> ReadContentIdentifierWithExifToolAsync(string imagePath)
    {
        string? exifToolPath = FindExifToolOnPath();
        Assert.False(string.IsNullOrWhiteSpace(exifToolPath));

        var startInfo = new ProcessStartInfo(exifToolPath!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-j");
        startInfo.ArgumentList.Add("-ContentIdentifier");
        startInfo.ArgumentList.Add(imagePath);

        using Process process = Process.Start(startInfo)!;
        string output = await process.StandardOutput.ReadToEndAsync();
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"ExifTool failed: {error}");
        return output;
    }
}

// ==================== Merged from SamsungSefDifferentialTests.cs ====================

[Trait("Category", "NativeContract")]
public sealed class SamsungSefDifferentialTests
{
    [Fact]
    public void BuildTrailer_ParseRoundTrip_UsesExactMotionPayload()
    {
        byte[] video = SyntheticProtocolFixtures.CreateMinimalMp4();
        byte[]? trailer = NativeSamsungSef.BuildTrailer(video, "jpg");

        Assert.NotNull(trailer);
        byte[] input = [0xFF, 0xD8, 0xFF, 0xD9, .. trailer!];
        Assert.True(NativeSamsungSef.TryParse(input, out long videoOffset, out long videoSize, out string? error), error);
        Assert.Equal(video.Length, videoSize);
        Assert.Equal(video, input.AsSpan(checked((int)videoOffset), checked((int)videoSize)).ToArray());
    }

    [Fact]
    public void BuildHeicTrailer_WritesAbsoluteMpv2Pointer()
    {
        byte[] video = SyntheticProtocolFixtures.CreateMinimalMp4();
        const long imageSize = 4096;
        byte[]? trailer = NativeSamsungSef.BuildTrailer(video, "heic", imageSize);

        Assert.NotNull(trailer);
        int mpv2 = trailer!.AsSpan().IndexOf("mpv2"u8);
        Assert.True(mpv2 >= 0);
        Assert.Equal((uint)(imageSize + 8), System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(trailer.AsSpan(mpv2 + 4, 4)));
        Assert.Equal((uint)video.Length, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(trailer.AsSpan(mpv2 + 8, 4)));
    }

    [Fact]
    public void TryParse_RejectsWrongTotalSizeAndOutOfRangeDirectory()
    {
        byte[] video = SyntheticProtocolFixtures.CreateMinimalMp4();
        byte[] trailer = NativeSamsungSef.BuildTrailer(video, "jpg")!;
        byte[] input = [0xFF, 0xD8, 0xFF, 0xD9, .. trailer];

        int footer = input.Length - 8;
        uint total = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(footer, 4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(footer, 4), total + 24);
        Assert.False(NativeSamsungSef.TryParse(input, out _, out _, out _));

        input = [0xFF, 0xD8, 0xFF, 0xD9, .. trailer];
        int sefh = input.AsSpan().IndexOf("SEFH"u8);
        Assert.True(sefh >= 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(sefh + 16, 4), uint.MaxValue);
        Assert.False(NativeSamsungSef.TryParse(input, out _, out _, out _));
    }

    [Fact]
    public void TryParse_LocatesMotionPhotoDataPayload()
    {
        byte[] imagePrefix = new byte[37];
        byte[] video = SyntheticProtocolFixtures.CreateMinimalMp4();
        byte[] trailer = NativeSamsungSef.BuildTrailer(video, "jpg")!;
        byte[] input = [.. imagePrefix, .. trailer];

        Assert.True(NativeSamsungSef.TryParse(input, out long videoOffset, out long videoSize, out string? error), error);
        int relativeVideoOffset = trailer.AsSpan().IndexOf(video);
        Assert.True(relativeVideoOffset >= 0);
        Assert.Equal(imagePrefix.Length + relativeVideoOffset, videoOffset);
        Assert.Equal(video.Length, videoSize);
        Assert.Equal(video, input.AsSpan((int)videoOffset, (int)videoSize).ToArray());
    }
}

// ==================== Merged from NativeAppleMakerNoteContractTests.cs ====================

[Trait("Category", "NativeContract")]
public sealed class NativeAppleMakerNoteContractTests
{
    [Fact]
    public void StripThenWriteContentIdentifier_RebuildsSingleLivePhotoEntryInPlace()
    {
        const string oldContentId = "11111111-2222-3333-4444-555566667777";
        const string newContentId = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000";
        byte[] makerNote = AppleMakerNoteWriter.BuildMakerNote(oldContentId);
        byte[] data = AppleMakerNoteFixture.BuildJpegWithFormalExifMakerNote(makerNote);
        int makerNoteOffset = AppleMakerNoteFixture.FormalMakerNoteOffset;
        byte[] ownerStructureBefore = data.AsSpan(0, makerNoteOffset).ToArray();

        AssertFormalExifOwner(data, makerNote.Length);
        Assert.NotEqual(-1, data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(oldContentId)));

        Assert.True(NativeAppleMakerNoteWriter.TryStripLivePhotoEntries(data, out string? stripError), stripError);
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(makerNoteOffset + 14, 2)));
        Assert.Equal(-1, data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(oldContentId)));
        Assert.Equal(ownerStructureBefore, data.AsSpan(0, makerNoteOffset).ToArray());
        AssertFormalExifOwner(data, makerNote.Length);

        Assert.True(NativeAppleMakerNoteWriter.TryWriteContentIdentifier(data, newContentId, out string? writeError), writeError);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(makerNoteOffset + 14, 2)));
        Assert.Equal(0x0011, BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(makerNoteOffset + 16, 2)));
        Assert.Equal(newContentId, System.Text.Encoding.ASCII.GetString(data, makerNoteOffset + 32, newContentId.Length));
        Assert.Equal(ownerStructureBefore, data.AsSpan(0, makerNoteOffset).ToArray());
        AssertFormalExifOwner(data, makerNote.Length);
    }

    [Fact]
    public void StripLivePhotoEntries_OnlyTouchesTheSingleFormalOwner()
    {
        const string ownedContentId = "11111111-2222-3333-4444-555566667777";
        const string unownedContentId = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEFFFF0000";
        byte[] owned = AppleMakerNoteWriter.BuildMakerNote(ownedContentId);
        byte[] nakedLookalike = AppleMakerNoteWriter.BuildMakerNote(unownedContentId);
        byte[] ownedJpeg = AppleMakerNoteFixture.BuildJpegWithFormalExifMakerNote(owned);
        byte[] data = [.. ownedJpeg, 0xA5, 0x5A, .. nakedLookalike];
        byte[] nakedSnapshot = data.AsSpan(ownedJpeg.Length + 2).ToArray();

        AssertFormalExifOwner(data, owned.Length);

        Assert.True(NativeAppleMakerNoteWriter.TryStripLivePhotoEntries(data, out string? error), error);
        Assert.Equal(-1, data.AsSpan(0, ownedJpeg.Length).IndexOf(Encoding.ASCII.GetBytes(ownedContentId)));
        Assert.Equal(nakedSnapshot, data.AsSpan(ownedJpeg.Length + 2).ToArray());
        Assert.NotEqual(-1, data.AsSpan(ownedJpeg.Length + 2).IndexOf(Encoding.ASCII.GetBytes(unownedContentId)));
        AssertFormalExifOwner(data, owned.Length);
    }

    [Fact]
    public void StripLivePhotoEntries_RejectsNakedMakerNoteWithoutFormalExifOwner()
    {
        byte[] nakedMakerNote = AppleMakerNoteWriter.BuildMakerNote(
            "11111111-2222-3333-4444-555566667777");

        Assert.False(NativeAppleMakerNoteWriter.TryStripLivePhotoEntries(nakedMakerNote, out string? error));
        Assert.Contains("not uniquely owned", error, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertFormalExifOwner(byte[] jpeg, int expectedMakerNoteLength)
    {
        const int tiffStart = 12;
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF, 0xE1 }, jpeg.AsSpan(0, 4).ToArray());
        Assert.Equal("Exif\0\0"u8.ToArray(), jpeg.AsSpan(6, 6).ToArray());
        Assert.Equal(0x8769, BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(tiffStart + 10, 2)));
        Assert.Equal(26u, BinaryPrimitives.ReadUInt32BigEndian(jpeg.AsSpan(tiffStart + 18, 4)));
        Assert.Equal(0x927C, BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(tiffStart + 28, 2)));
        Assert.Equal((uint)expectedMakerNoteLength, BinaryPrimitives.ReadUInt32BigEndian(jpeg.AsSpan(tiffStart + 32, 4)));
        Assert.Equal(44u, BinaryPrimitives.ReadUInt32BigEndian(jpeg.AsSpan(tiffStart + 36, 4)));
    }
}

// ==================== Merged from NativeJpegEditorContractTests.cs ====================

[Trait("Category", "NativeContract")]
public sealed class NativeJpegEditorContractTests
{
    private static readonly byte[] XmpHeader = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();

    [Fact]
    public void InjectXmp_ReplacesExistingXmpAndPreservesScanData()
    {
        byte[] scanData = [0x11, 0x22, 0xFF, 0x00, 0x33, 0xFF, 0xD9];
        byte[] input = BuildJpeg("old-xmp", scanData);
        byte[] newXmp = Encoding.UTF8.GetBytes("new-xmp");

        Assert.True(NativeJpegEditor.TryInjectXmp(input, newXmp, out byte[]? output, out string? error), error);
        Assert.NotNull(output);
        Assert.Equal(1, CountOccurrences(output, XmpHeader));
        Assert.Equal(-1, output.AsSpan().IndexOf("old-xmp"u8));
        Assert.NotEqual(-1, output.AsSpan().IndexOf(newXmp));
        Assert.True(output.AsSpan().EndsWith(scanData));
    }

    [Fact]
    public void InjectXmp_WithNullPayloadRemovesExistingXmp()
    {
        byte[] scanData = [0xAA, 0xBB, 0xFF, 0xD9];
        byte[] input = BuildJpeg("old-xmp", scanData);

        Assert.True(NativeJpegEditor.TryInjectXmp(input, null, out byte[]? output, out string? error), error);
        Assert.NotNull(output);
        Assert.Equal(0, CountOccurrences(output, XmpHeader));
        Assert.True(output.AsSpan().EndsWith(scanData));
    }

    [Fact]
    public void InjectXmp_RejectsTruncatedSegmentInsteadOfTreatingItAsScanData()
    {
        byte[] malformed = [0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x20, 0x01, 0x02];

        Assert.False(NativeJpegEditor.TryInjectXmp(
            malformed, "new-xmp"u8.ToArray(), out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    private static byte[] BuildJpeg(string xmp, byte[] scanData)
    {
        byte[] xmpPayload = [.. XmpHeader, .. Encoding.UTF8.GetBytes(xmp)];
        using var stream = new MemoryStream();
        stream.Write([0xFF, 0xD8]);
        WriteSegment(stream, 0xE0, [0x4A, 0x46]);
        WriteSegment(stream, 0xE1, xmpPayload);
        stream.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        stream.Write(scanData);
        return stream.ToArray();
    }

    private static void WriteSegment(Stream stream, byte marker, byte[] payload)
    {
        stream.WriteByte(0xFF);
        stream.WriteByte(marker);
        stream.WriteByte(0);
        stream.WriteByte(checked((byte)(payload.Length + 2)));
        stream.Write(payload);
    }

    private static int CountOccurrences(byte[] value, byte[] pattern)
    {
        int count = 0;
        int start = 0;
        while (start <= value.Length - pattern.Length)
        {
            int index = value.AsSpan(start).IndexOf(pattern);
            if (index < 0) break;
            count++;
            start += index + pattern.Length;
        }
        return count;
    }
}
