using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Media.Workspace;
using LivePhotoBox.Protocols.Cleaning;
using Xunit;

namespace LivePhotoBox.Core.Tests.Protocols;

// ==================== Merged from NativePreservationObservationAdversarialTests.cs ====================

[Trait("Category", "RealSamples")]
public sealed class NativePreservationObservationAdversarialTests
{
    private static string ResolveSample(string filename) => TestSampleResolver.ResolveSample(filename);

    private static int FindIlocEntry(byte[] data, uint targetItemId)
    {
        int ilocPos = data.AsSpan().IndexOf("iloc"u8) - 4;
        Assert.True(ilocPos >= 8);
        int body = ilocPos + 8;
        byte version = data[body];
        int p = body + 4;
        int offsetSize = data[p] >> 4;
        int lengthSize = data[p] & 0x0F;
        int baseOffsetSize = data[p + 1] >> 4;
        int indexSize = version is 1 or 2 ? data[p + 1] & 0x0F : 0;
        p += 2;
        uint itemCount = version < 2
            ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2))
            : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
        p += version < 2 ? 2 : 4;

        for (uint i = 0; i < itemCount; i++)
        {
            int entry = p;
            uint itemId = version < 2
                ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2))
                : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            p += version < 2 ? 2 : 4;
            if (version is 1 or 2) p += 2;
            p += 2 + baseOffsetSize;
            ushort extentCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
            p += 2;
            if (itemId == targetItemId) return entry;
            p += extentCount * (indexSize + offsetSize + lengthSize);
        }

        throw new InvalidOperationException($"iloc item {targetItemId} not found.");
    }

    private static (int Start, int End) FindFirstMainJpegScan(byte[] data)
    {
        Assert.True(data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8);
        int p = 2;
        while (p < data.Length)
        {
            Assert.Equal(0xFF, data[p++]);
            while (p < data.Length && data[p] == 0xFF) p++;
            Assert.True(p < data.Length);
            byte marker = data[p++];
            Assert.True(marker != 0 && marker != 0xD9 && marker != 0xD8);
            Assert.True(p + 2 <= data.Length);
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
            Assert.True(length >= 2 && length <= data.Length - p);
            int end = p + length;
            if (marker == 0xDA)
            {
                for (int q = end; q + 1 < data.Length; q++)
                {
                    if (data[q] != 0xFF) continue;
                    int next = q + 1;
                    while (next < data.Length && data[next] == 0xFF) next++;
                    Assert.True(next < data.Length);
                    byte code = data[next];
                    if (code == 0 || code is >= 0xD0 and <= 0xD7) { q = next; continue; }
                    return (end, q);
                }
                throw new InvalidDataException("Main JPEG scan has no terminating marker.");
            }
            p = end;
        }
        throw new InvalidDataException("Main JPEG SOS was not found.");
    }

    private static System.Collections.Generic.List<(int Offset, int Size, string Type)> ReadTestBoxes(byte[] data, int start, int end)
    {
        var boxes = new System.Collections.Generic.List<(int Offset, int Size, string Type)>();
        Assert.True(start >= 0 && end <= data.Length && start <= end);
        for (int p = start; p < end;)
        {
            Assert.True(end - p >= 8, "Truncated box header in test fixture.");
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            Assert.True(size >= 8 && size <= end - p, "Invalid box bounds in test fixture.");
            boxes.Add((p, checked((int)size), Encoding.ASCII.GetString(data, p + 4, 4)));
            p += checked((int)size);
        }
        return boxes;
    }

    [Fact]
    public async Task Observation_FakeExifInEntropyCodestream_IsIgnoredByNative()
    {
        string samplePath = ResolveSample("小米.jpg");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        // Baseline observation on valid image
        string validPath = workspace.AllocateFilePath("valid-orig", ".jpg");
        await File.WriteAllBytesAsync(validPath, rawBytes);
        var baselineObs = await NativeMediaService.CapturePreservationObservationAsync(
            validPath, SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg);
        Assert.True(baselineObs.HasExif);

        // Walk the main JPEG marker hierarchy: embedded thumbnails can contain SOS too.
        var (entropyStart, entropyEnd) = FindFirstMainJpegScan(rawBytes);
        byte[] adversarialBytes = (byte[])rawBytes.Clone();
        byte[] fakeExif = Encoding.ASCII.GetBytes("Exif\0\0II*\0\x08\0\0\0\x01\0\x12\x01\x03\0\x01\0\0\0\x06\0\0\0\0\0\0\0");
        int injectPos = entropyStart + 32;
        Assert.True(injectPos + fakeExif.Length <= entropyEnd, "The fake signature must fit wholly inside the first main-image scan.");
        Assert.False(rawBytes.AsSpan(injectPos, fakeExif.Length).SequenceEqual(fakeExif));
        fakeExif.CopyTo(adversarialBytes, injectPos);
        Assert.True(adversarialBytes.AsSpan(injectPos, fakeExif.Length).SequenceEqual(fakeExif));
        Assert.True(rawBytes.AsSpan(0, entropyStart).SequenceEqual(adversarialBytes.AsSpan(0, entropyStart)));

        string advPath = workspace.AllocateFilePath("adv-exif", ".jpg");
        await File.WriteAllBytesAsync(advPath, adversarialBytes);

        var advObs = await NativeMediaService.CapturePreservationObservationAsync(
            advPath, SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg);

        // Native authoritative Exif observation must match the true APP1 segment, NOT the fake data injected into entropy
        Assert.Equal(baselineObs.ExifIfd0NonPtrSha256, advObs.ExifIfd0NonPtrSha256);
        Assert.Equal(baselineObs.Orientation, advObs.Orientation);
    }

    [Fact]
    public async Task Observation_FakeXmpInTrailer_IsIgnoredByNative()
    {
        string samplePath = ResolveSample("小米.jpg");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        string validPath = workspace.AllocateFilePath("valid-xmp", ".jpg");
        await File.WriteAllBytesAsync(validPath, rawBytes);
        var baselineObs = await NativeMediaService.CapturePreservationObservationAsync(
            validPath, SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg);

        // Append fake XMP trailer after EOI
        byte[] fakeXmpTrailer = Encoding.UTF8.GetBytes(
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:fake=\"http://fake.org/\"><fake:Injected>adversarial</fake:Injected></rdf:Description></rdf:RDF></x:xmpmeta>");
        byte[] adversarialBytes = new byte[rawBytes.Length + fakeXmpTrailer.Length];
        Buffer.BlockCopy(rawBytes, 0, adversarialBytes, 0, rawBytes.Length);
        Buffer.BlockCopy(fakeXmpTrailer, 0, adversarialBytes, rawBytes.Length, fakeXmpTrailer.Length);

        string advPath = workspace.AllocateFilePath("adv-xmp", ".jpg");
        await File.WriteAllBytesAsync(advPath, adversarialBytes);

        var advObs = await NativeMediaService.CapturePreservationObservationAsync(
            advPath, SourceProtocol.GoogleMicroVideoV1, ImageContainer.Jpeg);

        // The authoritative XMP segment is parsed from APP1, trailer noise is ignored
        Assert.Equal(baselineObs.XmpNonprotocolSha256, advObs.XmpNonprotocolSha256);
    }

    [Fact]
    public async Task Observation_FakeIccAfterEoi_IsIgnoredByNative()
    {
        string samplePath = ResolveSample("oppo.jpg");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        string validPath = workspace.AllocateFilePath("valid-icc", ".jpg");
        await File.WriteAllBytesAsync(validPath, rawBytes);
        var baselineObs = await NativeMediaService.CapturePreservationObservationAsync(
            validPath, SourceProtocol.OppoLivePhoto, ImageContainer.Jpeg);

        // Append fake ICC APP2 chunk after EOI
        byte[] fakeIcc = Encoding.ASCII.GetBytes("ICC_PROFILE\0\x01\x01FAKE_ICC_PAYLOAD_DATA_HERE");
        byte[] adversarialBytes = new byte[rawBytes.Length + fakeIcc.Length];
        Buffer.BlockCopy(rawBytes, 0, adversarialBytes, 0, rawBytes.Length);
        Buffer.BlockCopy(fakeIcc, 0, adversarialBytes, rawBytes.Length, fakeIcc.Length);

        string advPath = workspace.AllocateFilePath("adv-icc", ".jpg");
        await File.WriteAllBytesAsync(advPath, adversarialBytes);

        var advObs = await NativeMediaService.CapturePreservationObservationAsync(
            advPath, SourceProtocol.OppoLivePhoto, ImageContainer.Jpeg);

        Assert.Equal(baselineObs.IccSha256, advObs.IccSha256);
    }

    [Fact]
    public async Task Observation_AmbiguousHeicAuxRelationship_SetsAmbiguousFlag()
    {
        string samplePath = ResolveSample("三星.heic");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        string baselinePath = workspace.AllocateFilePath("samsung-valid-aux", ".heic");
        await File.WriteAllBytesAsync(baselinePath, rawBytes);
        var baseline = await NativeMediaService.CapturePreservationObservationAsync(
            baselinePath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);
        Assert.False(baseline.CodestreamError);
        Assert.False(baseline.HeicAuxAmbiguous);
        Assert.NotEmpty(baseline.ImageCodestreamSha256);

        var meta = Assert.Single(ReadTestBoxes(rawBytes, 0, rawBytes.Length), b => b.Type == "meta");
        var iref = Assert.Single(ReadTestBoxes(rawBytes, meta.Offset + 12, meta.Offset + meta.Size), b => b.Type == "iref");
        Assert.Equal(0, rawBytes[iref.Offset + 8]); // This fixture uses 16-bit reference IDs.
        var references = ReadTestBoxes(rawBytes, iref.Offset + 12, iref.Offset + iref.Size);
        var auxl = Assert.Single(references, b => b.Type == "auxl");
        Assert.Equal(14, auxl.Size);
        Assert.Equal(1, BinaryPrimitives.ReadUInt16BigEndian(rawBytes.AsSpan(auxl.Offset + 10, 2)));
        // Replace one equal-sized metadata reference with an exact duplicate auxl.
        // No insertion, changed lengths or shifted iloc offsets are needed.
        var replacement = references.First(b => b.Type == "cdsc" && b.Size == auxl.Size);
        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        rawBytes.AsSpan(auxl.Offset, auxl.Size).CopyTo(tamperedBytes.AsSpan(replacement.Offset, replacement.Size));
        var mutatedReferences = ReadTestBoxes(tamperedBytes, iref.Offset + 12, iref.Offset + iref.Size);
        Assert.Equal(2, mutatedReferences.Count(b => b.Type == "auxl"));
        Assert.True(tamperedBytes.AsSpan(auxl.Offset, auxl.Size).SequenceEqual(
            tamperedBytes.AsSpan(replacement.Offset, replacement.Size)));
        Assert.Equal(rawBytes.Length, tamperedBytes.Length);
        Assert.Equal(ReadTestBoxes(rawBytes, meta.Offset + 12, meta.Offset + meta.Size),
            ReadTestBoxes(tamperedBytes, meta.Offset + 12, meta.Offset + meta.Size));

        string tamperedPath = workspace.AllocateFilePath("samsung-ambig-aux", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        // The primary codestream was still parsed: a broken meta cannot satisfy this test.
        Assert.False(obs.CodestreamError);
        Assert.Equal(baseline.ImageCodestreamSha256, obs.ImageCodestreamSha256);
        Assert.True(obs.HeicAuxAmbiguous, "Ambiguous HEIC aux relation must set HeicAuxAmbiguous flag.");
    }

    [Fact]
    [Trait("P7", "R1-C")]
    public async Task Observation_UnsupportedMultiExtentHeic_SetsCodestreamError()
    {
        string samplePath = ResolveSample("三星.heic");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        uint? primaryIdOpt = PreservationTestHelpers.ExtractHeicPrimaryItemId(rawBytes);
        Assert.NotNull(primaryIdOpt);
        uint primaryId = primaryIdOpt.Value;

        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        int ilocPos = -1;
        for (int i = 0; i <= tamperedBytes.Length - 8; i++)
        {
            if (tamperedBytes[i + 4] == 'i' && tamperedBytes[i + 5] == 'l' && tamperedBytes[i + 6] == 'o' && tamperedBytes[i + 7] == 'c')
            {
                ilocPos = i;
                break;
            }
        }
        Assert.True(ilocPos > 0);

        int p = ilocPos + 8;
        byte ver = tamperedBytes[p++];
        p += 3;
        int offsetSize = (tamperedBytes[p] >> 4) & 0x0F;
        int lengthSize = tamperedBytes[p] & 0x0F;
        int baseOffsetSize = (tamperedBytes[p + 1] >> 4) & 0x0F;
        int indexSize = (ver == 1 || ver == 2) ? (tamperedBytes[p + 1] & 0x0F) : 0;
        p += 2;

        uint itemCount = ver < 2
            ? BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(p, 2))
            : BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(p, 4));
        p += (ver < 2) ? 2 : 4;

        for (uint it = 0; it < itemCount; it++)
        {
            uint itemId = ver < 2
                ? BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(p, 2))
                : BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(p, 4));
            p += (ver < 2) ? 2 : 4;
            if (ver == 1 || ver == 2) p += 2;
            p += 2;
            p += baseOffsetSize;
            int extentCountPos = p;
            ushort extentCount = BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(p, 2));
            p += 2;

            if (itemId == primaryId)
            {
                // Tamper extent_count to 2
                BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(extentCountPos, 2), 2);
                break;
            }

            for (ushort e = 0; e < extentCount; e++)
            {
                if ((ver == 1 || ver == 2) && indexSize > 0) p += indexSize;
                p += offsetSize + lengthSize;
            }
        }

        string tamperedPath = workspace.AllocateFilePath("samsung-multi-extent", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        // Multi-extent HEIF must fail closed with CodestreamError
        Assert.True(obs.CodestreamError, "Unsupported multi-extent HEIF must set CodestreamError flag.");
    }

    [Theory]
    [Trait("P7", "R1-C")]
    [InlineData("version", 8, 3)]
    [InlineData("flags", 9, 1)]
    [InlineData("construction_method", 18, 2)]
    [InlineData("data_reference_index", 20, 1)]
    [Trait("Category", "RealSamples")]
    public async Task Observation_UnsupportedIlocFields_FailClosed(string field, int ilocRelativeOffset, byte value)
    {
        string samplePath = ResolveSample("三星.heic");
        if (!File.Exists(samplePath)) return;

        byte[] tamperedBytes = await File.ReadAllBytesAsync(samplePath);
        uint primaryId = PreservationTestHelpers.ExtractHeicPrimaryItemId(tamperedBytes)
            ?? throw new InvalidOperationException("Samsung sample has no primary item.");
        int ilocPos = tamperedBytes.AsSpan().IndexOf("iloc"u8) - 4;
        int primaryEntry = FindIlocEntry(tamperedBytes, primaryId);
        int mutationOffset = field switch
        {
            "version" or "flags" => ilocPos + ilocRelativeOffset,
            "construction_method" => primaryEntry + 2,
            "data_reference_index" => primaryEntry + 4,
            _ => throw new InvalidOperationException(field)
        };
        tamperedBytes[mutationOffset] = value;

        using var workspace = new TestFixtureWorkspace();
        string tamperedPath = workspace.AllocateFilePath($"iloc-{field}", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        Assert.True(obs.CodestreamError, $"Unsupported iloc {field} must fail closed.");
        Assert.Empty(obs.ImageCodestreamSha256);
    }

    [Theory]
    [InlineData("version", 2)]
    [InlineData("flags", 1)]
    [Trait("Category", "RealSamples")]
    public async Task Observation_UnsupportedIpmaHeader_FailsClosedForIcc(string field, byte value)
    {
        string samplePath = ResolveSample("三星.heic");
        if (!File.Exists(samplePath)) return;

        byte[] tamperedBytes = await File.ReadAllBytesAsync(samplePath);
        int ipmaPos = tamperedBytes.AsSpan().IndexOf("ipma"u8) - 4;
        Assert.True(ipmaPos >= 8);
        tamperedBytes[ipmaPos + (field == "version" ? 8 : 9)] = value;

        using var workspace = new TestFixtureWorkspace();
        string tamperedPath = workspace.AllocateFilePath($"ipma-{field}", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        Assert.True(obs.IccParseError, $"Unsupported ipma {field} must fail closed for ICC ownership.");
        Assert.False(obs.HasIcc);
        Assert.Empty(obs.IccSha256);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Observation_HeicMissingPitm_FailsClosedWithCodestreamError()
    {
        string samplePath = ResolveSample("三星.heic");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        // Baseline: untampered file should succeed
        string validPath = workspace.AllocateFilePath("valid-baseline", ".heic");
        await File.WriteAllBytesAsync(validPath, rawBytes);
        var baselineObs = await NativeMediaService.CapturePreservationObservationAsync(
            validPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);
        Assert.False(baselineObs.CodestreamError);
        Assert.NotEmpty(baselineObs.ImageCodestreamSha256);

        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        int metaPos = -1;
        int p = 0;
        while (p <= tamperedBytes.Length - 8)
        {
            uint sz = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(p, 4));
            if (sz < 8 || p + sz > tamperedBytes.Length) break;
            if (tamperedBytes[p + 4] == 'm' && tamperedBytes[p + 5] == 'e' &&
                tamperedBytes[p + 6] == 't' && tamperedBytes[p + 7] == 'a')
            {
                metaPos = p;
                break;
            }
            p += (int)sz;
        }
        Assert.True(metaPos >= 0);

        uint metaSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4));
        int metaEnd = metaPos + (int)metaSize;
        int pitmPos = -1;
        int cp = metaPos + 12;
        while (cp <= metaEnd - 8)
        {
            uint csz = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(cp, 4));
            if (csz < 8 || cp + csz > metaEnd) break;
            if (tamperedBytes[cp + 4] == 'p' && tamperedBytes[cp + 5] == 'i' &&
                tamperedBytes[cp + 6] == 't' && tamperedBytes[cp + 7] == 'm')
            {
                pitmPos = cp;
                break;
            }
            cp += (int)csz;
        }
        Assert.True(pitmPos > metaPos);

        // Strip pitm box by renaming its fourcc to 'free'
        tamperedBytes[pitmPos + 4] = (byte)'f';
        tamperedBytes[pitmPos + 5] = (byte)'r';
        tamperedBytes[pitmPos + 6] = (byte)'e';
        tamperedBytes[pitmPos + 7] = (byte)'e';

        string tamperedPath = workspace.AllocateFilePath("samsung-no-pitm", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        // Must fail closed with CodestreamError, and must NOT hash the first mdat
        Assert.True(obs.CodestreamError, "Missing pitm must set CodestreamError flag.");
        Assert.Empty(obs.ImageCodestreamSha256);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Observation_HeicDuplicatePitm_FailsClosedWithCodestreamError()
    {
        string samplePath = ResolveSample("三星.heic");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        int metaPos = -1;
        int p = 0;
        while (p <= tamperedBytes.Length - 8)
        {
            uint sz = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(p, 4));
            if (sz < 8 || p + sz > tamperedBytes.Length) break;
            if (tamperedBytes[p + 4] == 'm' && tamperedBytes[p + 5] == 'e' &&
                tamperedBytes[p + 6] == 't' && tamperedBytes[p + 7] == 'a')
            {
                metaPos = p;
                break;
            }
            p += (int)sz;
        }
        Assert.True(metaPos >= 0);

        uint metaSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4));
        int metaEnd = metaPos + (int)metaSize;
        int pitmPos = -1;
        int cp = metaPos + 12;
        while (cp <= metaEnd - 8)
        {
            uint csz = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(cp, 4));
            if (csz < 8 || cp + csz > metaEnd) break;
            if (tamperedBytes[cp + 4] == 'p' && tamperedBytes[cp + 5] == 'i' &&
                tamperedBytes[cp + 6] == 't' && tamperedBytes[cp + 7] == 'm')
            {
                pitmPos = cp;
                break;
            }
            cp += (int)csz;
        }
        Assert.True(pitmPos > metaPos);

        uint pitmSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(pitmPos, 4));

        uint freeSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(metaEnd, 4));
        Assert.True(freeSize > pitmSize + 8);

        // Copy pitm to metaEnd, expand meta by pitmSize, and shrink free by pitmSize
        byte[] pitmBox = new byte[pitmSize];
        Buffer.BlockCopy(tamperedBytes, pitmPos, pitmBox, 0, (int)pitmSize);

        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4), metaSize + pitmSize);
        Buffer.BlockCopy(pitmBox, 0, tamperedBytes, metaEnd, (int)pitmSize);

        int newFreePos = metaEnd + (int)pitmSize;
        uint newFreeSize = freeSize - pitmSize;
        BinaryPrimitives.WriteUInt32BigEndian(tamperedBytes.AsSpan(newFreePos, 4), newFreeSize);
        tamperedBytes[newFreePos + 4] = (byte)'f';
        tamperedBytes[newFreePos + 5] = (byte)'r';
        tamperedBytes[newFreePos + 6] = (byte)'e';
        tamperedBytes[newFreePos + 7] = (byte)'e';

        string tamperedPath = workspace.AllocateFilePath("samsung-dup-pitm", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        // Duplicate pitm must fail closed with CodestreamError and empty codestream hash
        Assert.True(obs.CodestreamError, "Duplicate pitm must set CodestreamError flag.");
        Assert.Empty(obs.ImageCodestreamSha256);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Observation_HeicColrWithoutIpmaLink_FailsClosedWithIccError()
    {
        string samplePath = ResolveSample("三星.heic");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        // Baseline: untampered file has ICC
        string validPath = workspace.AllocateFilePath("valid-baseline-icc", ".heic");
        await File.WriteAllBytesAsync(validPath, rawBytes);
        var baselineObs = await NativeMediaService.CapturePreservationObservationAsync(
            validPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);
        Assert.True(baselineObs.HasIcc);
        Assert.False(baselineObs.IccParseError);
        Assert.NotEmpty(baselineObs.IccSha256);

        uint? primaryIdOpt = PreservationTestHelpers.ExtractHeicPrimaryItemId(rawBytes);
        Assert.NotNull(primaryIdOpt);
        uint primaryId = primaryIdOpt.Value;

        byte[] tamperedBytes = (byte[])rawBytes.Clone();
        int metaPos = -1;
        int p = 0;
        while (p <= tamperedBytes.Length - 8)
        {
            uint sz = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(p, 4));
            if (sz < 8 || p + sz > tamperedBytes.Length) break;
            if (tamperedBytes[p + 4] == 'm' && tamperedBytes[p + 5] == 'e' &&
                tamperedBytes[p + 6] == 't' && tamperedBytes[p + 7] == 'a')
            {
                metaPos = p;
                break;
            }
            p += (int)sz;
        }
        Assert.True(metaPos >= 0);

        uint metaSize = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(metaPos, 4));
        int metaEnd = metaPos + (int)metaSize;
        int ipmaPos = -1;

        int cp = metaPos + 12;
        while (cp <= metaEnd - 8)
        {
            uint csz = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(cp, 4));
            if (csz < 8 || cp + csz > metaEnd) break;
            if (tamperedBytes[cp + 4] == 'i' && tamperedBytes[cp + 5] == 'p' &&
                tamperedBytes[cp + 6] == 'm' && tamperedBytes[cp + 7] == 'a')
            {
                ipmaPos = cp;
                break;
            }
            if (tamperedBytes[cp + 4] == 'i' && tamperedBytes[cp + 5] == 'p' &&
                tamperedBytes[cp + 6] == 'r' && tamperedBytes[cp + 7] == 'p')
            {
                int iprpEnd = cp + (int)csz;
                int icp = cp + 8;
                while (icp <= iprpEnd - 8)
                {
                    uint isz = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(icp, 4));
                    if (isz < 8 || icp + isz > iprpEnd) break;
                    if (tamperedBytes[icp + 4] == 'i' && tamperedBytes[icp + 5] == 'p' &&
                        tamperedBytes[icp + 6] == 'm' && tamperedBytes[icp + 7] == 'a')
                    {
                        ipmaPos = icp;
                        break;
                    }
                    icp += (int)isz;
                }
            }
            if (ipmaPos >= 0) break;
            cp += (int)csz;
        }
        Assert.True(ipmaPos >= 0);

        int pp = ipmaPos + 8;
        byte ver = tamperedBytes[pp++];
        int flags = (tamperedBytes[pp] << 16) | (tamperedBytes[pp + 1] << 8) | tamperedBytes[pp + 2];
        pp += 3;
        bool isLarge = (flags & 1) != 0;

        uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(pp, 4));
        pp += 4;

        bool brokenLink = false;
        for (uint i = 0; i < entryCount; i++)
        {
            uint itemId = ver < 1
                ? BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(pp, 2))
                : BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(pp, 4));
            pp += ver < 1 ? 2 : 4;
            byte assocCount = tamperedBytes[pp++];

            for (byte a = 0; a < assocCount; a++)
            {
                int propPos = pp;
                int propIndex = isLarge
                    ? (BinaryPrimitives.ReadUInt16BigEndian(tamperedBytes.AsSpan(pp, 2)) & 0x7FFF)
                    : (tamperedBytes[pp] & 0x7F);
                pp += isLarge ? 2 : 1;

                // Samsung primary item uses colr property at index 1.
                // Mutate the association to a non-existent property index (e.g. 99) to break the link.
                if (itemId == primaryId && propIndex == 1)
                {
                    if (isLarge)
                    {
                        BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(propPos, 2), 99);
                    }
                    else
                    {
                        tamperedBytes[propPos] = 99;
                    }
                    brokenLink = true;
                }
            }
        }
        Assert.True(brokenLink, "Failed to locate and break colr link in ipma.");

        string tamperedPath = workspace.AllocateFilePath("samsung-broken-colr-link", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        // Colr exists in file, but primary item has no ipma link to it -> must fail closed with IccParseError
        Assert.True(obs.IccParseError, "HEIC colr without ipma link must set IccParseError flag.");
        Assert.False(obs.HasIcc);
        Assert.Empty(obs.IccSha256);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Observation_HeicWithGenericAuxAndUnrelatedGainMapLikeXmp_IsNotClassifiedAsGainMap()
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        byte[] tamperedBytes = (byte[])rawBytes.Clone();

        // 1. Replace Apple GainMap URN in auxC with generic URN "urn:mpeg:hevc:2015:auxid:1".
        byte[] oldUrn = Encoding.ASCII.GetBytes("urn:com:apple:photo:2020:aux:hdrgainmap");
        byte[] newUrnPrefix = Encoding.ASCII.GetBytes("urn:mpeg:hevc:2015:auxid:1\0");
        int urnIdx = -1;
        for (int i = 0; i <= tamperedBytes.Length - oldUrn.Length; i++)
        {
            if (tamperedBytes.AsSpan(i, oldUrn.Length).SequenceEqual(oldUrn))
            {
                urnIdx = i;
                break;
            }
        }
        Assert.True(urnIdx >= 0, "Apple GainMap URN not found in auxC");
        Array.Clear(tamperedBytes, urnIdx, oldUrn.Length);
        Buffer.BlockCopy(newUrnPrefix, 0, tamperedBytes, urnIdx, newUrnPrefix.Length);

        // 2. Keep the XMP item but move its GainMap-like property to an
        // unrelated namespace. This must not turn a generic aux item into a
        // GainMap through a name-only heuristic.
        byte[] xmpNamespace = Encoding.ASCII.GetBytes("http://ns.apple.com/HDRGainMap/1.0/");
        byte[] unrelatedNamespace = Encoding.ASCII.GetBytes("http://ns.other.com/HDRGainMap/1.0/");
        int namespaceIdx = -1;
        for (int i = 0; i <= tamperedBytes.Length - xmpNamespace.Length; i++)
        {
            if (tamperedBytes.AsSpan(i, xmpNamespace.Length).SequenceEqual(xmpNamespace))
            {
                namespaceIdx = i;
                break;
            }
        }
        Assert.True(namespaceIdx >= 0, "GainMap-like XMP namespace not found");
        Buffer.BlockCopy(unrelatedNamespace, 0, tamperedBytes, namespaceIdx, unrelatedNamespace.Length);

        string tamperedPath = workspace.AllocateFilePath("generic-aux-no-xmp", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.AppleLivePhoto, ImageContainer.Heic);

        // Generic aux is still observed as an HEIC auxiliary item
        Assert.True(obs.HasHeicAux, "Generic auxiliary item must still be detected as HEIC aux.");
        Assert.Equal("urn:mpeg:hevc:2015:auxid:1", obs.HeicAuxType);
        Assert.False(obs.HasGainMapMeta, "Unrelated GainMap-like XMP must not be positive semantic evidence.");
        Assert.False(obs.HeicAuxAmbiguous);

        // In verification, generic aux without XMP semantic proof must NOT trigger GainMap preservation check
        var verdicts = NativeMediaService.VerifyPreservation(
            obs, obs, null, null, SourceProtocol.AppleLivePhoto,
            DetachedGainMapVerificationState.NotExpected, out bool allPassed);
        var hdrVerdict = verdicts.FirstOrDefault(v => v.Category == 9); // LPB_PCHECK_HDR_GAINMAP
        Assert.Equal((uint)PreservationCheckStatus.NotApplicable, hdrVerdict.Status);
    }

    [Theory]
    [InlineData("auxC-version")]
    [InlineData("auxC-flags")]
    [InlineData("auxC-no-terminator")]
    [InlineData("iref-flags")]
    [Trait("Category", "RealSamples")]
    public async Task Observation_MalformedGainMapProof_FailsClosed(string mutation)
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        Assert.True(File.Exists(samplePath), $"Required RealSample is missing: {samplePath}");
        byte[] tamperedBytes = await File.ReadAllBytesAsync(samplePath);

        int auxcPos = tamperedBytes.AsSpan().IndexOf("auxC"u8) - 4;
        int irefPos = tamperedBytes.AsSpan().IndexOf("iref"u8) - 4;
        Assert.True(auxcPos >= 8);
        Assert.True(irefPos >= 8);

        switch (mutation)
        {
            case "auxC-version":
                tamperedBytes[auxcPos + 8] = 1;
                break;
            case "auxC-flags":
                tamperedBytes[auxcPos + 9] = 1;
                break;
            case "auxC-no-terminator":
                int auxcSize = checked((int)BinaryPrimitives.ReadUInt32BigEndian(tamperedBytes.AsSpan(auxcPos, 4)));
                int terminator = Array.IndexOf(tamperedBytes, (byte)0, auxcPos + 12, auxcSize - 12);
                Assert.True(terminator > auxcPos + 12);
                tamperedBytes[terminator] = (byte)'X';
                break;
            case "iref-flags":
                tamperedBytes[irefPos + 9] = 1;
                break;
            default:
                throw new InvalidOperationException(mutation);
        }

        using var workspace = new TestFixtureWorkspace();
        string tamperedPath = workspace.AllocateFilePath($"gainmap-proof-{mutation}", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.AppleLivePhoto, ImageContainer.Heic);

        Assert.True(obs.HeicAuxAmbiguous, $"Malformed {mutation} must be marked ambiguous.");
        Assert.False(obs.HasHeicGainMapSemantic, $"Malformed {mutation} must not prove GainMap semantic.");
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Observation_MalformedAuxlRelationship_FailsClosed()
    {
        string samplePath = ResolveSample("三星.heic");
        Assert.True(File.Exists(samplePath), $"Required RealSample is missing: {samplePath}");
        byte[] tamperedBytes = await File.ReadAllBytesAsync(samplePath);
        int irefPos = tamperedBytes.AsSpan().IndexOf("iref"u8) - 4;
        Assert.True(irefPos >= 8);
        int auxlPos = tamperedBytes.AsSpan(irefPos).IndexOf("auxl"u8) - 4 + irefPos;
        Assert.True(auxlPos >= irefPos);

        byte irefVersion = tamperedBytes[irefPos + 8];
        int refCountOffset = auxlPos + (irefVersion == 0 ? 10 : 12);
        BinaryPrimitives.WriteUInt16BigEndian(tamperedBytes.AsSpan(refCountOffset, 2), ushort.MaxValue);

        using var workspace = new TestFixtureWorkspace();
        string tamperedPath = workspace.AllocateFilePath("malformed-auxl", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.SamsungMotionPhotoHeic, ImageContainer.Heic);

        Assert.True(obs.HeicAuxAmbiguous);
        Assert.False(obs.HasHeicGainMapSemantic);
    }

    [Fact]
    [Trait("Category", "RealSamples")]
    public async Task Observation_HeicWithMultipleDistinctAux_CorrectlyIdentifiesGainMap()
    {
        string samplePath = ResolveSample("苹果双文件.HEIC");
        if (!File.Exists(samplePath)) return;

        byte[] rawBytes = await File.ReadAllBytesAsync(samplePath);
        using var workspace = new TestFixtureWorkspace();

        string baselinePath = workspace.AllocateFilePath("apple-baseline", ".heic");
        await File.WriteAllBytesAsync(baselinePath, rawBytes);
        var baselineObs = await NativeMediaService.CapturePreservationObservationAsync(
            baselinePath, SourceProtocol.AppleLivePhoto, ImageContainer.Heic);
        Assert.True(baselineObs.HasHeicAux);
        Assert.Equal("urn:com:apple:photo:2020:aux:hdrgainmap", baselineObs.HeicAuxType);
        Assert.False(baselineObs.HeicAuxAmbiguous);

        byte[] tamperedBytes = (byte[])rawBytes.Clone();

        // In 苹果双文件.HEIC, iref has:
        // - auxl: from 63 -> 49 (Apple hdrgainmap)
        // - cdsc: from 65 -> 49
        // Mutate the 'cdsc' box (from 65 -> 49) to an 'auxl' box.
        // This adds a second, distinct auxiliary relationship (from 65 -> 49) alongside the GainMap (from 63 -> 49).
        byte[] cdscTarget = new byte[] {
            0x00, 0x00, 0x00, 0x0E,
            (byte)'c', (byte)'d', (byte)'s', (byte)'c',
            0x00, 0x41, // from_id = 65
            0x00, 0x01, // ref_count = 1
            0x00, 0x31  // to_id = 49 (primary)
        };

        int cdscIdx = -1;
        for (int i = 0; i <= tamperedBytes.Length - cdscTarget.Length; i++)
        {
            if (tamperedBytes.AsSpan(i, cdscTarget.Length).SequenceEqual(cdscTarget))
            {
                cdscIdx = i;
                break;
            }
        }
        Assert.True(cdscIdx >= 0, "Target cdsc box (65 -> 49) not found in iref.");

        // Change 'cdsc' -> 'auxl'
        tamperedBytes[cdscIdx + 4] = (byte)'a';
        tamperedBytes[cdscIdx + 5] = (byte)'u';
        tamperedBytes[cdscIdx + 6] = (byte)'x';
        tamperedBytes[cdscIdx + 7] = (byte)'l';

        string tamperedPath = workspace.AllocateFilePath("apple-multi-aux", ".heic");
        await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

        var obs = await NativeMediaService.CapturePreservationObservationAsync(
            tamperedPath, SourceProtocol.AppleLivePhoto, ImageContainer.Heic);

        // Multiple distinct aux relations must NOT fail closed as ambiguous;
        // Native must uniquely identify and select the Apple GainMap (item 63).
        Assert.False(obs.HeicAuxAmbiguous, "Multiple distinct aux relations must not be flagged ambiguous if GainMap is uniquely identifiable.");
        Assert.True(obs.HasHeicAux);
        Assert.Equal("urn:com:apple:photo:2020:aux:hdrgainmap", obs.HeicAuxType);
        Assert.Equal(baselineObs.HeicAuxItemId, obs.HeicAuxItemId);
        Assert.Equal(baselineObs.HeicAuxItemSha256, obs.HeicAuxItemSha256);

        var verdicts = NativeMediaService.VerifyPreservation(
            baselineObs, obs, null, null, SourceProtocol.AppleLivePhoto,
            DetachedGainMapVerificationState.NotExpected, out bool allPassed);
        var hdrVerdict = verdicts.FirstOrDefault(v => v.Category == 9);
        Assert.Equal((uint)PreservationCheckStatus.VerifiedPreserved, hdrVerdict.Status);
    }
}

public sealed class NativePreservationObservationIccValidationTests
{
    private const int IccProfileSize = 548;

    [Fact]
    public async Task Observation_JpegIccHashesDeclaredProfileAndRejectsMalformedBounds()
    {
        using var workspace = new TestFixtureWorkspace();
        byte[] declaredProfile = CreateIccProfile();
        byte[] withTrailingBytes = declaredProfile.Concat(new byte[]
        {
            0x46, 0x50, 0x58, 0x52, 0x00, 0x00, 0x00, 0x00
        }).ToArray();
        string validPath = workspace.AllocateFilePath("icc-declared-profile", ".jpg");
        await File.WriteAllBytesAsync(validPath, CreateJpegWithIcc(withTrailingBytes));

        var valid = await NativeMediaService.CapturePreservationObservationAsync(
            validPath, SourceProtocol.Unknown, ImageContainer.Jpeg);
        Assert.True(valid.HasIcc);
        Assert.False(valid.IccParseError);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(declaredProfile)), valid.IccSha256);

        byte[] changedTrailingBytes = declaredProfile.Concat(new byte[]
        {
            0x00, 0x11, 0x22, 0x33, 0xAA, 0xBB, 0xCC, 0xDD
        }).ToArray();
        string changedTrailingPath = workspace.AllocateFilePath("icc-changed-trailing-bytes", ".jpg");
        await File.WriteAllBytesAsync(changedTrailingPath, CreateJpegWithIcc(changedTrailingBytes));
        var changedTrailing = await NativeMediaService.CapturePreservationObservationAsync(
            changedTrailingPath, SourceProtocol.Unknown, ImageContainer.Jpeg);
        Assert.True(changedTrailing.HasIcc);
        Assert.False(changedTrailing.IccParseError);
        Assert.Equal(valid.IccSha256, changedTrailing.IccSha256);

        byte[] truncatedProfile = CreateIccProfile();
        Array.Resize(ref truncatedProfile, IccProfileSize - 1);
        await AssertMalformedProfileAsync(workspace, "icc-truncated", truncatedProfile);

        byte[] invalidTagRange = CreateIccProfile();
        BinaryPrimitives.WriteUInt32BigEndian(invalidTagRange.AsSpan(136, 4), IccProfileSize - 4);
        BinaryPrimitives.WriteUInt32BigEndian(invalidTagRange.AsSpan(140, 4), 8);
        await AssertMalformedProfileAsync(workspace, "icc-tag-out-of-range", invalidTagRange);

        await AssertMalformedProfileAsync(workspace, "icc-truncated-header", new byte[128]);
    }

    private static async Task AssertMalformedProfileAsync(
        TestFixtureWorkspace workspace,
        string fileName,
        byte[] profile)
    {
        string path = workspace.AllocateFilePath(fileName, ".jpg");
        await File.WriteAllBytesAsync(path, CreateJpegWithIcc(profile));
        var observation = await NativeMediaService.CapturePreservationObservationAsync(
            path, SourceProtocol.Unknown, ImageContainer.Jpeg);
        Assert.True(observation.IccParseError, $"{fileName} must fail closed with IccParseError.");
        Assert.False(observation.HasIcc);
        Assert.Empty(observation.IccSha256);
    }

    private static byte[] CreateIccProfile()
    {
        byte[] profile = new byte[IccProfileSize];
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(0, 4), IccProfileSize);
        "acsp"u8.CopyTo(profile.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(128, 4), 1);
        "desc"u8.CopyTo(profile.AsSpan(132, 4));
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(136, 4), 144);
        BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(140, 4), IccProfileSize - 144);
        for (int i = 144; i < profile.Length; i++) profile[i] = (byte)(i * 31 + 7);
        return profile;
    }

    private static byte[] CreateJpegWithIcc(byte[] profile)
    {
        byte[] signature = Encoding.ASCII.GetBytes("ICC_PROFILE\0");
        int app2Length = 16 + profile.Length;
        byte[] jpeg = new byte[2 + 2 + 2 + signature.Length + 2 + profile.Length + 2 + 2 + 1 + 2];
        int position = 0;
        jpeg[position++] = 0xFF;
        jpeg[position++] = 0xD8;
        jpeg[position++] = 0xFF;
        jpeg[position++] = 0xE2;
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(position, 2), checked((ushort)app2Length));
        position += 2;
        signature.CopyTo(jpeg, position);
        position += signature.Length;
        jpeg[position++] = 1;
        jpeg[position++] = 1;
        profile.CopyTo(jpeg, position);
        position += profile.Length;
        jpeg[position++] = 0xFF;
        jpeg[position++] = 0xDA;
        jpeg[position++] = 0;
        jpeg[position++] = 2;
        jpeg[position++] = 0;
        jpeg[position++] = 0xFF;
        jpeg[position] = 0xD9;
        return jpeg;
    }
}

// ==================== Merged from PreservationVerdictPrecedenceTests.cs ====================

public sealed class PreservationVerdictPrecedenceTests
{
    private const uint NativeUnableToVerify = 2;
    private const uint ExifError = 0x00010000u;
    private const uint IccError = 0x00020000u;
    private const uint MakerNoteMalformed = 0x00040000u;
    private const uint XmpMalformed = 0x00080000u;
    private const uint CodestreamError = 0x00200000u;

    private static PreservationObservation Observation(uint flags = 0) => new()
    {
        Flags = flags,
        ImageCodestreamSha256 = new string('A', 64)
    };

    private static NativePreservationVerdict Verify(
        PreservationObservation pre,
        PreservationObservation post,
        uint category,
        out bool allPassed)
    {
        IReadOnlyList<NativePreservationVerdict> verdicts = NativeMediaService.VerifyPreservation(
            pre,
            post,
            preVideo: null,
            postVideo: null,
            SourceProtocol.GoogleMicroVideoV1,
            DetachedGainMapVerificationState.NotExpected,
            out allPassed);

        return verdicts.Single(v => v.Category == category);
    }

    [Theory]
    [InlineData(2, ExifError)] // Exif / TIFF
    [InlineData(3, ExifError)] // Orientation depends on Exif
    [InlineData(4, ExifError)] // GPS depends on TIFF/Exif
    [InlineData(5, IccError)] // ICC
    [InlineData(6, MakerNoteMalformed)] // MakerNote
    [InlineData(7, XmpMalformed)] // XMP non-target
    [InlineData(8, XmpMalformed)] // Extended XMP
    [InlineData(9, XmpMalformed)] // HDR/GainMap semantic proof depends on XMP
    [InlineData(11, CodestreamError)] // Video
    [InlineData(12, CodestreamError)] // Audio
    [InlineData(13, ExifError)] // Capture timestamp depends on Exif
    public void ErrorStateWithAbsentPresence_IsUnableToVerify(uint category, uint errorFlag)
    {
        foreach (bool errorOnPre in new[] { true, false })
        {
            var pre = Observation(errorOnPre ? errorFlag : 0);
            var post = Observation(errorOnPre ? 0 : errorFlag);

            NativePreservationVerdict verdict = Verify(pre, post, category, out bool allPassed);

            Assert.Equal(NativeUnableToVerify, verdict.Status);
            Assert.False(allPassed);
            Assert.NotEqual((uint)PreservationCheckStatus.NotApplicable, verdict.Status);
        }
    }

    [Fact]
    public void ValidObservationWithTrulyAbsentMetadata_RemainsNotApplicable()
    {
        var pre = Observation();
        var post = Observation();

        var verdicts = NativeMediaService.VerifyPreservation(
            pre,
            post,
            preVideo: null,
            postVideo: null,
            SourceProtocol.GoogleMicroVideoV1,
            DetachedGainMapVerificationState.NotExpected,
            out bool allPassed);

        Assert.True(allPassed);

        uint[] absentCategories =
        [
            2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13
        ];
        foreach (uint category in absentCategories)
        {
            NativePreservationVerdict verdict = verdicts.Single(v => v.Category == category);
            Assert.Equal((uint)PreservationCheckStatus.NotApplicable, verdict.Status);
        }
    }
}
