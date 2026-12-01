using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Inspection;

namespace LivePhotoBox.Core.Tests.Support;

// ==================== Merged from Support/W3HeifSyntheticBuilder.cs ====================

internal sealed record W3SyntheticItem(
    ushort Id,
    string Type,
    uint Offset,
    uint Length,
    string? AuxiliaryType = null);

internal sealed record W3SyntheticReference(
    string Type,
    ushort From,
    IReadOnlyList<ushort> Targets);

internal static class W3HeifSyntheticBuilder
{
    internal static byte[] Build(
        IReadOnlyList<W3SyntheticItem> items,
        IReadOnlyList<W3SyntheticReference> references,
        ushort primaryId = 1, bool primaryDimensions = false)
    {
        if (items.Count == 0) throw new ArgumentException("At least one item is required.", nameof(items));

        byte[] ftyp = Box("ftyp", Concat(Ascii("heic"), U32(0), Ascii("mif1")));
        byte[] metaWithoutOffsets = BuildMeta(items, references, primaryId, payloadStart: 0, primaryDimensions);
        uint payloadStart = checked((uint)(ftyp.Length + metaWithoutOffsets.Length + 8));
        byte[] meta = BuildMeta(items, references, primaryId, payloadStart, primaryDimensions);
        if (meta.Length != metaWithoutOffsets.Length)
            throw new InvalidOperationException("Synthetic meta size changed after iloc offset calculation.");

        uint payloadLength = items.Count == 0
            ? 0
            : items.Max(item => checked(item.Offset + item.Length));
        byte[] payload = new byte[Math.Max(payloadLength, 32)];
        for (int i = 0; i < payload.Length; i++) payload[i] = checked((byte)(0x20 + (i % 0x5f)));
        byte[] mdat = Box("mdat", payload);
        return Concat(ftyp, meta, mdat);
    }

    private static byte[] BuildMeta(
        IReadOnlyList<W3SyntheticItem> items,
        IReadOnlyList<W3SyntheticReference> references,
        ushort primaryId,
        uint payloadStart, bool primaryDimensions)
    {
        var children = new List<byte[]>
        {
            Box("pitm", Concat(new byte[] { 0, 0, 0, 0 }, U16(primaryId))),
            BuildIinf(items),
            BuildIref(references),
            BuildIprp(items, primaryId, primaryDimensions),
            BuildIloc(items, payloadStart)
        };
        return Box("meta", Concat(new byte[] { 0, 0, 0, 0 }, Concat(children.ToArray())));
    }

    private static byte[] BuildIinf(IReadOnlyList<W3SyntheticItem> items)
    {
        var infe = items.Select(item =>
            Box("infe", Concat(
                new byte[] { 2, 0, 0, 0 },
                U16(item.Id),
                U16(0),
                Ascii(item.Type),
                new byte[] { 0 }))).ToArray();
        return Box("iinf", Concat(new byte[] { 0, 0, 0, 0 }, U16(checked((ushort)items.Count)), Concat(infe)));
    }

    private static byte[] BuildIloc(IReadOnlyList<W3SyntheticItem> items, uint payloadStart)
    {
        var body = new List<byte>
        {
            0, 0, 0, 0,
            0x44, 0x00
        };
        body.AddRange(U16(checked((ushort)items.Count)));
        foreach (W3SyntheticItem item in items)
        {
            body.AddRange(U16(item.Id));
            body.AddRange(U16(0)); // data_reference_index
            body.AddRange(U16(1)); // one contiguous extent
            body.AddRange(U32(checked(payloadStart + item.Offset)));
            body.AddRange(U32(item.Length));
        }
        return Box("iloc", body.ToArray());
    }

    private static byte[] BuildIref(IReadOnlyList<W3SyntheticReference> references)
    {
        var boxes = references.Select(reference =>
            Box(reference.Type, Concat(
                U16(reference.From),
                U16(checked((ushort)reference.Targets.Count)),
                Concat(reference.Targets.Select(U16).ToArray())))).ToArray();
        return Box("iref", Concat(new byte[] { 0, 0, 0, 0 }, Concat(boxes)));
    }

    private static byte[] BuildIprp(IReadOnlyList<W3SyntheticItem> items, ushort primaryId, bool primaryDimensions)
    {
        var auxiliaryItems = items.Where(item => !string.IsNullOrWhiteSpace(item.AuxiliaryType)).ToArray();
        var properties = auxiliaryItems.Select(item =>
            Box("auxC", Concat(new byte[] { 0, 0, 0, 0 }, Encoding.UTF8.GetBytes(item.AuxiliaryType!), new byte[] { 0 }))).ToArray();
        byte[] ipco = Box("ipco", Concat(properties.Concat(primaryDimensions ? new[] { Box("ispe", Concat(new byte[4], U32(16), U32(16))) } : Array.Empty<byte[]>()).ToArray()));

        var ipmaBody = new List<byte> { 0, 0, 0, 0 };
        ipmaBody.AddRange(U32(checked((uint)(auxiliaryItems.Length + (primaryDimensions ? 1 : 0)))));
        for (int i = 0; i < auxiliaryItems.Length; i++)
        {
            ipmaBody.AddRange(U16(auxiliaryItems[i].Id));
            ipmaBody.Add(1);
            ipmaBody.Add(checked((byte)(i + 1)));
        }
        if (primaryDimensions) { ipmaBody.AddRange(U16(primaryId)); ipmaBody.Add(1); ipmaBody.Add(checked((byte)(auxiliaryItems.Length + 1))); }
        byte[] ipma = Box("ipma", ipmaBody.ToArray());
        return Box("iprp", Concat(ipco, ipma));
    }

    private static byte[] Box(string type, byte[] body)
    {
        if (type.Length != 4) throw new ArgumentException("Box type must be four bytes.", nameof(type));
        return Concat(U32(checked((uint)(8 + body.Length))), Ascii(type), body);
    }

    private static byte[] Ascii(string value) => Encoding.ASCII.GetBytes(value);
    private static byte[] U16(ushort value) => [(byte)(value >> 8), (byte)value];
    private static byte[] U32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Concat(params byte[][] parts)
    {
        int length = parts.Sum(part => part.Length);
        byte[] result = new byte[length];
        int offset = 0;
        foreach (byte[] part in parts)
        {
            Buffer.BlockCopy(part, 0, result, offset, part.Length);
            offset += part.Length;
        }
        return result;
    }
}

// ==================== Merged from Support/W3IndependentHeifParser.cs ====================

internal sealed record W3IndependentHeifItem(
    uint ItemId,
    string ItemType,
    IReadOnlyList<W3IndependentHeifRange> Ranges,
    IReadOnlyList<uint> Dependencies);

internal sealed record W3IndependentHeifRange(ulong Offset, ulong Length);

internal sealed record W3IndependentHeifReference(
    string Type,
    uint From,
    IReadOnlyList<uint> Targets);

internal sealed record W3IndependentHeifAuxiliary(
    uint ItemId,
    string ItemType,
    string Relationship,
    uint OwnerItemId,
    IReadOnlyList<uint> Dependencies,
    IReadOnlyList<W3IndependentHeifRange> Ranges);

internal sealed record W3IndependentHeifGraph(
    uint PrimaryItemId,
    string PrimaryItemType,
    IReadOnlyList<W3IndependentHeifItem> Items,
    IReadOnlyList<W3IndependentHeifReference> References,
    IReadOnlyList<W3IndependentHeifAuxiliary> Auxiliaries);

/// <summary>
/// Small independent ISO-BMFF/HEIF graph reader used only for evidence. It
/// intentionally does not call the product parser or rely on product facts.
/// </summary>
internal static class W3IndependentHeifParser
{
    private sealed record Box(int Start, int Size, int Header, string Type)
    {
        internal int BodyStart => Start + Header;
        internal int BodyEnd => Start + Size;
    }

    private sealed record Item(uint Id, string Type, string ContentType);
    private sealed record Location(uint Id, List<W3IndependentHeifRange> Ranges);

    internal static W3IndependentHeifGraph Parse(byte[] data)
    {
        List<Box> top = Children(data, 0, data.Length);
        Box meta = Single(top, "meta");
        List<Box> metaChildren = Children(data, meta.BodyStart + 4, meta.BodyEnd);
        Box pitm = Single(metaChildren, "pitm");
        Box iinf = Single(metaChildren, "iinf");
        Box iloc = Single(metaChildren, "iloc");
        Box? iref = metaChildren.SingleOrDefault(box => box.Type == "iref");
        Box? idat = metaChildren.SingleOrDefault(box => box.Type == "idat");
        Box? iprp = metaChildren.SingleOrDefault(box => box.Type == "iprp");

        uint primaryId = ReadPitm(data, pitm);
        List<Item> items = ReadItems(data, iinf);
        Dictionary<uint, Location> locations = ReadLocations(data, iloc, idat);
        List<W3IndependentHeifReference> references = iref == null
            ? []
            : ReadReferences(data, iref, items);
        Dictionary<uint, string> relationships = iprp == null
            ? []
            : ReadAuxiliaryTypes(data, iprp, items);

        var dependencyMap = references
            .Where(reference => reference.Type == "dimg")
            .ToDictionary(reference => reference.From, reference => reference.Targets);
        var flattenedCache = new Dictionary<uint, IReadOnlyList<uint>>();
        IReadOnlyList<uint> Flatten(uint id, HashSet<uint> path)
        {
            if (!dependencyMap.TryGetValue(id, out IReadOnlyList<uint>? direct)) return [];
            if (!path.Add(id)) throw new InvalidDataException("Independent HEIF graph contains a cycle.");
            var result = new List<uint>();
            foreach (uint child in direct)
            {
                if (!result.Contains(child)) result.Add(child);
                foreach (uint nested in Flatten(child, path))
                {
                    if (!result.Contains(nested)) result.Add(nested);
                }
            }
            path.Remove(id);
            return result;
        }

        var graphItems = items.Select(item =>
        {
            IReadOnlyList<uint> dependencies = Flatten(item.Id, new HashSet<uint>());
            return new W3IndependentHeifItem(
                item.Id,
                item.Type,
                locations.TryGetValue(item.Id, out Location? location) ? location.Ranges : [],
                dependencies);
        }).ToArray();

        var auxiliaries = new List<W3IndependentHeifAuxiliary>();
        foreach (W3IndependentHeifReference reference in references.Where(reference => reference.Type == "auxl"))
        {
            uint auxiliaryId = reference.From == primaryId && reference.Targets.Count == 1
                ? reference.Targets[0]
                : reference.Targets.Contains(primaryId) && reference.Targets.Count == 1
                    ? reference.From
                    : 0;
            if (auxiliaryId == 0) continue;
            Item item = items.Single(value => value.Id == auxiliaryId);
            auxiliaries.Add(new W3IndependentHeifAuxiliary(
                auxiliaryId,
                item.Type,
                relationships.TryGetValue(auxiliaryId, out string? relationship) ? relationship : "auxl",
                primaryId,
                Flatten(auxiliaryId, new HashSet<uint>()),
                locations[auxiliaryId].Ranges));
        }

        Item primary = items.Single(item => item.Id == primaryId);
        return new W3IndependentHeifGraph(primaryId, primary.Type, graphItems, references, auxiliaries);
    }

    private static uint ReadPitm(byte[] data, Box box)
    {
        return data[box.BodyStart] == 0
            ? U16(data, box.BodyStart + 4)
            : U32(data, box.BodyStart + 4);
    }

    private static List<Item> ReadItems(byte[] data, Box iinf)
    {
        int p = iinf.BodyStart + 4;
        uint count = data[iinf.BodyStart] == 0 ? U16(data, p) : U32(data, p);
        p += data[iinf.BodyStart] == 0 ? 2 : 4;
        List<Box> entries = Children(data, p, iinf.BodyEnd);
        if (entries.Count != count) throw new InvalidDataException("Independent HEIF iinf count mismatch.");
        var result = new List<Item>();
        foreach (Box entry in entries)
        {
            int q = entry.BodyStart + 4;
            byte version = data[entry.BodyStart];
            uint id = version == 2 ? U16(data, q) : U32(data, q);
            q += version == 2 ? 2 : 4;
            q += 2;
            string type = Ascii(data, q, 4);
            q += 4;
            _ = ReadCString(data, ref q, entry.BodyEnd);
            string contentType = string.Empty;
            if (type == "mime") contentType = ReadCString(data, ref q, entry.BodyEnd);
            result.Add(new Item(id, type, contentType));
        }
        return result;
    }

    private static Dictionary<uint, Location> ReadLocations(byte[] data, Box iloc, Box? idat)
    {
        int p = iloc.BodyStart;
        byte version = data[p++];
        p += 3;
        byte offsetSize = (byte)(data[p] >> 4);
        byte lengthSize = (byte)(data[p] & 0x0F);
        byte baseSize = (byte)(data[p + 1] >> 4);
        byte indexSize = version == 0 ? (byte)0 : (byte)(data[p + 1] & 0x0F);
        p += 2;
        uint count = version < 2 ? U16(data, p) : U32(data, p);
        p += version < 2 ? 2 : 4;
        var result = new Dictionary<uint, Location>();
        for (uint i = 0; i < count; i++)
        {
            uint id = version < 2 ? U16(data, p) : U32(data, p);
            p += version < 2 ? 2 : 4;
            ushort method = version == 0 ? (ushort)0 : U16(data, p);
            if (version != 0) p += 2;
            p += 2;
            ulong baseOffset = ReadSized(data, ref p, baseSize);
            ushort extentCount = U16(data, p);
            p += 2;
            var ranges = new List<W3IndependentHeifRange>();
            for (int j = 0; j < extentCount; j++)
            {
                if (version != 0) _ = ReadSized(data, ref p, indexSize);
                ulong extentOffset = ReadSized(data, ref p, offsetSize);
                ulong extentLength = ReadSized(data, ref p, lengthSize);
                ulong ownerBase = method == 1 ? (ulong)idat!.BodyStart : 0;
                ranges.Add(new W3IndependentHeifRange(ownerBase + baseOffset + extentOffset, extentLength));
            }
            result.Add(id, new Location(id, ranges));
        }
        return result;
    }

    private static List<W3IndependentHeifReference> ReadReferences(
        byte[] data,
        Box iref,
        IReadOnlyList<Item> items)
    {
        byte version = data[iref.BodyStart];
        int width = version == 0 ? 2 : 4;
        var result = new List<W3IndependentHeifReference>();
        foreach (Box box in Children(data, iref.BodyStart + 4, iref.BodyEnd))
        {
            int p = box.BodyStart;
            uint from = width == 2 ? U16(data, p) : U32(data, p);
            p += width;
            ushort count = U16(data, p);
            p += 2;
            var targets = new List<uint>(count);
            for (int i = 0; i < count; i++)
            {
                targets.Add(width == 2 ? U16(data, p) : U32(data, p));
                p += width;
            }
            result.Add(new W3IndependentHeifReference(box.Type, from, targets));
        }
        return result;
    }

    private static Dictionary<uint, string> ReadAuxiliaryTypes(
        byte[] data,
        Box iprp,
        IReadOnlyList<Item> items)
    {
        List<Box> children = Children(data, iprp.BodyStart, iprp.BodyEnd);
        Box ipco = children.Single(box => box.Type == "ipco");
        Box ipma = children.Single(box => box.Type == "ipma");
        var properties = new List<string?> { null };
        foreach (Box property in Children(data, ipco.BodyStart, ipco.BodyEnd))
        {
            if (property.Type != "auxC")
            {
                properties.Add(null);
                continue;
            }
            int propertyPosition = property.BodyStart + 4;
            properties.Add(ReadCString(data, ref propertyPosition, property.BodyEnd));
        }
        int p = ipma.BodyStart + 4;
        uint count = U32(data, p);
        p += 4;
        bool wideAssociations = ((uint)data[ipma.BodyStart + 1] << 16 |
            (uint)data[ipma.BodyStart + 2] << 8 | data[ipma.BodyStart + 3]) != 0;
        var result = new Dictionary<uint, string>();
        for (uint i = 0; i < count; i++)
        {
            uint id = data[ipma.BodyStart] == 0 ? U16(data, p) : U32(data, p);
            p += data[ipma.BodyStart] == 0 ? 2 : 4;
            byte associationCount = data[p++];
            for (int a = 0; a < associationCount; a++)
            {
                int propertyIndex = wideAssociations ? U16(data, p) & 0x7FFF : data[p] & 0x7F;
                p += wideAssociations ? 2 : 1;
                if (propertyIndex > 0 && propertyIndex < properties.Count && properties[propertyIndex] is string value)
                    result[id] = value;
            }
        }
        return result;
    }

    private static List<Box> Children(byte[] data, int start, int end)
    {
        var result = new List<Box>();
        int p = start;
        while (p < end)
        {
            uint size32 = U32(data, p);
            int header = 8;
            long size = size32;
            if (size32 == 1)
            {
                size = checked((long)U64(data, p + 8));
                header = 16;
            }
            if (size < header || size > end - p) throw new InvalidDataException("Independent HEIF box bounds are invalid.");
            result.Add(new Box(p, checked((int)size), header, Ascii(data, p + 4, 4)));
            p += checked((int)size);
        }
        if (p != end) throw new InvalidDataException("Independent HEIF child boxes do not fill their parent.");
        return result;
    }

    private static Box Single(IReadOnlyList<Box> boxes, string type) =>
        boxes.Single(box => box.Type == type);

    private static ulong ReadSized(byte[] data, ref int position, int size)
    {
        if (size == 0) return 0;
        ulong value = size switch
        {
            4 => U32(data, position),
            8 => U64(data, position),
            _ => throw new InvalidDataException("Independent HEIF iloc field size is unsupported.")
        };
        position += size;
        return value;
    }

    private static string ReadCString(byte[] data, ref int position, int end)
    {
        int start = position;
        while (position < end && data[position] != 0) position++;
        if (position >= end) throw new InvalidDataException("Independent HEIF string is unterminated.");
        string result = Encoding.UTF8.GetString(data, start, position - start);
        position++;
        return result;
    }

    private static string Ascii(byte[] data, int offset, int length) => Encoding.ASCII.GetString(data, offset, length);
    private static ushort U16(byte[] data, int offset) => (ushort)((data[offset] << 8) | data[offset + 1]);
    private static uint U32(byte[] data, int offset) =>
        ((uint)data[offset] << 24) | ((uint)data[offset + 1] << 16) | ((uint)data[offset + 2] << 8) | data[offset + 3];
    private static ulong U64(byte[] data, int offset) => ((ulong)U32(data, offset) << 32) | U32(data, offset + 4);
}

// ==================== Merged from Support/W3NativeHeif.cs ====================

internal static class W3NativeHeif
{
    [DllImport("LivePhotoBox.Native", CallingConvention = CallingConvention.Cdecl,
        EntryPoint = "lpb_heif_enumerate_auxiliary_items", ExactSpelling = true)]
    private static extern unsafe NativeResult Enumerate(
        nint context,
        byte* input,
        nuint inputSize,
        NativeAuxiliaryItemFacts* outputItems,
        nuint outputCapacity,
        out nuint outputCount);

    internal static unsafe (NativeResult Result, string? Error, NativeAuxiliaryItemFacts[] Items) Enumerate(byte[] input)
    {
        using NativeContext context = NativeContext.Create();
        NativeAuxiliaryItemFacts[] items = new NativeAuxiliaryItemFacts[8];
        fixed (byte* pInput = input)
        fixed (NativeAuxiliaryItemFacts* pItems = items)
        {
            NativeResult result = Enumerate(
                context.Handle,
                pInput,
                (nuint)input.Length,
                pItems,
                (nuint)items.Length,
                out nuint count);
            int boundedCount = result == NativeResult.Ok
                ? checked((int)Math.Min(count, (nuint)items.Length))
                : 0;
            if (boundedCount != items.Length)
            {
                Array.Resize(ref items, boundedCount);
            }
            return (result, context.GetLastError(), items);
        }
    }
}

// ==================== Merged from Support/R1RangeBoxHeifFixtureFactory.cs ====================

internal sealed class R1RangeBoxHeifFixture
{
    public required string Id { get; init; }
    public required string Path { get; init; }
    public required string FixtureSha256 { get; init; }
    public required string? DonorPath { get; init; }
    public required string? DonorSha256 { get; init; }
    public required string? ExpectedStage { get; init; }
    public required string? ExpectedCategory { get; init; }
    public required JsonElement Semantic { get; init; }
}

internal static class R1RangeBoxHeifFixtureFactory
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static R1RangeBoxHeifFixture Load(string id)
    {
        string fixtureRoot = RequireEnvironmentPath("LIVEPHOTOBOX_R1C_FIXTURES");
        string samplesRoot = RequireEnvironmentPath("LIVEPHOTOBOX_R1C_SAMPLES");
        string manifestPath = Path.Combine(fixtureRoot, "manifest.json");
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement item = manifest.RootElement.GetProperty("cases")
            .EnumerateArray()
            .Single(entry => StringComparer.Ordinal.Equals(entry.GetProperty("id").GetString(), id));

        string fixturePath = ResolveWithin(fixtureRoot, item.GetProperty("fixture").GetString()!);
        string fixtureSha256 = item.GetProperty("fixtureSha256").GetString()!;
        string actualFixtureSha256 = HashFile(fixturePath);
        if (!StringComparer.OrdinalIgnoreCase.Equals(fixtureSha256, actualFixtureSha256))
            throw new InvalidDataException($"Fixture {id} hash mismatch: expected {fixtureSha256}, observed {actualFixtureSha256}.");

        string donorName = item.GetProperty("donor").GetString()!;
        string? donorPath = donorName.StartsWith("<generated:", StringComparison.Ordinal)
            ? null
            : ResolveWithin(samplesRoot, donorName);
        string? donorSha256 = donorPath is null ? null : item.GetProperty("donorSha256").GetString();
        if (donorPath is not null && !StringComparer.OrdinalIgnoreCase.Equals(donorSha256, HashFile(donorPath)))
            throw new InvalidDataException($"Donor sample {donorName} hash mismatch.");

        JsonElement expected = item.GetProperty("expected");
        return new R1RangeBoxHeifFixture
        {
            Id = id,
            Path = fixturePath,
            FixtureSha256 = fixtureSha256,
            DonorPath = donorPath,
            DonorSha256 = donorSha256,
            ExpectedStage = expected.GetProperty("stage").ValueKind == JsonValueKind.Null
                ? null : expected.GetProperty("stage").GetString(),
            ExpectedCategory = expected.GetProperty("category").ValueKind == JsonValueKind.Null
                ? null : expected.GetProperty("category").GetString(),
            Semantic = item.GetProperty("semantic").Clone()
        };
    }

    public static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    public static void AssertInputsUnchanged(R1RangeBoxHeifFixture fixture, string fixtureBefore, string? donorBefore)
    {
        string fixtureAfter = HashFile(fixture.Path);
        if (!StringComparer.OrdinalIgnoreCase.Equals(fixtureBefore, fixtureAfter))
            throw new InvalidDataException($"Fixture {fixture.Id} changed during inspection.");
        if (fixture.DonorPath is not null)
        {
            string donorAfter = HashFile(fixture.DonorPath);
            if (!StringComparer.OrdinalIgnoreCase.Equals(donorBefore, donorAfter))
                throw new InvalidDataException($"Donor sample for {fixture.Id} changed during inspection.");
        }
    }

    public static string CaptureDonorHash(R1RangeBoxHeifFixture fixture) =>
        fixture.DonorPath is null ? string.Empty : HashFile(fixture.DonorPath);

    public static void WriteResult(R1RangeBoxHeifFixture fixture, object result)
    {
        string resultRoot = RequireEnvironmentPath("LIVEPHOTOBOX_R1C_RESULTS");
        string casesRoot = Path.Combine(resultRoot, "cases");
        Directory.CreateDirectory(casesRoot);
        string path = Path.Combine(casesRoot, fixture.Id + ".json");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(payload);
        stream.Flush(flushToDisk: true);
    }

    private static string RequireEnvironmentPath(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Required test evidence path {name} is not set.");
        return Path.GetFullPath(value);
    }

    private static string ResolveWithin(string root, string relativePath)
    {
        string fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        string rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Fixture path escapes its bound root: {relativePath}.");
        return fullPath;
    }
}
