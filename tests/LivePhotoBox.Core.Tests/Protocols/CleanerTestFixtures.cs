using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using LivePhotoBox.Interop;

namespace LivePhotoBox.Core.Tests.Protocols;

// ==================== Merged from PreservationTestHelpers.cs ====================

public sealed record HeicAuxRelationSnapshot(
    uint PrimaryItemId,
    uint AuxiliaryItemId,
    uint FromItemId,
    uint ToItemId,
    string AuxiliaryPayloadSha256);

/// <summary>
/// Test-only binary inspection and parsing helpers.
/// Moved out of MetadataPreservationVerifier to guarantee that production code
/// contains no C# binary media parsers.
/// </summary>
public static class PreservationTestHelpers
{
    public sealed class TiffMetadata
    {
        public bool IsValid { get; set; }
        public ushort? Orientation { get; set; }
        public string? Make { get; set; }
        public string? Model { get; set; }
        public string? DateTimeOriginal { get; set; }
        public Dictionary<ushort, byte[]> Ifd0Tags { get; } = new();
        public Dictionary<ushort, byte[]> ExifTags { get; } = new();
        public Dictionary<ushort, byte[]> GpsTags { get; } = new();
        public byte[]? MakerNote { get; set; }
    }

    public static TiffMetadata ParseTiff(byte[] tiffBytes)
    {
        var meta = new TiffMetadata();
        if (tiffBytes == null || tiffBytes.Length < 8) return meta;

        bool isLittleEndian;
        if (tiffBytes[0] == 0x49 && tiffBytes[1] == 0x49 && tiffBytes[2] == 0x2A && tiffBytes[3] == 0x00)
        {
            isLittleEndian = true;
        }
        else if (tiffBytes[0] == 0x4D && tiffBytes[1] == 0x4D && tiffBytes[2] == 0x00 && tiffBytes[3] == 0x2A)
        {
            isLittleEndian = false;
        }
        else
        {
            return meta;
        }

        meta.IsValid = true;

        uint ifd0Offset = ReadUInt32(tiffBytes, 4, isLittleEndian);
        uint exifIfdOffset = 0;
        uint gpsIfdOffset = 0;

        ParseIfd(tiffBytes, ifd0Offset, isLittleEndian, (tag, type, count, valOrOffset, rawBytes) =>
        {
            meta.Ifd0Tags[tag] = rawBytes;
            switch (tag)
            {
                case 0x0112: // Orientation
                    meta.Orientation = (ushort)valOrOffset;
                    break;
                case 0x010F: // Make
                    meta.Make = ParseAsciiString(rawBytes);
                    break;
                case 0x0110: // Model
                    meta.Model = ParseAsciiString(rawBytes);
                    break;
                case 0x8769: // Exif IFD Pointer
                    exifIfdOffset = valOrOffset;
                    break;
                case 0x8825: // GPS IFD Pointer
                    gpsIfdOffset = valOrOffset;
                    break;
            }
        });

        if (exifIfdOffset > 0 && exifIfdOffset < tiffBytes.Length)
        {
            ParseIfd(tiffBytes, exifIfdOffset, isLittleEndian, (tag, type, count, valOrOffset, rawBytes) =>
            {
                meta.ExifTags[tag] = rawBytes;
                if (tag == 0x9003) // DateTimeOriginal
                {
                    meta.DateTimeOriginal = ParseAsciiString(rawBytes);
                }
                else if (tag == 0x927C) // MakerNote
                {
                    meta.MakerNote = rawBytes;
                }
            });
        }

        if (gpsIfdOffset > 0 && gpsIfdOffset < tiffBytes.Length)
        {
            ParseIfd(tiffBytes, gpsIfdOffset, isLittleEndian, (tag, type, count, valOrOffset, rawBytes) =>
            {
                meta.GpsTags[tag] = rawBytes;
            });
        }

        return meta;
    }

    private static void ParseIfd(
        byte[] buffer,
        uint offset,
        bool isLittleEndian,
        Action<ushort, ushort, uint, uint, byte[]> onEntry)
    {
        if (offset + 2 > buffer.Length) return;
        ushort count = ReadUInt16(buffer, (int)offset, isLittleEndian);
        int pos = (int)offset + 2;

        for (int i = 0; i < count; i++)
        {
            if (pos + 12 > buffer.Length) break;
            ushort tag = ReadUInt16(buffer, pos, isLittleEndian);
            ushort type = ReadUInt16(buffer, pos + 2, isLittleEndian);
            uint entryCount = ReadUInt32(buffer, pos + 4, isLittleEndian);
            uint valOrOffset = ReadUInt32(buffer, pos + 8, isLittleEndian);

            int typeSize = GetTiffTypeSize(type);
            long totalBytes = (long)entryCount * typeSize;

            byte[] rawBytes;
            if (totalBytes <= 4 && totalBytes > 0)
            {
                rawBytes = new byte[totalBytes];
                Buffer.BlockCopy(buffer, pos + 8, rawBytes, 0, (int)totalBytes);
            }
            else if (totalBytes > 4 && valOrOffset + totalBytes <= buffer.Length)
            {
                rawBytes = new byte[totalBytes];
                Buffer.BlockCopy(buffer, (int)valOrOffset, rawBytes, 0, (int)totalBytes);
            }
            else
            {
                rawBytes = BitConverter.GetBytes(valOrOffset);
            }

            onEntry(tag, type, entryCount, valOrOffset, rawBytes);
            pos += 12;
        }
    }

    private static ushort ReadUInt16(byte[] buffer, int offset, bool isLittleEndian)
    {
        if (offset + 2 > buffer.Length) return 0;
        return isLittleEndian
            ? (ushort)(buffer[offset] | (buffer[offset + 1] << 8))
            : (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
    }

    private static uint ReadUInt32(byte[] buffer, int offset, bool isLittleEndian)
    {
        if (offset + 4 > buffer.Length) return 0;
        return isLittleEndian
            ? (uint)(buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24))
            : (uint)((buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3]);
    }

    private static int GetTiffTypeSize(ushort type) => type switch
    {
        1 => 1, // BYTE
        2 => 1, // ASCII
        3 => 2, // SHORT
        4 => 4, // LONG
        5 => 8, // RATIONAL
        7 => 1, // UNDEFINED
        9 => 4, // SLONG
        10 => 8, // SRATIONAL
        _ => 1
    };

    private static string ParseAsciiString(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return string.Empty;
        int len = bytes.Length;
        while (len > 0 && bytes[len - 1] == 0) len--;
        return Encoding.ASCII.GetString(bytes, 0, len);
    }

    private static bool IsJpeg(byte[] data) =>
        data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8;

    private static bool IsHeifContainer(byte[] data)
    {
        if (data == null || data.Length < 12) return false;
        if (data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p')
            return true;
        if (data[4] == (byte)'m' && data[5] == (byte)'e' && data[6] == (byte)'t' && data[7] == (byte)'a')
            return true;
        return false;
    }

    public static byte[]? ExtractTiff(byte[] data, string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".heic" or ".heif" || IsHeifContainer(data))
        {
            return ExtractHeicTiff(data);
        }
        if (ext is ".jpg" or ".jpeg" || IsJpeg(data))
        {
            return ExtractJpegTiff(data);
        }
        return ExtractJpegTiff(data) ?? ExtractHeicTiff(data);
    }

    private static byte[]? ExtractJpegTiff(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        int pos = 2;
        while (pos + 4 <= data.Length)
        {
            if (data[pos] != 0xFF) break;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) break;
            byte marker = data[pos++];
            if (marker == 0xDA || marker == 0xD9) break; // SOS or EOI
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (pos + 2 > data.Length) break;
            int len = (data[pos] << 8) | data[pos + 1];
            if (len < 2 || pos + len > data.Length) break;

            if (marker == 0xE1) // APP1
            {
                if (len >= 8 && pos + 8 <= data.Length &&
                    data[pos + 2] == 'E' && data[pos + 3] == 'x' && data[pos + 4] == 'i' && data[pos + 5] == 'f' &&
                    data[pos + 6] == 0 && data[pos + 7] == 0)
                {
                    int tiffLen = len - 8;
                    byte[] tiff = new byte[tiffLen];
                    Buffer.BlockCopy(data, pos + 8, tiff, 0, tiffLen);
                    return tiff;
                }
            }
            pos += len;
        }
        return null;
    }

    private static byte[]? ExtractHeicTiff(byte[] data)
    {
        if (data.Length < 16) return null;
        if (!NativeHeifBoxParser.TryLocateExifItem(data, out long offset, out long length, out _))
        {
            return null;
        }

        if (offset < 0 || length < 4 || (ulong)offset + (ulong)length > (ulong)data.Length)
        {
            return null;
        }

        int itemStart = (int)offset;
        int itemLen = (int)length;

        uint tiffHeaderOffset = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(itemStart, 4));

        int[] candidateStarts = [
            itemStart + 4 + (int)tiffHeaderOffset,
            itemStart + 10,
            itemStart + 4,
            itemStart
        ];

        foreach (int tiffStart in candidateStarts)
        {
            if (tiffStart >= itemStart && tiffStart + 4 <= itemStart + itemLen)
            {
                bool isTiff = (data[tiffStart] == 0x49 && data[tiffStart + 1] == 0x49 && data[tiffStart + 2] == 0x2A && data[tiffStart + 3] == 0x00) ||
                              (data[tiffStart] == 0x4D && data[tiffStart + 1] == 0x4D && data[tiffStart + 2] == 0x00 && data[tiffStart + 3] == 0x2A);
                if (isTiff)
                {
                    int tiffLen = (itemStart + itemLen) - tiffStart;
                    byte[] tiff = new byte[tiffLen];
                    Buffer.BlockCopy(data, tiffStart, tiff, 0, tiffLen);
                    return tiff;
                }
            }
        }

        return null;
    }

    public static byte[]? ExtractIcc(byte[] data, string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".heic" or ".heif" || IsHeifContainer(data))
        {
            return ExtractHeicIcc(data);
        }

        if (ext is ".jpg" or ".jpeg" || IsJpeg(data))
        {
            return ExtractJpegIcc(data);
        }

        return ExtractJpegIcc(data) ?? ExtractHeicIcc(data);
    }

    private static byte[]? ExtractJpegIcc(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        int pos = 2;
        List<byte[]> chunks = new();
        while (pos + 4 <= data.Length)
        {
            if (data[pos] != 0xFF) break;
            while (pos < data.Length && data[pos] == 0xFF) pos++;
            if (pos >= data.Length) break;
            byte marker = data[pos++];
            if (marker == 0xDA || marker == 0xD9) break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (pos + 2 > data.Length) break;
            int len = (data[pos] << 8) | data[pos + 1];
            if (len < 2 || pos + len > data.Length) break;

            if (marker == 0xE2) // APP2
            {
                if (len >= 14 && pos + 14 <= data.Length &&
                    data[pos + 2] == 'I' && data[pos + 3] == 'C' && data[pos + 4] == 'C' &&
                    data[pos + 5] == '_' && data[pos + 6] == 'P' && data[pos + 7] == 'R' &&
                    data[pos + 8] == 'O' && data[pos + 9] == 'F' && data[pos + 10] == 'I' &&
                    data[pos + 11] == 'L' && data[pos + 12] == 'E' && data[pos + 13] == 0)
                {
                    int payloadLen = len - 14;
                    byte[] chunk = new byte[payloadLen];
                    Buffer.BlockCopy(data, pos + 14, chunk, 0, payloadLen);
                    chunks.Add(chunk);
                }
            }
            pos += len;
        }

        if (chunks.Count == 1) return chunks[0];
        if (chunks.Count > 1)
        {
            int total = chunks.Sum(c => c.Length);
            byte[] combined = new byte[total];
            int offset = 0;
            foreach (var c in chunks)
            {
                Buffer.BlockCopy(c, 0, combined, offset, c.Length);
                offset += c.Length;
            }
            return combined;
        }

        return null;
    }

    private static byte[]? ExtractHeicIcc(byte[] data)
    {
        var metaChildren = GetMetaChildren(data, out _);
        if (metaChildren == null) return null;

        HeifBoxHeader? iprpBox = null;
        foreach (var b in metaChildren)
        {
            if (b.Type == "iprp")
            {
                if (iprpBox != null) return null;
                iprpBox = b;
            }
        }
        if (iprpBox == null || iprpBox.Value.BodyLength < 8) return null;

        var iprpChildren = ParseSequentialBoxes(data, iprpBox.Value.BodyStart, iprpBox.Value.BodyLength);
        if (iprpChildren == null) return null;

        HeifBoxHeader? ipcoBox = null;
        HeifBoxHeader? ipmaBox = null;
        foreach (var b in iprpChildren)
        {
            if (b.Type == "ipco")
            {
                if (ipcoBox != null) return null;
                ipcoBox = b;
            }
            else if (b.Type == "ipma")
            {
                if (ipmaBox != null) return null;
                ipmaBox = b;
            }
        }
        if (ipcoBox == null || ipcoBox.Value.BodyLength < 8) return null;

        var propBoxes = ParseSequentialBoxes(data, ipcoBox.Value.BodyStart, ipcoBox.Value.BodyLength);
        if (propBoxes == null) return null;

        var colrProps = new List<(int Index, HeifBoxHeader Box)>();
        for (int i = 0; i < propBoxes.Count; i++)
        {
            if (propBoxes[i].Type == "colr")
            {
                colrProps.Add((i + 1, propBoxes[i]));
            }
        }

        if (colrProps.Count == 0) return null;

        if (colrProps.Count == 1)
        {
            var colr = colrProps[0].Box;
            byte[] bytes = new byte[colr.BoxLength];
            Buffer.BlockCopy(data, colr.BoxStart, bytes, 0, colr.BoxLength);
            return bytes;
        }

        uint? primaryId = ExtractHeicPrimaryItemId(data);
        if (primaryId != null && ipmaBox != null)
        {
            var associatedIndices = GetItemPropertyAssociations(data, ipmaBox.Value, primaryId.Value);
            var matching = colrProps.Where(cp => associatedIndices.Contains(cp.Index)).ToList();
            if (matching.Count == 1)
            {
                var colr = matching[0].Box;
                byte[] bytes = new byte[colr.BoxLength];
                Buffer.BlockCopy(data, colr.BoxStart, bytes, 0, colr.BoxLength);
                return bytes;
            }
        }

        return null;
    }

    private static HashSet<int> GetItemPropertyAssociations(byte[] data, HeifBoxHeader ipmaBox, uint targetItemId)
    {
        var result = new HashSet<int>();
        if (ipmaBox.BodyLength < 8) return result;

        int p = ipmaBox.BodyStart;
        int end = ipmaBox.BodyStart + ipmaBox.BodyLength;

        byte ver = data[p++];
        int flags = (data[p++] << 16) | (data[p++] << 8) | data[p++];
        bool isLargePropertyIndex = (flags & 1) != 0;

        if (p + 4 > end) return result;
        uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
        p += 4;

        for (uint i = 0; i < entryCount && p < end; i++)
        {
            uint itemId;
            if (ver < 1)
            {
                if (p + 2 > end) break;
                itemId = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                p += 2;
            }
            else
            {
                if (p + 4 > end) break;
                itemId = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
                p += 4;
            }

            if (p >= end) break;
            byte assocCount = data[p++];

            for (byte a = 0; a < assocCount && p < end; a++)
            {
                int propIndex;
                if (isLargePropertyIndex)
                {
                    if (p + 2 > end) break;
                    ushort raw = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                    p += 2;
                    propIndex = raw & 0x7FFF;
                }
                else
                {
                    byte raw = data[p++];
                    propIndex = raw & 0x7F;
                }

                if (itemId == targetItemId)
                {
                    result.Add(propIndex);
                }
            }
        }

        return result;
    }

    public static string ExtractXmp(byte[] data, string? path = null)
    {
        if (data.Length < 32) return string.Empty;

        string ext = !string.IsNullOrEmpty(path) ? Path.GetExtension(path).ToLowerInvariant() : string.Empty;

        if ((ext is ".jpg" or ".jpeg" || IsJpeg(data)) && data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            int p = 2;
            byte[] xmpHeader = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
            while (p + 4 <= data.Length)
            {
                if (data[p] != 0xFF) break;
                while (p < data.Length && data[p] == 0xFF) p++;
                if (p >= data.Length) break;
                byte marker = data[p++];
                if (marker == 0xDA || marker == 0xD9) break;
                if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
                if (p + 2 > data.Length) break;
                int len = (data[p] << 8) | data[p + 1];
                if (len < 2 || p + len > data.Length) break;

                if (marker == 0xE1 && len >= xmpHeader.Length + 2)
                {
                    if (data.AsSpan(p + 2, xmpHeader.Length).SequenceEqual(xmpHeader))
                    {
                        int xmlStart = p + 2 + xmpHeader.Length;
                        int xmlLen = len - 2 - xmpHeader.Length;
                        return ExtractXmlFragment(Encoding.UTF8.GetString(data, xmlStart, xmlLen));
                    }
                }
                p += len;
            }
            return string.Empty;
        }

        if (ext is ".heic" or ".heif" || IsHeifContainer(data))
        {
            if (NativeHeifBoxParser.TryLocateXmpItem(data, out long offset, out long length, out _) &&
                offset >= 0 && length > 0 && (ulong)offset + (ulong)length <= (ulong)data.Length)
            {
                string xmpStr = Encoding.UTF8.GetString(data, (int)offset, (int)length);
                return ExtractXmlFragment(xmpStr);
            }
            return string.Empty;
        }

        var trimmed = data.AsSpan().TrimStart(" \t\r\n"u8);
        if (trimmed.StartsWith("<?xml"u8) || trimmed.StartsWith("<x:xmpmeta"u8) || trimmed.StartsWith("<rdf:RDF"u8))
        {
            return ExtractXmlFragment(Encoding.UTF8.GetString(data));
        }

        return string.Empty;
    }

    private static string ExtractXmlFragment(string text)
    {
        int start = text.IndexOf("<x:xmpmeta", StringComparison.OrdinalIgnoreCase);
        if (start < 0) start = text.IndexOf("<rdf:RDF", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return string.Empty;

        int end = text.IndexOf("</x:xmpmeta>", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) end = text.IndexOf("</rdf:RDF>", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0) return string.Empty;

        int endTagLen = text.Substring(end).StartsWith("</x:xmpmeta>", StringComparison.OrdinalIgnoreCase) ? 12 : 10;
        return text.Substring(start, end + endTagLen - start);
    }

    public static Dictionary<string, string> ExtractNonTargetXmpProperties(string xmpText)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(xmpText)) return dict;

        try
        {
            var doc = XDocument.Parse(xmpText);
            foreach (var elem in doc.Descendants())
            {
                string localName = elem.Name.LocalName;
                string ns = elem.Name.NamespaceName;

                if (IsMotionPhotoItem(elem))
                {
                    continue;
                }

                if (IsProtocolNamespaceOrName(localName, ns))
                {
                    continue;
                }

                string elemPath = GetElementPath(elem);

                if (!elem.HasElements && !string.IsNullOrWhiteSpace(elem.Value))
                {
                    dict[$"elem:{elemPath}"] = elem.Value.Trim();
                }

                foreach (var attr in elem.Attributes())
                {
                    if (attr.IsNamespaceDeclaration) continue;
                    string aLocal = attr.Name.LocalName;
                    string aNs = attr.Name.NamespaceName;
                    if (IsProtocolNamespaceOrName(aLocal, aNs)) continue;

                    dict[$"attr:{elemPath}@{aNs}:{aLocal}"] = attr.Value.Trim();
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to parse XMP XML into dictionary: {ex.Message}");
        }

        return dict;
    }

    private static bool IsMotionPhotoItem(XElement elem)
    {
        foreach (var desc in elem.DescendantsAndSelf())
        {
            foreach (var attr in desc.Attributes())
            {
                if (attr.Name.LocalName.Equals("Semantic", StringComparison.OrdinalIgnoreCase) &&
                    attr.Value.Trim().Equals("MotionPhoto", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (desc.Name.LocalName.Equals("Semantic", StringComparison.OrdinalIgnoreCase) &&
                desc.Value.Trim().Equals("MotionPhoto", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        for (var p = elem.Parent; p != null; p = p.Parent)
        {
            foreach (var attr in p.Attributes())
            {
                if (attr.Name.LocalName.Equals("Semantic", StringComparison.OrdinalIgnoreCase) &&
                    attr.Value.Trim().Equals("MotionPhoto", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string GetElementPath(XElement elem)
    {
        var parts = new List<string>();
        for (var cur = elem; cur != null; cur = cur.Parent)
        {
            string name = cur.Name.LocalName;
            var semAttr = cur.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("Semantic", StringComparison.OrdinalIgnoreCase));
            if (semAttr != null)
            {
                name += $"[Semantic={semAttr.Value}]";
            }
            else
            {
                var semElem = cur.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("Semantic", StringComparison.OrdinalIgnoreCase));
                if (semElem != null)
                {
                    name += $"[Semantic={semElem.Value.Trim()}]";
                }
                else if (cur.Parent != null)
                {
                    int index = cur.ElementsBeforeSelf(cur.Name).Count();
                    if (index > 0)
                    {
                        name += $"[{index}]";
                    }
                }
            }
            parts.Add(name);
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    private static bool IsProtocolNamespaceOrName(string name, string ns)
    {
        if (ns.Contains("camera", StringComparison.OrdinalIgnoreCase) ||
            ns.Contains("livephotobox", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Contains("MotionPhoto", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("MicroVideo", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("LivePhoto", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("SpecialTypeID", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("MovingPhoto", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (name.StartsWith("GCamera:", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("OpCamera:", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("VCamera:", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("LivePhotoBox:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (name.Equals("MotionPhoto", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MotionPhotoVersion", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MotionPhotoPresentationTimestampUs", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MicroVideo", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MicroVideoVersion", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MicroVideoOffset", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("MicroVideoPresentationTimestampUs", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static string? ExtractJpegEntropyScanSha256(byte[] data)
    {
        if (data == null || data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        int p = 2;
        while (p + 4 <= data.Length)
        {
            if (data[p] != 0xFF) break;
            while (p < data.Length && data[p] == 0xFF) p++;
            if (p >= data.Length) break;
            byte marker = data[p++];
            if (marker == 0xDA)
            {
                if (p + 2 > data.Length) return null;
                int sosHeaderLen = (data[p] << 8) | data[p + 1];
                int scanStart = p + sosHeaderLen;
                if (scanStart > data.Length) return null;

                int scanEnd = -1;
                for (int i = scanStart; i + 1 < data.Length; i++)
                {
                    if (data[i] == 0xFF)
                    {
                        byte next = data[i + 1];
                        if (next == 0x00 || (next >= 0xD0 && next <= 0xD7))
                        {
                            i++;
                            continue;
                        }
                        if (next == 0xD9)
                        {
                            scanEnd = i;
                            break;
                        }
                    }
                }

                if (scanEnd <= scanStart) return null;
                using var sha = SHA256.Create();
                byte[] hash = sha.ComputeHash(data, scanStart, scanEnd - scanStart);
                return Convert.ToHexString(hash);
            }
            if (marker == 0xD9) break;
            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7)) continue;
            if (p + 2 > data.Length) break;
            int len = (data[p] << 8) | data[p + 1];
            if (len < 2 || p + len > data.Length) break;
            p += len;
        }
        return null;
    }

    public readonly struct HeifBoxHeader
    {
        public readonly string Type;
        public readonly int HeaderSize;
        public readonly int BoxStart;
        public readonly int BoxLength;
        public readonly int BodyStart;
        public readonly int BodyLength;

        public HeifBoxHeader(string type, int headerSize, int boxStart, int boxLength, int bodyStart, int bodyLength)
        {
            Type = type;
            HeaderSize = headerSize;
            BoxStart = boxStart;
            BoxLength = boxLength;
            BodyStart = bodyStart;
            BodyLength = bodyLength;
        }
    }

    public static List<HeifBoxHeader>? ParseSequentialBoxes(byte[] data, int start, int length)
    {
        if (data == null || start < 0 || length < 8 || start + length > data.Length)
            return null;

        var boxes = new List<HeifBoxHeader>();
        int p = start;
        int end = start + length;

        while (p + 8 <= end)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            string type = Encoding.ASCII.GetString(data, p + 4, 4);
            int headerSize = 8;
            long actualSize = size32;

            if (size32 == 1)
            {
                if (p + 16 > end) return null;
                actualSize = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(p + 8, 8));
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                actualSize = end - p;
            }

            if (actualSize < headerSize || p + actualSize > end)
            {
                return null;
            }

            boxes.Add(new HeifBoxHeader(type, headerSize, p, (int)actualSize, p + headerSize, (int)(actualSize - headerSize)));
            p += (int)actualSize;
        }

        if (p != end) return null;
        return boxes;
    }

    private static HeifBoxHeader? FindUniqueMetaBox(byte[] data)
    {
        var topBoxes = ParseSequentialBoxes(data, 0, data.Length);
        if (topBoxes == null) return null;

        HeifBoxHeader? metaBox = null;
        foreach (var b in topBoxes)
        {
            if (b.Type == "meta")
            {
                if (metaBox != null) return null;
                metaBox = b;
            }
        }
        return metaBox;
    }

    private static List<HeifBoxHeader>? GetMetaChildren(byte[] data, out HeifBoxHeader metaBox)
    {
        metaBox = default;
        var metaOpt = FindUniqueMetaBox(data);
        if (metaOpt == null) return null;
        metaBox = metaOpt.Value;

        if (metaBox.BodyLength < 4) return null;

        return ParseSequentialBoxes(data, metaBox.BodyStart + 4, metaBox.BodyLength - 4);
    }

    public static byte[]? ExtractHeicItemPayload(byte[] data, uint targetItemId)
    {
        var metaChildren = GetMetaChildren(data, out _);
        if (metaChildren == null) return null;

        HeifBoxHeader? ilocBox = null;
        foreach (var b in metaChildren)
        {
            if (b.Type == "iloc")
            {
                if (ilocBox != null) return null;
                ilocBox = b;
            }
        }
        if (ilocBox == null || ilocBox.Value.BodyLength < 8) return null;

        int p = ilocBox.Value.BodyStart;
        int ilocEnd = ilocBox.Value.BodyStart + ilocBox.Value.BodyLength;

        byte ver = data[p++];
        p += 3;
        if (p + 2 > ilocEnd) return null;
        int offsetSize = (data[p] >> 4) & 0x0F;
        int lengthSize = data[p] & 0x0F;
        int baseOffsetSize = (data[p + 1] >> 4) & 0x0F;
        int indexSize = (ver == 1 || ver == 2) ? (data[p + 1] & 0x0F) : 0;
        p += 2;

        uint itemCount = 0;
        if (ver < 2)
        {
            if (p + 2 > ilocEnd) return null;
            itemCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
            p += 2;
        }
        else
        {
            if (p + 4 > ilocEnd) return null;
            itemCount = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
            p += 4;
        }

        for (uint it = 0; it < itemCount; it++)
        {
            uint itemId = 0;
            if (ver < 2)
            {
                if (p + 2 > ilocEnd) return null;
                itemId = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                p += 2;
            }
            else
            {
                if (p + 4 > ilocEnd) return null;
                itemId = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
                p += 4;
            }
            if (ver == 1 || ver == 2)
            {
                if (p + 2 > ilocEnd) return null;
                p += 2;
            }
            if (p + 2 > ilocEnd) return null;
            p += 2;
            ulong baseOffset = 0;
            for (int b = 0; b < baseOffsetSize; b++) { if (p >= ilocEnd) return null; baseOffset = (baseOffset << 8) | data[p++]; }
            if (p + 2 > ilocEnd) return null;
            ushort extentCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
            p += 2;

            if (itemId == targetItemId)
            {
                if (extentCount != 1) return null;

                if ((ver == 1 || ver == 2) && indexSize > 0) p += indexSize;
                ulong extentOffset = 0;
                for (int b = 0; b < offsetSize; b++) { if (p >= ilocEnd) return null; extentOffset = (extentOffset << 8) | data[p++]; }
                ulong extentLength = 0;
                for (int b = 0; b < lengthSize; b++) { if (p >= ilocEnd) return null; extentLength = (extentLength << 8) | data[p++]; }

                ulong absOffset = baseOffset + extentOffset;
                if (absOffset + extentLength <= (ulong)data.Length && extentLength > 0)
                {
                    byte[] payload = new byte[extentLength];
                    Buffer.BlockCopy(data, (int)absOffset, payload, 0, (int)extentLength);
                    return payload;
                }
                return null;
            }

            for (ushort e = 0; e < extentCount; e++)
            {
                if ((ver == 1 || ver == 2) && indexSize > 0) p += indexSize;
                p += offsetSize + lengthSize;
                if (p > ilocEnd) return null;
            }
        }
        return null;
    }

    public static uint? ExtractHeicPrimaryItemId(byte[] data)
    {
        var metaChildren = GetMetaChildren(data, out _);
        if (metaChildren == null) return null;

        HeifBoxHeader? pitmBox = null;
        foreach (var b in metaChildren)
        {
            if (b.Type == "pitm")
            {
                if (pitmBox != null) return null;
                pitmBox = b;
            }
        }
        if (pitmBox == null || pitmBox.Value.BodyLength < 4) return null;

        int p = pitmBox.Value.BodyStart;
        byte version = data[p];
        if (version == 0 && pitmBox.Value.BodyLength >= 6)
        {
            return BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 4, 2));
        }
        else if (version == 1 && pitmBox.Value.BodyLength >= 8)
        {
            return BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + 4, 4));
        }
        return null;
    }

    public static string? ExtractHeicPrimaryItemSha256(byte[] data)
    {
        if (data == null || data.Length < 16) return null;
        uint? primaryIdOpt = ExtractHeicPrimaryItemId(data);
        if (primaryIdOpt != null)
        {
            byte[]? payload = ExtractHeicItemPayload(data, primaryIdOpt.Value);
            if (payload != null)
            {
                using var sha = SHA256.Create();
                return Convert.ToHexString(sha.ComputeHash(payload));
            }
            return null;
        }

        return null;
    }

    public static HeicAuxRelationSnapshot? ExtractHeicAuxRelationSnapshot(byte[] data)
    {
        if (data == null || data.Length < 16) return null;
        uint? primaryIdOpt = ExtractHeicPrimaryItemId(data);
        if (primaryIdOpt == null) return null;
        uint primaryId = primaryIdOpt.Value;

        var metaChildren = GetMetaChildren(data, out _);
        if (metaChildren == null) return null;

        HeifBoxHeader? irefBox = null;
        foreach (var b in metaChildren)
        {
            if (b.Type == "iref")
            {
                if (irefBox != null) return null;
                irefBox = b;
            }
        }
        if (irefBox == null || irefBox.Value.BodyLength < 4) return null;

        byte irefVer = data[irefBox.Value.BodyStart];
        if (irefVer > 1) return null;

        var irefChildren = ParseSequentialBoxes(data, irefBox.Value.BodyStart + 4, irefBox.Value.BodyLength - 4);
        if (irefChildren == null) return null;

        var candidateRelations = new List<(uint fromId, uint toId, uint auxId)>();
        bool duplicateFound = false;
        var seenPairs = new HashSet<(uint, uint)>();

        foreach (var refBox in irefChildren)
        {
            if (refBox.Type == "auxl")
            {
                int p = refBox.BodyStart;
                int end = refBox.BodyStart + refBox.BodyLength;

                if (irefVer == 0)
                {
                    if (p + 4 > end) return null;
                    uint fromId = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                    ushort refCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 2, 2));
                    p += 4;
                    if (p + refCount * 2 > end) return null;

                    for (int r = 0; r < refCount; r++)
                    {
                        uint toId = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                        p += 2;

                        if (fromId == toId) return null;

                        if (fromId == primaryId || toId == primaryId)
                        {
                            var pair = (fromId, toId);
                            if (!seenPairs.Add(pair))
                            {
                                duplicateFound = true;
                            }
                            uint auxId = (fromId == primaryId) ? toId : fromId;
                            candidateRelations.Add((fromId, toId, auxId));
                        }
                    }
                }
                else if (irefVer == 1)
                {
                    if (p + 6 > end) return null;
                    uint fromId = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
                    ushort refCount = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 4, 2));
                    p += 6;
                    if (p + refCount * 4 > end) return null;

                    for (int r = 0; r < refCount; r++)
                    {
                        uint toId = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
                        p += 4;

                        if (fromId == toId) return null;

                        if (fromId == primaryId || toId == primaryId)
                        {
                            var pair = (fromId, toId);
                            if (!seenPairs.Add(pair))
                            {
                                duplicateFound = true;
                            }
                            uint auxId = (fromId == primaryId) ? toId : fromId;
                            candidateRelations.Add((fromId, toId, auxId));
                        }
                    }
                }
            }
        }

        if (duplicateFound) return null;
        if (candidateRelations.Count != 1) return null;

        var singleRel = candidateRelations[0];
        byte[]? payload = ExtractHeicItemPayload(data, singleRel.auxId);
        if (payload == null) return null;

        using var sha = SHA256.Create();
        string payloadSha = Convert.ToHexString(sha.ComputeHash(payload));
        return new HeicAuxRelationSnapshot(primaryId, singleRel.auxId, singleRel.fromId, singleRel.toId, payloadSha);
    }
}

// ==================== Merged from SyntheticProtocolFixtures.cs ====================

internal static class SyntheticProtocolFixtures
{
    private static readonly byte[] MinimalJpegHeader = [
        0xFF, 0xD8, // SOI
        0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x48, 0x00, 0x48, 0x00, 0x00, // APP0 JFIF
    ];

    private static readonly byte[] MinimalJpegBody = [
        0xFF, 0xDB, 0x00, 0x43, 0x00, // DQT
        0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08, 0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14,
        0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12, 0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A,
        0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20, 0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C,
        0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27, 0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32,
        0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x10, 0x00, 0x10, 0x01, 0x01, 0x11, 0x00, // SOF0 16x16
        0xFF, 0xC4, 0x00, 0x1F, 0x00, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, // DHT DC0
        0xFF, 0xC4, 0x00, 0x1F, 0x10, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, // DHT AC0
        0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, // SOS
        0x7F, 0xFF, 0x00, 0x00, // Scan entropy data
        0xFF, 0xD9 // EOI
    ];

    public static byte[] CreateMinimalJpeg()
    {
        using var ms = new MemoryStream();
        ms.Write(MinimalJpegHeader);
        ms.Write(MinimalJpegBody);
        return ms.ToArray();
    }

    public static byte[] CreateJpegWithApp1(byte[] app1Payload)
    {
        using var ms = new MemoryStream();
        ms.Write(MinimalJpegHeader);

        // Write APP1 segment
        ms.WriteByte(0xFF);
        ms.WriteByte(0xE1);
        int segLen = app1Payload.Length + 2;
        ms.WriteByte((byte)(segLen >> 8));
        ms.WriteByte((byte)(segLen & 0xFF));
        ms.Write(app1Payload);

        ms.Write(MinimalJpegBody);
        return ms.ToArray();
    }

    public static byte[] CreateJpegWithXmp(string xmpContent)
    {
        byte[] xmpHeader = Encoding.UTF8.GetBytes("http://ns.adobe.com/xap/1.0/\0");
        byte[] xmpBody = Encoding.UTF8.GetBytes(xmpContent);
        byte[] payload = new byte[xmpHeader.Length + xmpBody.Length];
        Buffer.BlockCopy(xmpHeader, 0, payload, 0, xmpHeader.Length);
        Buffer.BlockCopy(xmpBody, 0, payload, xmpHeader.Length, xmpBody.Length);
        return CreateJpegWithApp1(payload);
    }

    public static byte[] CreateMinimalMp4()
    {
        static byte[] Box(string type, byte[] payload)
        {
            using var ms = new MemoryStream();
            WriteUInt32(ms, checked((uint)(8 + payload.Length)));
            ms.Write(Encoding.ASCII.GetBytes(type));
            ms.Write(payload);
            return ms.ToArray();
        }

        static byte[] FullBox(uint entryCount, byte[] entries)
        {
            using var ms = new MemoryStream();
            WriteUInt32(ms, 0);
            WriteUInt32(ms, entryCount);
            ms.Write(entries);
            return ms.ToArray();
        }

        static void WriteUInt32(Stream stream, uint value)
        {
            stream.WriteByte((byte)(value >> 24));
            stream.WriteByte((byte)(value >> 16));
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        byte[] ftyp = Box("ftyp", [
            (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0,
            (byte)'i', (byte)'s', (byte)'o', (byte)'m']);
        byte[] sample = [0x00, 0x00, 0x00, 0x01];
        byte[] mdat = Box("mdat", sample);
        byte[] stsd = Box("stsd", FullBox(1, Box("avc1", [])));
        byte[] stts = Box("stts", FullBox(1, [0, 0, 0, 1, 0, 0, 0, 1]));
        byte[] stsc = Box("stsc", FullBox(1, [0, 0, 0, 1, 0, 0, 0, 1]));
        // first_chunk=1, samples_per_chunk=1, sample_description_index=1.
        stsc = Box("stsc", FullBox(1, [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1]));
        byte[] stsz = Box("stsz", [0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 1]);
        // ftyp is 20 bytes; the first sample starts after mdat's 8-byte header.
        byte[] stco = Box("stco", [0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 28]);
        byte[] stbl = Box("stbl", [.. stsd, .. stts, .. stsc, .. stsz, .. stco]);
        byte[] minf = Box("minf", stbl);
        byte[] hdlr = Box("hdlr", [
            0, 0, 0, 0, 0, 0, 0, 0,
            (byte)'v', (byte)'i', (byte)'d', (byte)'e',
            0, 0, 0, 0, 0, 0, 0, 0]);
        byte[] mdia = Box("mdia", [.. hdlr, .. minf]);
        byte[] trak = Box("trak", mdia);
        byte[] moov = Box("moov", trak);
        using var result = new MemoryStream();
        result.Write(ftyp);
        result.Write(mdat);
        result.Write(moov);
        return result.ToArray();
    }

    public static byte[] CreateGoogleV2JpegWithHuaweiFooter(bool includeHuaweiClaim)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        const int footerLength = 60;
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length + footerLength}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        byte[] footer = new byte[footerLength];
        footer[3] = footerLength;
        Encoding.ASCII.GetBytes("free").CopyTo(footer, 4);
        if (includeHuaweiClaim)
        {
            Encoding.ASCII.GetBytes("LIVE_").CopyTo(footer, 40);
            Encoding.ASCII.GetBytes((dummyMp4.Length + 20).ToString()).CopyTo(footer, 45);
        }

        using var result = new MemoryStream();
        result.Write(jpeg);
        result.Write(dummyMp4);
        result.Write(footer);
        return result.ToArray();
    }

    public static byte[] CreateHuaweiJpegWithIncompleteGoogleV2Claim()
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        byte[] footer = new byte[60];
        Encoding.ASCII.GetBytes("LIVE_").CopyTo(footer, 40);
        Encoding.ASCII.GetBytes((dummyMp4.Length + 20).ToString()).CopyTo(footer, 45);

        using var result = new MemoryStream();
        result.Write(jpeg);
        result.Write(dummyMp4);
        result.Write(footer);
        return result.ToArray();
    }

    public static byte[] CreateHuaweiJpegWithSplitIncompleteGoogleV2Claim()
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" /><rdf:Description rdf:about=\"\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        byte[] footer = new byte[60];
        Encoding.ASCII.GetBytes("LIVE_").CopyTo(footer, 40);
        Encoding.ASCII.GetBytes((dummyMp4.Length + 20).ToString()).CopyTo(footer, 45);

        using var result = new MemoryStream();
        result.Write(jpeg);
        result.Write(dummyMp4);
        result.Write(footer);
        return result.ToArray();
    }

    public static void CreateGoogleV1Jpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2Jpeg(string outputPath, bool withGainMap = true)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string gainMapItem = withGainMap
            ? $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li>"
            : "";

        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li>{gainMapItem}<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        if (withGainMap) fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoJpeg(string outputPath, bool withVendorTail = false)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyTail = withVendorTail ? [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF] : [];
        int totalMotionItemLength = dummyMp4.Length + dummyTail.Length;

        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\" OpCamera:MotionPhotoPrimaryPresentationTimestampUs=\"123\" OpCamera:MotionPhotoEnable=\"True\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{totalMotionItemLength}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
        if (withVendorTail) fs.Write(dummyTail);
    }

    public static void CreateOppoVideoLengthOnlyJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" OpCamera:VideoLength=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongOwnerJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"wrong_vendor\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoItemLengthSmallerThanVideoLength(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"5\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongMotionMimeJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/avi\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongPrimaryMimeJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoWrongGainMapMimeJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoGainMapMissingLengthJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoGainMapZeroLengthJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"2\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoUnsupportedVersionJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"99\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateOppoConflictingVersionJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:OpCamera=\"http://ns.oplus.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" OpCamera:OLivePhotoVersion=\"1\" OpCamera:VideoLength=\"{dummyMp4.Length}\" OpCamera:MotionPhotoOwner=\"oplus\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory><OpCamera:OLivePhotoVersion>2</OpCamera:OLivePhotoVersion></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegMissingMicroVideo(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegDisabledMicroVideo(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"0\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegUnsupportedVersion(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"99\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegConflictingOffset(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"99999\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV1JpegStaleInV2(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" GCamera:MicroVideo=\"1\" GCamera:MicroVideoVersion=\"1\" GCamera:MicroVideoOffset=\"{dummyMp4.Length}\" /></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMissingVersion(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegPrimaryNotFirst(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegDuplicateMotionPhoto(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWrongMotionMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/avi\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegDuplicateGainMap(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMultipleItemsInSameLi(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"4\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegExtendedXmpShadow(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        const string guid = "1234567890ABCDEF1234567890ABCDEF";
        string directory = "<Container:Directory><rdf:Seq>" +
            "<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li>" +
            $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li>" +
            "</rdf:Seq></Container:Directory>";
        string standardXmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><!--{guid}-->{directory}</rdf:Description></rdf:RDF></x:xmpmeta>";
        string shadowXmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\">{directory}</rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(standardXmp);

        byte[] extHeader = "http://ns.adobe.com/xmp/extension/\0"u8.ToArray();
        byte[] guidBytes = Encoding.ASCII.GetBytes(guid);
        byte[] shadowBytes = Encoding.UTF8.GetBytes(shadowXmp);
        byte[] extPayload = new byte[extHeader.Length + guidBytes.Length + 8 + shadowBytes.Length];
        Buffer.BlockCopy(extHeader, 0, extPayload, 0, extHeader.Length);
        Buffer.BlockCopy(guidBytes, 0, extPayload, extHeader.Length, guidBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(extPayload.AsSpan(extHeader.Length + guidBytes.Length, 4), (uint)shadowBytes.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(extPayload.AsSpan(extHeader.Length + guidBytes.Length + 4, 4), 0);
        Buffer.BlockCopy(shadowBytes, 0, extPayload, extHeader.Length + guidBytes.Length + 8, shadowBytes.Length);
        int app1Length = checked(extPayload.Length + 2);
        byte[] extApp1 = [0xFF, 0xE1, (byte)(app1Length >> 8), (byte)app1Length, .. extPayload];

        int sos = -1;
        for (int i = 2; i + 1 < jpeg.Length; i++)
        {
            if (jpeg[i] == 0xFF && jpeg[i + 1] == 0xDA) { sos = i; break; }
        }
        if (sos < 0) throw new InvalidDataException("Synthetic JPEG has no SOS marker.");
        using var fs = File.Create(outputPath);
        fs.Write(jpeg.AsSpan(0, sos));
        fs.Write(extApp1);
        fs.Write(jpeg.AsSpan(sos));
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWrongGainMapMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMissingPrimaryMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWrongPrimaryMime(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegNonzeroPadding(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] padding = new byte[16];

        string template = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"{0:D6}\" Item:Padding=\"16\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"" + dummyMp4.Length + "\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";

        byte[] pass1 = CreateJpegWithXmp(string.Format(template, 0));
        byte[] jpeg = CreateJpegWithXmp(string.Format(template, pass1.Length));

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(padding);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegMalformedPadding(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"invalid_pad\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegUndeclaredGapToMotionPhoto(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] gap = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF, 0x11, 0x22];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(gap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegUndeclaredGapToGainMap(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] gap = [0x55, 0x66, 0x77, 0x88];
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(gap);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2HeicCandidate(string outputPath)
    {
        using var ms = new MemoryStream();
        byte[] ftypPayload = Encoding.ASCII.GetBytes("mif1\0\0\0\0mif1heic");
        WriteBox(ms, "ftyp", ftypPayload);

        string xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/heic\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] xmpBytes = Encoding.UTF8.GetBytes(xmp);

        using var infeMs = new MemoryStream();
        WriteBe16(infeMs, 1);
        WriteBe16(infeMs, 0);
        infeMs.Write(Encoding.ASCII.GetBytes("mime"));
        infeMs.WriteByte(0);
        infeMs.Write(Encoding.ASCII.GetBytes("application/rdf+xml\0"));
        byte[] infeBytes = BuildFullBox("infe", 2, 0, infeMs.ToArray());

        using var iinfMs = new MemoryStream();
        WriteBe16(iinfMs, 1);
        iinfMs.Write(infeBytes);
        byte[] iinfBytes = BuildFullBox("iinf", 0, 0, iinfMs.ToArray());

        using var hdlrMs = new MemoryStream();
        WriteBe32(hdlrMs, 0);
        hdlrMs.Write(Encoding.ASCII.GetBytes("pict"));
        hdlrMs.Write(new byte[12]);
        hdlrMs.WriteByte(0);
        byte[] hdlrBytes = BuildFullBox("hdlr", 0, 0, hdlrMs.ToArray());

        byte[] ilocDummy = BuildIlocBox(0, (uint)xmpBytes.Length);
        int metaBodyLen = hdlrBytes.Length + iinfBytes.Length + ilocDummy.Length;
        int metaBoxLen = 12 + metaBodyLen;
        uint xmpOffset = (uint)(ms.Length + metaBoxLen);

        byte[] ilocReal = BuildIlocBox(xmpOffset, (uint)xmpBytes.Length);

        using var metaInnerMs = new MemoryStream();
        metaInnerMs.Write(hdlrBytes);
        metaInnerMs.Write(iinfBytes);
        metaInnerMs.Write(ilocReal);

        byte[] metaBytes = BuildFullBox("meta", 0, 0, metaInnerMs.ToArray());
        ms.Write(metaBytes);
        ms.Write(xmpBytes);

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateVivoX300MissingVersionJpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoFlags=\"0\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300UnsupportedVersionJpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"2\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300NonThreeItemsJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"1\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"1\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300TwoItemJpeg(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" VCamera:VMotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300WrongMimeJpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"1\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/png\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" Item:Padding=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateAppleCorruptDualJpeg(string outputPath)
    {
        using var mnMs = new MemoryStream();
        mnMs.Write(Encoding.UTF8.GetBytes("Apple iOS\0\0\x01MM"));
        WriteBe16(mnMs, 1);
        WriteBe16(mnMs, 0x0011);
        WriteBe16(mnMs, 2);
        WriteBe32(mnMs, 36);
        WriteBe32(mnMs, 28);
        mnMs.Write(Encoding.UTF8.GetBytes("12345678-ABCD-1234-ABCD-1234567890AB\0"));

        byte[] exifPayload = mnMs.ToArray();
        byte[] app1 = new byte[exifPayload.Length + 6];
        Encoding.UTF8.GetBytes("Exif\0\0").CopyTo(app1, 0);
        Buffer.BlockCopy(exifPayload, 0, app1, 6, exifPayload.Length);

        using var ms = new MemoryStream();
        ms.Write(MinimalJpegHeader);
        ms.WriteByte(0xFF);
        ms.WriteByte(0xE1);
        int segLen = app1.Length + 2;
        ms.WriteByte((byte)(segLen >> 8));
        ms.WriteByte((byte)(segLen & 0xFF));
        ms.Write(app1);
        // Truncated: no MinimalJpegBody or scan data
        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateAppleCorruptDualMov(string outputPath)
    {
        CreateAppleMov(outputPath);
        using var fs = new FileStream(outputPath, FileMode.Append, FileAccess.Write);
        fs.Write([0x01, 0x02, 0x03, 0x04]); // Trailing junk violating exact box consumption
    }

    public static void CreateGoogleV2JpegWithNormalMotionPhotoText(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Camera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" xmlns:Other=\"urn:example:unrelated\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" GCamera:MotionPhoto=\"1\" Camera:MotionPhotoVersion=\"1\" Other:MotionPhoto=\"1\"><dc:description><rdf:Alt><rdf:li xml:lang=\"x-default\">A normal note mentioning MotionPhoto and LIVE_ must survive.</rdf:li></rdf:Alt></dc:description><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></Container:Directory><Container:Item Item:Mime=\"video/mp4\" Other:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /><Other:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateWrongNamespaceMotionPhotoJpeg(string outputPath)
    {
        byte[] dummyMp4 = Encoding.UTF8.GetBytes("DUMMY_MP4_WRONG_NAMESPACE_25B");
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:Other=\"urn:example:unrelated\" xmlns:WrongContainer=\"urn:example:container\" xmlns:WrongItem=\"urn:example:item\" Other:MotionPhoto=\"1\"><WrongContainer:Directory><rdf:Seq><rdf:li><WrongContainer:Item WrongItem:Mime=\"video/mp4\" WrongItem:Semantic=\"MotionPhoto\" WrongItem:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></WrongContainer:Directory><dc:description xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><rdf:li>MotionPhoto is ordinary text here.</rdf:li></dc:description></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWithScopedPrefixRebinding(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\"><note xmlns:GCamera=\"urn:example:unrelated\" GCamera:MotionPhoto=\"keep-this\" /><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        xmp = xmp.Replace("<Container:Directory><rdf:Seq>", "<Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li>");
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWithCompatibleNamespaces(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:cam=\" https://ns.google.com/photos/1.0/camera/ \" xmlns:dir=\"https://ns.google.com/photos/1.0/container/\" xmlns:item=\"http://ns.google.com/photos/1.0/container/item/\" cam:MotionPhoto=\"1\" cam:MotionPhotoVersion=\"1\"><dir:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><dir:Item item:Mime=\"image/jpeg\" item:Semantic=\"Primary\" item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><dir:Item item:Mime=\"video/mp4\" item:Semantic=\"MotionPhoto\" item:Length=\"{dummyMp4.Length}\" item:Padding=\"0\" /></rdf:li></rdf:Seq></dir:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateGoogleV2JpegWithCrossDescriptionOwner(string outputPath)
    {
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:GCamera=\"http://ns.google.com/photos/1.0/camera/\" GCamera:MotionPhoto=\"1\" GCamera:MotionPhotoVersion=\"1\" /><rdf:Description rdf:about=\"\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" Item:Length=\"0\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);
        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300Jpeg(string outputPath)
    {
        byte[] dummyGainMap = [0xFF, 0xD8, 0xFF, 0xD9];
        byte[] dummyMp4 = CreateMinimalMp4();
        string xmp = $"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" xmlns:VCamera=\"http://ns.vivo.com/photos/1.0/camera/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" VCamera:VMotionPhotoVersion=\"1\" VCamera:VMotionPhotoFlags=\"0\"><Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"Primary\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"image/jpeg\" Item:Semantic=\"GainMap\" Item:Length=\"{dummyGainMap.Length}\" /></rdf:li><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Mime=\"video/mp4\" Item:Semantic=\"MotionPhoto\" Item:Length=\"{dummyMp4.Length}\" Item:Padding=\"0\" /></rdf:li></rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";
        byte[] jpeg = CreateJpegWithXmp(xmp);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyGainMap);
        fs.Write(dummyMp4);
    }

    public static void CreateVivoX300CorruptedPrimaryJpeg(string outputPath)
    {
        CreateVivoX300Jpeg(outputPath);
        byte[] bytes = File.ReadAllBytes(outputPath);
        int eoi = bytes.AsSpan().IndexOf(new byte[] { 0xFF, 0xD9 });
        if (eoi < 0) throw new InvalidDataException("Synthetic vivo fixture did not contain a primary EOI.");
        bytes[eoi + 1] = 0x00;
        File.WriteAllBytes(outputPath, bytes);
    }

    public static void CreateVivoLegacyDualJpeg(string outputPath)
    {
        byte[] jpeg = CreateJpegWithXmp("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description rdf:about=\"\" /></rdf:RDF></x:xmpmeta>");
        string id = "synthetic-vivo-id";
        byte[] idBytes = Encoding.UTF8.GetBytes(id);
        string jsonStr = "{\"com.android.camera.livephoto\":\"" + id + "\"}";
        byte[] jsonBytes = Encoding.UTF8.GetBytes(jsonStr);

        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("vivo"));
        ms.Write(jsonBytes);
        WriteBe32(ms, (uint)jsonBytes.Length);
        ms.Write(Encoding.ASCII.GetBytes("cameralbum!"));
        uint recordLen = (uint)(19 + idBytes.Length);
        WriteBe32(ms, recordLen);
        ms.Write(idBytes);
        ms.Write([0xFF, 0xFF, 0xFF, 0xFF]);
        ms.Write([0x1B, 0x2A, 0x39, 0x48, 0x57, 0x66, 0x75, 0x84, 0x93, 0xA2, 0xB3]);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(ms.ToArray());
    }

    public static void CreateVivoLegacyDualMp4(string outputPath)
    {
        // Keep the media payload structurally valid; the vendor UUID is an
        // additional top-level box, not a substitute for moov/sample tables.
        using var ms = new MemoryStream();
        ms.Write(CreateMinimalMp4());
        byte[] vivoUuid = [
            0x76, 0x69, 0x76, 0x6F, 0x4D, 0x65, 0x64, 0x69,
            0x61, 0x45, 0x78, 0x74, 0x49, 0x6E, 0x66, 0x6F,
            0x7B, 0x22, 0x63, 0x6F, 0x6D, 0x2E, 0x61, 0x6E, 0x64, 0x72, 0x6F, 0x69, 0x64,
            0x2E, 0x63, 0x61, 0x6D, 0x65, 0x72, 0x61, 0x2E, 0x6C, 0x69, 0x76, 0x65, 0x70,
            0x68, 0x6F, 0x74, 0x6F, 0x22, 0x3A, 0x22, 0x73, 0x79, 0x6E, 0x74, 0x68, 0x65,
            0x74, 0x69, 0x63, 0x2D, 0x76, 0x69, 0x76, 0x6F, 0x2D, 0x69, 0x64, 0x22, 0x7D
        ];
        WriteBox(ms, "uuid", vivoUuid);
        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateSamsungSefJpeg(string outputPath, bool includeNonLiveTag = true)
    {
        byte[] jpeg = CreateJpegWithXmp("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"></x:xmpmeta>");
        using var ms = new MemoryStream();
        ms.Write(jpeg);

        // SEF Payload 1: MotionPhoto_Data (0x0A30)
        byte[] motionVideo = CreateMinimalMp4();
        byte[] mpDataPayload = [0x00, 0x00, 0x30, 0x0A, 0x10, 0x00, 0x00, 0x00,
            (byte)'M', (byte)'o', (byte)'t', (byte)'i', (byte)'o', (byte)'n', (byte)'P', (byte)'h', (byte)'o', (byte)'t', (byte)'o', (byte)'_', (byte)'D', (byte)'a', (byte)'t', (byte)'a',
            .. motionVideo];
        uint mpDataLen = (uint)mpDataPayload.Length;

        // SEF Payload 2: Non-live DualCam (0x0A01)
        byte[] dualCamPayload = [0x00, 0x00, 0x01, 0x0A, 0x0C, 0x00, 0x00, 0x00,
            (byte)'D', (byte)'u', (byte)'a', (byte)'l', (byte)'C', (byte)'a', (byte)'m', (byte)'_', (byte)'D', (byte)'a', (byte)'t', (byte)'a',
            (byte)'N', (byte)'O', (byte)'N', (byte)'_', (byte)'L', (byte)'I', (byte)'V', (byte)'E', (byte)'_', (byte)'M', (byte)'E', (byte)'T', (byte)'A', (byte)'D', (byte)'A', (byte)'T', (byte)'A'];
        uint dualCamLen = (uint)dualCamPayload.Length;

        ms.Write(mpDataPayload);
        if (includeNonLiveTag)
        {
            ms.Write(dualCamPayload);
        }

        // SEFH
        uint entryCount = includeNonLiveTag ? 2u : 1u;
        ms.Write(Encoding.UTF8.GetBytes("SEFH"));
        WriteLe32(ms, 107); // Version
        WriteLe32(ms, entryCount);

        // Entry 1: 0x0A30
        uint mpOffset = includeNonLiveTag ? (mpDataLen + dualCamLen) : mpDataLen;
        WriteLe16(ms, 0);
        WriteLe16(ms, 0x0A30);
        WriteLe32(ms, mpOffset);
        WriteLe32(ms, mpDataLen);

        // Entry 2: 0x0A01
        if (includeNonLiveTag)
        {
            WriteLe16(ms, 0);
            WriteLe16(ms, 0x0A01);
            WriteLe32(ms, dualCamLen);
            WriteLe32(ms, dualCamLen);
        }

        // Total SEF size + SEFT
        uint totalSefSize = (uint)(12 + entryCount * 12);
        WriteLe32(ms, totalSefSize);
        ms.Write(Encoding.UTF8.GetBytes("SEFT"));

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateSamsungHeic(string outputPath)
    {
        using var ms = new MemoryStream();
        // ftyp box
        WriteBox(ms, "ftyp", Encoding.UTF8.GetBytes("heic\0\0\0\0mif1heic"));

        byte[] pitmBox = BuildPitmBox(1);
        using var infeMs = new MemoryStream();
        WriteBe16(infeMs, 1); // item_id
        WriteBe16(infeMs, 0); // item_protection_index
        infeMs.Write(Encoding.ASCII.GetBytes("mime"));
        infeMs.WriteByte(0); // empty item_name
        infeMs.Write(Encoding.ASCII.GetBytes("image/heic\0"));
        byte[] infeBox = BuildFullBox("infe", 2, 0, infeMs.ToArray());

        using var iinfMs = new MemoryStream();
        WriteBe16(iinfMs, 1); // entry_count
        iinfMs.Write(infeBox);
        byte[] iinfBox = BuildFullBox("iinf", 0, 0, iinfMs.ToArray());

        byte[] dummyImage = Encoding.UTF8.GetBytes("DUMMY_IMAGE_ITEM_DATA");
        byte[] ilocDummy = BuildIlocBox(0, (uint)dummyImage.Length);

        int metaBodyLen = pitmBox.Length + iinfBox.Length + ilocDummy.Length;
        int metaBoxLen = 12 + metaBodyLen;
        uint imageOffset = (uint)(ms.Length + metaBoxLen + 8); // 8 bytes for mdat box header

        byte[] ilocReal = BuildIlocBox(imageOffset, (uint)dummyImage.Length);

        using var metaInnerMs = new MemoryStream();
        metaInnerMs.Write(pitmBox);
        metaInnerMs.Write(iinfBox);
        metaInnerMs.Write(ilocReal);
        byte[] metaBytes = BuildFullBox("meta", 0, 0, metaInnerMs.ToArray());
        ms.Write(metaBytes);

        // Keep the still-image item before the private motion-photo boxes.
        WriteBox(ms, "mdat", dummyImage);

        // mpvd box (Samsung Motion Photo box)
        byte[] motionVideo = CreateMinimalMp4();
        long mpvdStart = ms.Position;
        WriteBox(ms, "mpvd", motionVideo);

        // sefd box with a pointer-style MotionPhoto_Data entry and a valid
        // SEFH/SEFT directory. The pointer is the absolute file offset of
        // the MP4 payload immediately after the mpvd header.
        using var sefd = new MemoryStream();
        sefd.WriteByte(0); sefd.WriteByte(0); // prefix
        WriteLe16(sefd, 0x0A30);
        WriteLe32(sefd, 16);
        sefd.Write(Encoding.ASCII.GetBytes("MotionPhoto_Data"));
        sefd.Write(Encoding.ASCII.GetBytes("mpv2"));
        WriteBe32(sefd, checked((uint)(mpvdStart + 8)));
        WriteBe32(sefd, checked((uint)motionVideo.Length));
        sefd.Write(Encoding.ASCII.GetBytes("SEFH"));
        WriteLe32(sefd, 107);
        WriteLe32(sefd, 1);
        WriteLe16(sefd, 0);
        WriteLe16(sefd, 0x0A30);
        WriteLe32(sefd, 36);
        WriteLe32(sefd, 36);
        WriteLe32(sefd, 24);
        sefd.Write(Encoding.ASCII.GetBytes("SEFT"));
        WriteBox(ms, "sefd", sefd.ToArray());

        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    public static void CreateHuaweiJpeg(string outputPath)
    {
        byte[] jpeg = CreateJpegWithXmp("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"></x:xmpmeta>");
        byte[] dummyMp4 = CreateMinimalMp4();
        
        byte[] liveTail = new byte[60];
        // 40 bytes of padding / timestamp
        Encoding.UTF8.GetBytes("0000000000000000000000000000000000000000").CopyTo(liveTail, 0);
        // LIVE_ marker at byte offset 40
        Encoding.UTF8.GetBytes("LIVE_").CopyTo(liveTail, 40);
        // mp4_len + 20 formatted into 15 chars
        string lenStr = (dummyMp4.Length + 20).ToString();
        Encoding.UTF8.GetBytes(lenStr).CopyTo(liveTail, 45);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
        fs.Write(liveTail);
    }

    /// <summary>
    /// Huawei Moving Photo JPEG whose ExifIFD contains three consecutive
    /// non-Apple 0x927C MakerNote entries.  Real Huawei/Honor firmware writes
    /// multiple vendor-private MakerNotes; the Inspector must not treat their
    /// count as an Apple ContentIdentifier conflict.
    /// </summary>
    public static void CreateHuaweiJpegWithMultipleVendorMakerNotes(string outputPath)
    {
        byte[] mnAuto = Encoding.UTF8.GetBytes("Auto\0");
        byte[] mnMarker = Encoding.UTF8.GetBytes("##**N4031\0");
        byte[] mnVendor = Encoding.UTF8.GetBytes("HUAWEI\0\0II*\0\0\0\0");

        using var tiffMs = new MemoryStream();
        tiffMs.Write(Encoding.ASCII.GetBytes("MM\0*"));
        WriteBe32(tiffMs, 8);

        WriteBe16(tiffMs, 1);
        WriteBe16(tiffMs, 0x8769);
        WriteBe16(tiffMs, 4);
        WriteBe32(tiffMs, 1);
        uint exifIfdOffset = 8 + 2 + 12 + 4;
        WriteBe32(tiffMs, exifIfdOffset);
        WriteBe32(tiffMs, 0);

        WriteBe16(tiffMs, 3);
        uint payloadBase = exifIfdOffset + 2 + 3u * 12 + 4;

        WriteBe16(tiffMs, 0x927C); WriteBe16(tiffMs, 7); WriteBe32(tiffMs, (uint)mnAuto.Length); WriteBe32(tiffMs, payloadBase);
        WriteBe16(tiffMs, 0x927C); WriteBe16(tiffMs, 7); WriteBe32(tiffMs, (uint)mnMarker.Length); WriteBe32(tiffMs, payloadBase + (uint)mnAuto.Length);
        WriteBe16(tiffMs, 0x927C); WriteBe16(tiffMs, 7); WriteBe32(tiffMs, (uint)mnVendor.Length); WriteBe32(tiffMs, payloadBase + (uint)mnAuto.Length + (uint)mnMarker.Length);
        WriteBe32(tiffMs, 0);

        tiffMs.Write(mnAuto);
        tiffMs.Write(mnMarker);
        tiffMs.Write(mnVendor);

        byte[] exifPayload = tiffMs.ToArray();
        byte[] app1 = new byte[exifPayload.Length + 6];
        Encoding.UTF8.GetBytes("Exif\0\0").CopyTo(app1, 0);
        Buffer.BlockCopy(exifPayload, 0, app1, 6, exifPayload.Length);

        byte[] jpeg = CreateJpegWithApp1(app1);
        byte[] dummyMp4 = CreateMinimalMp4();

        byte[] liveTail = new byte[60];
        Encoding.UTF8.GetBytes("0000000000000000000000000000000000000000").CopyTo(liveTail, 0);
        Encoding.UTF8.GetBytes("LIVE_").CopyTo(liveTail, 40);
        string lenStr = (dummyMp4.Length + 20).ToString();
        Encoding.UTF8.GetBytes(lenStr).CopyTo(liveTail, 45);

        using var fs = File.Create(outputPath);
        fs.Write(jpeg);
        fs.Write(dummyMp4);
        fs.Write(liveTail);
    }

    public static void CreateAppleJpeg(string outputPath)
    {
        // MakerNote with tag 0x0011 (Live Photo ContentIdentifier) + non-live tag 0x0001
        using var mnMs = new MemoryStream();
        mnMs.Write(Encoding.UTF8.GetBytes("Apple iOS\0\0\x01MM")); // Signature + BE
        WriteBe16(mnMs, 2); // 2 entries

        // Entry 1: tag 0x0011 (Live Photo)
        WriteBe16(mnMs, 0x0011);
        WriteBe16(mnMs, 2); // ASCII
        WriteBe32(mnMs, 36); // length
        WriteBe32(mnMs, 40); // offset

        // Entry 2: tag 0x0001 (Non-live MakerNote tag e.g. Exposure)
        WriteBe16(mnMs, 0x0001);
        WriteBe16(mnMs, 4); // LONG
        WriteBe32(mnMs, 1);
        WriteBe32(mnMs, 100); // inline value

        // Payload for 0x0011
        mnMs.Write(Encoding.UTF8.GetBytes("12345678-ABCD-1234-ABCD-1234567890AB\0"));

        byte[] makerNote = mnMs.ToArray();
        using var tiffMs = new MemoryStream();
        tiffMs.Write(Encoding.ASCII.GetBytes("MM\0*"));
        WriteBe32(tiffMs, 8); // IFD0 offset
        WriteBe16(tiffMs, 1); // IFD0 entry count
        WriteBe16(tiffMs, 0x8769); // ExifIFD pointer
        WriteBe16(tiffMs, 4); // LONG
        WriteBe32(tiffMs, 1);
        WriteBe32(tiffMs, 26); // ExifIFD starts after IFD0
        WriteBe32(tiffMs, 0); // next IFD
        WriteBe16(tiffMs, 1); // ExifIFD entry count
        WriteBe16(tiffMs, 0x927C); // MakerNote
        WriteBe16(tiffMs, 7); // UNDEFINED
        WriteBe32(tiffMs, (uint)makerNote.Length);
        WriteBe32(tiffMs, 44); // MakerNote payload offset
        WriteBe32(tiffMs, 0); // next IFD
        tiffMs.Write(makerNote);

        byte[] exifPayload = tiffMs.ToArray();
        byte[] app1 = new byte[exifPayload.Length + 6];
        Encoding.UTF8.GetBytes("Exif\0\0").CopyTo(app1, 0);
        Buffer.BlockCopy(exifPayload, 0, app1, 6, exifPayload.Length);

        byte[] jpeg = CreateJpegWithApp1(app1);
        File.WriteAllBytes(outputPath, jpeg);
    }

    public static void CreateAppleJpegWithShadowMakerNote(string outputPath)
    {
        CreateAppleJpeg(outputPath);
        byte[] original = File.ReadAllBytes(outputPath);
        AppleJpegMakerNoteLayout layout = ReadAppleJpegMakerNoteLayout(original);
        int insertAt = checked(layout.MakerNoteEntryOffset + 12);
        if (insertAt > layout.MakerNotePayloadOffset)
            throw new InvalidDataException("Synthetic Apple ExifIFD entry overlaps its MakerNote payload.");

        byte[] shadowed = new byte[checked(original.Length + 12)];
        Buffer.BlockCopy(original, 0, shadowed, 0, insertAt);
        Buffer.BlockCopy(original, insertAt, shadowed, insertAt + 12, original.Length - insertAt);

        // Duplicate the actual 12-byte 0x927C entry, then point both owners
        // at the MakerNote payload shifted by the inserted directory entry.
        Buffer.BlockCopy(original, layout.MakerNoteEntryOffset, shadowed, insertAt, 12);
        BinaryPrimitives.WriteUInt16BigEndian(shadowed.AsSpan(layout.ExifEntryCountOffset, 2), 2);
        uint shiftedMakerNoteOffset = checked(layout.MakerNoteValueOffset + 12);
        BinaryPrimitives.WriteUInt32BigEndian(shadowed.AsSpan(layout.MakerNoteEntryOffset + 8, 4), shiftedMakerNoteOffset);
        BinaryPrimitives.WriteUInt32BigEndian(shadowed.AsSpan(insertAt + 8, 4), shiftedMakerNoteOffset);
        BinaryPrimitives.WriteUInt16BigEndian(
            shadowed.AsSpan(layout.App1SegmentLengthOffset, 2),
            checked((ushort)(layout.App1SegmentLength + 12)));
        File.WriteAllBytes(outputPath, shadowed);
    }

    private static AppleJpegMakerNoteLayout ReadAppleJpegMakerNoteLayout(byte[] jpeg)
    {
        int app1MarkerOffset = FindExifApp1Marker(jpeg);
        int app1SegmentLengthOffset = checked(app1MarkerOffset + 2);
        ushort app1SegmentLength = ReadFixtureBe16(jpeg, app1SegmentLengthOffset, jpeg.Length);
        int app1SegmentEnd = checked(app1SegmentLengthOffset + app1SegmentLength);
        if (app1SegmentLength < 2 || app1SegmentEnd > jpeg.Length)
            throw new InvalidDataException("Synthetic Apple APP1 segment length is invalid.");

        // APP1 marker + two-byte segment length + six-byte Exif identifier.
        int tiffStartOffset = checked(app1MarkerOffset + 10);
        EnsureFixtureRange(tiffStartOffset, 8, app1SegmentEnd, "TIFF header");
        if (jpeg[tiffStartOffset] != (byte)'M' ||
            jpeg[tiffStartOffset + 1] != (byte)'M' ||
            ReadFixtureBe16(jpeg, tiffStartOffset + 2, app1SegmentEnd) != 42)
            throw new InvalidDataException("Synthetic Apple TIFF header is not big-endian TIFF.");

        uint ifd0RelativeOffset = ReadFixtureBe32(jpeg, tiffStartOffset + 4, app1SegmentEnd);
        int ifd0EntryCountOffset = AddFixtureRelativeOffset(tiffStartOffset, ifd0RelativeOffset, app1SegmentEnd, "IFD0");
        ushort ifd0EntryCount = ReadFixtureBe16(jpeg, ifd0EntryCountOffset, app1SegmentEnd);
        if (ifd0EntryCount != 1)
            throw new InvalidDataException("Synthetic Apple IFD0 must contain exactly one ExifIFD pointer.");

        int ifd0EntryOffset = checked(ifd0EntryCountOffset + 2);
        EnsureFixtureRange(ifd0EntryOffset, 16, app1SegmentEnd, "IFD0 entry and next-IFD pointer");
        if (ReadFixtureBe16(jpeg, ifd0EntryOffset, app1SegmentEnd) != 0x8769 ||
            ReadFixtureBe16(jpeg, ifd0EntryOffset + 2, app1SegmentEnd) != 4 ||
            ReadFixtureBe32(jpeg, ifd0EntryOffset + 4, app1SegmentEnd) != 1)
            throw new InvalidDataException("Synthetic Apple IFD0 does not contain the expected ExifIFD pointer.");

        uint exifIfdRelativeOffset = ReadFixtureBe32(jpeg, ifd0EntryOffset + 8, app1SegmentEnd);
        int exifEntryCountOffset = AddFixtureRelativeOffset(tiffStartOffset, exifIfdRelativeOffset, app1SegmentEnd, "ExifIFD");
        ushort exifEntryCount = ReadFixtureBe16(jpeg, exifEntryCountOffset, app1SegmentEnd);
        if (exifEntryCount != 1)
            throw new InvalidDataException("Synthetic Apple ExifIFD must contain exactly one original MakerNote entry.");

        int makerNoteEntryOffset = checked(exifEntryCountOffset + 2);
        EnsureFixtureRange(makerNoteEntryOffset, 16, app1SegmentEnd, "MakerNote entry and next-IFD pointer");
        if (ReadFixtureBe16(jpeg, makerNoteEntryOffset, app1SegmentEnd) != 0x927C ||
            ReadFixtureBe16(jpeg, makerNoteEntryOffset + 2, app1SegmentEnd) != 7)
            throw new InvalidDataException("Synthetic Apple ExifIFD does not contain the expected 0x927C UNDEFINED entry.");

        uint makerNoteByteCount = ReadFixtureBe32(jpeg, makerNoteEntryOffset + 4, app1SegmentEnd);
        uint makerNoteValueOffset = ReadFixtureBe32(jpeg, makerNoteEntryOffset + 8, app1SegmentEnd);
        int makerNotePayloadOffset = AddFixtureRelativeOffset(tiffStartOffset, makerNoteValueOffset, app1SegmentEnd, "MakerNote payload");
        if (makerNoteByteCount < 14 || makerNoteByteCount > int.MaxValue)
            throw new InvalidDataException("Synthetic Apple MakerNote payload length is invalid.");
        EnsureFixtureRange(makerNotePayloadOffset, checked((int)makerNoteByteCount), app1SegmentEnd, "MakerNote payload");
        if (!jpeg.AsSpan(makerNotePayloadOffset, 14).SequenceEqual(Encoding.ASCII.GetBytes("Apple iOS\0\0\x01MM")))
            throw new InvalidDataException("Synthetic Apple MakerNote signature is missing.");

        return new AppleJpegMakerNoteLayout(
            app1SegmentLengthOffset,
            app1SegmentLength,
            exifEntryCountOffset,
            makerNoteEntryOffset,
            makerNoteValueOffset,
            makerNotePayloadOffset);
    }

    private static int FindExifApp1Marker(byte[] jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            throw new InvalidDataException("Synthetic Apple JPEG has no SOI marker.");

        int cursor = 2;
        while (cursor < jpeg.Length)
        {
            int markerStart = cursor;
            if (jpeg[cursor] != 0xFF)
                throw new InvalidDataException("Synthetic Apple JPEG marker sequence is malformed.");

            while (cursor < jpeg.Length && jpeg[cursor] == 0xFF)
                cursor++;
            if (cursor >= jpeg.Length)
                break;

            byte marker = jpeg[cursor++];
            if (marker is 0xDA or 0xD9)
                break;
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
                continue;

            ushort segmentLength = ReadFixtureBe16(jpeg, cursor, jpeg.Length);
            if (segmentLength < 2)
                throw new InvalidDataException("Synthetic Apple JPEG segment length is invalid.");
            int segmentEnd = checked(cursor + segmentLength);
            if (segmentEnd > jpeg.Length)
                throw new InvalidDataException("Synthetic Apple JPEG segment extends past the file.");

            int payloadOffset = checked(cursor + 2);
            if (marker == 0xE1 &&
                segmentLength >= 8 &&
                jpeg.AsSpan(payloadOffset, 6).SequenceEqual(Encoding.ASCII.GetBytes("Exif\0\0")))
                return markerStart;

            cursor = segmentEnd;
        }

        throw new InvalidDataException("Synthetic Apple JPEG has no Exif APP1 segment.");
    }

    private static ushort ReadFixtureBe16(byte[] bytes, int offset, int limit)
    {
        EnsureFixtureRange(offset, 2, limit, "16-bit value");
        return BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
    }

    private static uint ReadFixtureBe32(byte[] bytes, int offset, int limit)
    {
        EnsureFixtureRange(offset, 4, limit, "32-bit value");
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
    }

    private static int AddFixtureRelativeOffset(int baseOffset, uint relativeOffset, int limit, string field)
    {
        if (relativeOffset > int.MaxValue)
            throw new InvalidDataException($"Synthetic Apple {field} offset is not representable.");
        long absoluteOffset = (long)baseOffset + relativeOffset;
        if (absoluteOffset < 0 || absoluteOffset > limit)
            throw new InvalidDataException($"Synthetic Apple {field} offset is outside APP1.");
        return (int)absoluteOffset;
    }

    private static void EnsureFixtureRange(int offset, int length, int limit, string field)
    {
        if (offset < 0 || length < 0 || limit < 0 || limit > int.MaxValue ||
            offset > limit - length)
            throw new InvalidDataException($"Synthetic Apple {field} is outside APP1.");
    }

    private sealed record AppleJpegMakerNoteLayout(
        int App1SegmentLengthOffset,
        ushort App1SegmentLength,
        int ExifEntryCountOffset,
        int MakerNoteEntryOffset,
        uint MakerNoteValueOffset,
        int MakerNotePayloadOffset);

    public static void CreateAppleMov(string outputPath)
    {
        using var ms = new MemoryStream();
        // ftyp box
        WriteBox(ms, "ftyp", Encoding.UTF8.GetBytes("qt  \0\0\0\0qt  "));

        // moov box with meta, keys, and ilst
        using (var moovMs = new MemoryStream())
        {
            byte[] mvhdPayload = new byte[100];
            mvhdPayload[14] = 0x03; mvhdPayload[15] = 0xE8; // timescale = 1000
            mvhdPayload[18] = 0x03; mvhdPayload[19] = 0xE8; // duration = 1000
            mvhdPayload[21] = 1; // rate = 1.0
            mvhdPayload[24] = 1; // volume = 1.0
            mvhdPayload[37] = 1; // matrix
            mvhdPayload[53] = 1; // matrix
            mvhdPayload[68] = 0x40; // matrix
            mvhdPayload[99] = 3; // next track id = 3
            WriteBox(moovMs, "mvhd", mvhdPayload);

            using (var metaMs = new MemoryStream())
            {
                // hdlr box
                WriteBox(metaMs, "hdlr", Encoding.UTF8.GetBytes("\0\0\0\0\0\0\0\0mdirappl\0\0\0\0\0\0\0\0\0"));
                
                // keys box
                byte[] keysPayload;
                using (var keysMs = new MemoryStream())
                {
                    WriteBe32(keysMs, 0); // version/flags
                    WriteBe32(keysMs, 1); // 1 key
                    byte[] keyVal = Encoding.UTF8.GetBytes("com.apple.quicktime.content.identifier");
                    WriteBe32(keysMs, (uint)(keyVal.Length + 8));
                    keysMs.Write(Encoding.UTF8.GetBytes("mdta"));
                    keysMs.Write(keyVal);
                    keysPayload = keysMs.ToArray();
                }
                WriteBox(metaMs, "keys", keysPayload);

                // ilst box with 1-based index 1
                byte[] ilstPayload;
                using (var ilstMs = new MemoryStream())
                {
                    using (var item1Ms = new MemoryStream())
                    {
                        using (var dataMs = new MemoryStream())
                        {
                            WriteBe32(dataMs, 1); // type 1 = UTF8
                            WriteBe32(dataMs, 0); // locale
                            dataMs.Write(Encoding.UTF8.GetBytes("12345678-ABCD-1234-ABCD-1234567890AB"));
                            WriteBox(item1Ms, "data", dataMs.ToArray());
                        }
                        WriteBe32(ilstMs, (uint)(item1Ms.Length + 8));
                        WriteBe32(ilstMs, 1); // 1-based index 1
                        item1Ms.Position = 0;
                        item1Ms.CopyTo(ilstMs);
                    }
                    ilstPayload = ilstMs.ToArray();
                }
                WriteBox(metaMs, "ilst", ilstPayload);

                WriteBox(moovMs, "meta", metaMs.ToArray());
            }

            byte[] BoxBytes(string type, byte[] payload)
            {
                using var box = new MemoryStream();
                WriteBox(box, type, payload);
                return box.ToArray();
            }
            byte[] BoxBytesWithCode(uint typeCode, byte[] payload)
            {
                using var box = new MemoryStream();
                WriteBe32(box, (uint)(payload.Length + 8));
                WriteBe32(box, typeCode);
                box.Write(payload);
                return box.ToArray();
            }

            // Keyed metadata atom sample (size: 12, type: 1, payload: 4-byte int 1)
            byte[] metaSample = [0, 0, 0, 12, 0, 0, 0, 1, 0, 0, 0, 1];
            byte[] videoSample = [0, 0, 0, 0];

            byte[] BuildMetadataTrak(uint chunkOffset, uint sampleLength)
            {
                using var mebxEntry = new MemoryStream();
                mebxEntry.Write([0, 0, 0, 0, 0, 0, 0, 1]); // 6 reserved zero bytes + data reference index 1
                using var keyItem = new MemoryStream();
                using var keydBox = new MemoryStream();
                keydBox.Write(Encoding.UTF8.GetBytes("mdta"));
                keydBox.Write(Encoding.UTF8.GetBytes("com.apple.quicktime.live-photo-info"));
                WriteBox(keyItem, "keyd", keydBox.ToArray());
                byte[] keysBox = BoxBytes("keys", BoxBytesWithCode(1, keyItem.ToArray()));
                mebxEntry.Write(keysBox);

                using var stsd = new MemoryStream();
                WriteBe32(stsd, 0); WriteBe32(stsd, 1);
                WriteBox(stsd, "mebx", mebxEntry.ToArray());

                using var stsz = new MemoryStream();
                WriteBe32(stsz, 0); WriteBe32(stsz, sampleLength); WriteBe32(stsz, 1);

                using var stts = new MemoryStream();
                WriteBe32(stts, 0); WriteBe32(stts, 1); WriteBe32(stts, 1); WriteBe32(stts, 1);

                using var stsc = new MemoryStream();
                WriteBe32(stsc, 0); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1);

                using var stco = new MemoryStream();
                WriteBe32(stco, 0); WriteBe32(stco, 1); WriteBe32(stco, chunkOffset);

                using var stbl = new MemoryStream();
                WriteBox(stbl, "stsd", stsd.ToArray());
                WriteBox(stbl, "stsz", stsz.ToArray());
                WriteBox(stbl, "stts", stts.ToArray());
                WriteBox(stbl, "stsc", stsc.ToArray());
                WriteBox(stbl, "stco", stco.ToArray());

                byte[] nmhd = BoxBytes("nmhd", [0, 0, 0, 0]);
                using var dref = new MemoryStream();
                WriteBe32(dref, 0); WriteBe32(dref, 1);
                WriteBox(dref, "url ", [0, 0, 0, 1]);
                byte[] dinf = BoxBytes("dinf", BoxBytes("dref", dref.ToArray()));
                byte[] minf = BoxBytes("minf", [.. nmhd, .. dinf, .. BoxBytes("stbl", stbl.ToArray())]);

                byte[] mdhd = BoxBytes("mdhd", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x03, 0xe8, 0, 0, 0, 1, 0, 0, 0, 0]);
                byte[] hdlr = BoxBytes("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, (byte)'m', (byte)'e', (byte)'t', (byte)'a', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                byte[] mdia = BoxBytes("mdia", [.. mdhd, .. hdlr, .. minf]);

                byte[] tkhdBody = new byte[84];
                tkhdBody[15] = 2; // track_id = 2
                byte[] tkhd = BoxBytes("tkhd", tkhdBody);

                return BoxBytes("trak", [.. tkhd, .. mdia]);
            }

            byte[] BuildVideoTrak(uint chunkOffset)
            {
                using var stbl = new MemoryStream();
                using var stsd = new MemoryStream();
                WriteBe32(stsd, 0); WriteBe32(stsd, 1); WriteBox(stsd, "avc1", []);
                WriteBox(stbl, "stsd", stsd.ToArray());
                using var stts = new MemoryStream();
                WriteBe32(stts, 0); WriteBe32(stts, 1); WriteBe32(stts, 1); WriteBe32(stts, 1);
                WriteBox(stbl, "stts", stts.ToArray());
                using var stsc = new MemoryStream();
                WriteBe32(stsc, 0); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1); WriteBe32(stsc, 1);
                WriteBox(stbl, "stsc", stsc.ToArray());
                using var stsz = new MemoryStream();
                WriteBe32(stsz, 0); WriteBe32(stsz, 4); WriteBe32(stsz, 1);
                WriteBox(stbl, "stsz", stsz.ToArray());
                using var stco = new MemoryStream();
                WriteBe32(stco, 0); WriteBe32(stco, 1); WriteBe32(stco, chunkOffset);
                WriteBox(stbl, "stco", stco.ToArray());

                byte[] stblBox = BoxBytes("stbl", stbl.ToArray());
                byte[] minf = BoxBytes("minf", stblBox);
                byte[] hdlr = BoxBytes("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, (byte)'v', (byte)'i', (byte)'d', (byte)'e', 0, 0, 0, 0, 0, 0, 0, 0]);
                byte[] tkhdBody = new byte[84];
                tkhdBody[15] = 1; // track_id = 1
                byte[] tkhd = BoxBytes("tkhd", tkhdBody);
                return BoxBytes("trak", [.. tkhd, .. BoxBytes("mdia", [.. hdlr, .. minf])]);
            }

            byte[] dummyVideoTrak = BuildVideoTrak(0);
            byte[] dummyMetaTrak = BuildMetadataTrak(0, (uint)metaSample.Length);
            uint moovSize = checked((uint)(8 + moovMs.Length + dummyVideoTrak.Length + dummyMetaTrak.Length));
            uint mdatPayloadOffset = checked(20 + moovSize + 8);
            uint videoChunkOffset = mdatPayloadOffset;
            uint metaChunkOffset = mdatPayloadOffset + (uint)videoSample.Length;

            byte[] videoTrak = BuildVideoTrak(videoChunkOffset);
            byte[] metaTrak = BuildMetadataTrak(metaChunkOffset, (uint)metaSample.Length);
            moovMs.Write(videoTrak);
            moovMs.Write(metaTrak);

            WriteBox(ms, "moov", moovMs.ToArray());
        }

        // mdat box
        WriteBox(ms, "mdat", [0, 0, 0, 0, .. new byte[] { 0, 0, 0, 12, 0, 0, 0, 1, 0, 0, 0, 1 }, .. Encoding.UTF8.GetBytes("DUMMY_APPLE_VIDEO_TRACK")]);
        File.WriteAllBytes(outputPath, ms.ToArray());
    }

    private static void WriteBox(Stream s, string type, byte[] payload)
    {
        uint size = (uint)(payload.Length + 8);
        WriteBe32(s, size);
        s.Write(Encoding.UTF8.GetBytes(type));
        s.Write(payload);
    }

    private static void WriteBe16(Stream s, ushort val)
    {
        s.WriteByte((byte)(val >> 8));
        s.WriteByte((byte)(val & 0xFF));
    }

    private static void WriteBe32(Stream s, uint val)
    {
        s.WriteByte((byte)(val >> 24));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)(val & 0xFF));
    }

    private static void WriteLe16(Stream s, ushort val)
    {
        s.WriteByte((byte)(val & 0xFF));
        s.WriteByte((byte)(val >> 8));
    }

    private static void WriteLe32(Stream s, uint val)
    {
        s.WriteByte((byte)(val & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)(val >> 24));
    }

    private static void WriteFullBox(Stream s, string type, byte version, uint flags, byte[] payload)
    {
        uint size = (uint)(payload.Length + 12);
        WriteBe32(s, size);
        s.Write(Encoding.UTF8.GetBytes(type));
        s.WriteByte(version);
        s.WriteByte((byte)((flags >> 16) & 0xFF));
        s.WriteByte((byte)((flags >> 8) & 0xFF));
        s.WriteByte((byte)(flags & 0xFF));
        s.Write(payload);
    }

    private static byte[] BuildFullBox(string type, byte version, uint flags, byte[] payload)
    {
        using var ms = new MemoryStream();
        WriteFullBox(ms, type, version, flags, payload);
        return ms.ToArray();
    }

    private static byte[] BuildIlocBox(uint offset, uint length)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(0x44); // offset_size = 4, length_size = 4
        ms.WriteByte(0x00); // base_offset_size = 0, index_size = 0
        WriteBe16(ms, 1);   // item_count = 1
        WriteBe16(ms, 1);   // item_id = 1
        WriteBe16(ms, 0);   // data_reference_index = 0
        WriteBe16(ms, 1);   // extent_count = 1
        WriteBe32(ms, offset);
        WriteBe32(ms, length);
        return BuildFullBox("iloc", 0, 0, ms.ToArray());
    }

    private static byte[] BuildPitmBox(ushort primaryItemId)
    {
        using var ms = new MemoryStream();
        WriteBe16(ms, primaryItemId);
        return BuildFullBox("pitm", 0, 0, ms.ToArray());
    }
}
