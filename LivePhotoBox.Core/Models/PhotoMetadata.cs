using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace LivePhotoBox.Models;

internal enum PhotoField
{
    Coordinates, Altitude, CameraMake, CameraModel, LensMake, LensModel,
    FocalLength, EquivalentFocalLength, Aperture, ExposureTime, Iso,
    ExposureBias, WhiteBalance, Metering, Flash, Title, Author, Description, Comment, Keywords
}

internal static class PhotoMetadata
{
    private readonly record struct FieldTag(ushort Directory, ushort Tag, ushort Type);
    private static readonly IReadOnlyDictionary<PhotoField, FieldTag> Fields = new Dictionary<PhotoField, FieldTag>
    {
        [PhotoField.CameraMake] = new(0, 0x010f, 2),
        [PhotoField.CameraModel] = new(0, 0x0110, 2),
        [PhotoField.LensMake] = new(1, 0xa433, 2),
        [PhotoField.LensModel] = new(1, 0xa434, 2),
        [PhotoField.FocalLength] = new(1, 0x920a, 5),
        [PhotoField.EquivalentFocalLength] = new(1, 0xa405, 3),
        [PhotoField.Aperture] = new(1, 0x829d, 5),
        [PhotoField.ExposureTime] = new(1, 0x829a, 5),
        [PhotoField.Iso] = new(1, 0x8827, 3),
        [PhotoField.ExposureBias] = new(1, 0x9204, 10),
        [PhotoField.WhiteBalance] = new(1, 0xa403, 3),
        [PhotoField.Metering] = new(1, 0x9207, 3),
        [PhotoField.Flash] = new(1, 0x9209, 3),
        [PhotoField.Title] = new(0, 0x9c9b, 1),
        [PhotoField.Author] = new(0, 0x013b, 2),
        [PhotoField.Description] = new(0, 0x010e, 2),
        // OPlus and Vivo own Exif UserComment for pairing. XPComment is a separate text tag.
        [PhotoField.Comment] = new(0, 0x9c9c, 1),
        [PhotoField.Keywords] = new(0, 0x9c9e, 1)
    };
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static readonly PhotoField[] GpsFields = [PhotoField.Coordinates, PhotoField.Altitude];
    internal static readonly PhotoField[] CameraFields =
        [PhotoField.CameraMake, PhotoField.CameraModel, PhotoField.LensMake, PhotoField.LensModel];

    internal sealed record Snapshot(IReadOnlyDictionary<PhotoField, string> Fields,
        DateTime? CaptureTime, string? TimeOffset, int? Orientation);

    internal static SortedDictionary<PhotoField, string?> ReadChanges(string patch) =>
        string.IsNullOrEmpty(patch) ? new() :
        JsonSerializer.Deserialize<SortedDictionary<PhotoField, string?>>(patch) ?? new();

    internal static string WithChange(string patch, PhotoField field, string? value, string? original)
    {
        var changes = ReadChanges(patch);
        if (value == original) changes.Remove(field);
        else changes[field] = value;
        return changes.Count == 0 ? string.Empty : JsonSerializer.Serialize(changes);
    }

    internal static string WithPrivacyStrip(string patch, Snapshot? original, bool stripGps, bool stripCamera)
    {
        var changes = ReadChanges(patch);
        if (stripGps)
        {
            foreach (var field in GpsFields)
                changes[field] = null;
        }
        else
        {
            foreach (var field in GpsFields)
            {
                if (changes.TryGetValue(field, out var cur) && cur is null)
                    changes.Remove(field);
            }
        }

        if (stripCamera)
        {
            foreach (var field in CameraFields)
                changes[field] = null;
        }
        else
        {
            foreach (var field in CameraFields)
            {
                if (changes.TryGetValue(field, out var cur) && cur is null)
                    changes.Remove(field);
            }
        }

        _ = original;
        return changes.Count == 0 ? string.Empty : JsonSerializer.Serialize(changes);
    }

    internal static (bool StripGps, bool StripCamera) HasPrivacyStripped(string patch, Snapshot? original = null)
    {
        var changes = ReadChanges(patch);
        bool gpsStripped =
            changes.TryGetValue(PhotoField.Coordinates, out var coord) && coord is null &&
            (!changes.TryGetValue(PhotoField.Altitude, out var alt) || alt is null);

        bool noCameraFieldSetToValue = CameraFields.All(f => !changes.TryGetValue(f, out var val) || val is null);
        bool cameraStripped;
        if (original is not null && CameraFields.Any(f => original.Fields.ContainsKey(f)))
        {
            cameraStripped = noCameraFieldSetToValue &&
                             CameraFields.All(f =>
                                 !original.Fields.ContainsKey(f) ||
                                 (changes.TryGetValue(f, out var val) && val is null));
        }
        else
        {
            cameraStripped = CameraFields.All(f => changes.TryGetValue(f, out var val) && val is null);
        }

        return (gpsStripped, cameraStripped);
    }

    internal static bool IsGpsStripped(EditDraftState draft, Snapshot? original = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return draft.StripGpsLocation || HasPrivacyStripped(draft.PhotoMetadataChanges, original).StripGps;
    }

    internal static bool IsCameraStripped(EditDraftState draft, Snapshot? original = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return draft.StripCameraModel || HasPrivacyStripped(draft.PhotoMetadataChanges, original).StripCamera;
    }

    internal static bool TryCoordinates(string? text, out decimal lat, out decimal lon)
    {
        lat = lon = 0;
        string[] pair = (text ?? "").Split(',');
        return pair.Length == 2 && TryNumber(pair[0], out lat) && Math.Abs(lat) <= 90 &&
            TryNumber(pair[1], out lon) && Math.Abs(lon) <= 180;
    }

    private static bool TryNumber(string value, out decimal number) =>
        decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint |
            NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, Invariant, out number);

    internal static bool TryNormalize(PhotoField field, string input, out string? normalized)
    {
        string text = input.Trim();
        normalized = null;
        if (text.Length == 0) return true;
        if (text.Contains('\0') || Encoding.UTF8.GetByteCount(text) > 1500) return false;
        if (field == PhotoField.Coordinates)
        {
            if (!TryCoordinates(text, out var lat, out var lon)) return false;
            normalized = CoordinatePair(lat, lon);
            return true;
        }
        if (field == PhotoField.Altitude)
        {
            if (!TryNumber(text, out var altitude) || Math.Abs(altitude) > 100000) return false;
            normalized = Math.Round(altitude, 3).ToString(Invariant);
            return true;
        }
        var spec = Fields[field];
        if (spec.Type == 3)
        {
            if (!ushort.TryParse(text, NumberStyles.None, Invariant, out var number)) return false;
            if (field switch
                {
                    PhotoField.WhiteBalance => number > 1,
                    PhotoField.Metering => number > 6 && number != 255,
                    PhotoField.Flash => number > 127,
                    _ => number == 0
                }) return false;
            normalized = number.ToString(Invariant);
            return true;
        }
        if (spec.Type is 5 or 10)
        {
            if (!TryRational(text, spec.Type == 10, out long numerator, out uint denominator)) return false;
            normalized = FormatRational(numerator, denominator, field == PhotoField.ExposureTime);
            return true;
        }
        normalized = text;
        return true;
    }

    private static string CoordinatePair(decimal lat, decimal lon) =>
        FormattableString.Invariant($"{lat:0.########},{lon:0.########}");

    private static bool TryRational(string text, bool signed, out long numerator, out uint denominator)
    {
        numerator = 0;
        denominator = 1;
        string[] parts = text.Split('/');
        if (parts.Length == 2)
        {
            if (!long.TryParse(parts[0], NumberStyles.Integer, Invariant, out numerator) ||
                !uint.TryParse(parts[1], NumberStyles.None, Invariant, out denominator) || denominator == 0)
                return false;
        }
        else
        {
            if (parts.Length != 1 || !TryNumber(text, out var amount) || Math.Abs(amount) > 4000000)
                return false;
            denominator = 1000000;
            numerator = (long)Math.Round(amount * denominator);
        }
        if (numerator == long.MinValue || (!signed && numerator <= 0)) return false;
        long a = Math.Abs(numerator), b = denominator;
        while (b != 0) (a, b) = (b, a % b);
        if (a > 1)
        {
            numerator /= a;
            denominator /= (uint)a;
        }
        return signed ? numerator >= int.MinValue && numerator <= int.MaxValue && denominator <= int.MaxValue
                      : numerator <= uint.MaxValue;
    }

    private static string FormatRational(long numerator, uint denominator, bool fraction)
    {
        decimal number = (decimal)numerator / denominator;
        if ((fraction && denominator != 1 && numerator < denominator) ||
            (numerator != 0 && Math.Round(number, 6) == 0))
            return FormattableString.Invariant($"{numerator}/{denominator}");
        return number.ToString("0.######", Invariant);
    }

    internal static Snapshot Decode(ReadOnlySpan<byte> wire)
    {
        var tags = new Dictionary<(int, int), (ushort Type, byte[] Bytes)>();
        while (wire.Length >= 12)
        {
            ushort directory = BinaryPrimitives.ReadUInt16LittleEndian(wire);
            ushort tag = BinaryPrimitives.ReadUInt16LittleEndian(wire[2..]);
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(wire[4..]);
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(wire[8..]);
            long length = count * (long)(type switch { 3 => 2, 4 or 9 => 4, 5 or 10 => 8, _ => 1 });
            if (length > wire.Length - 12) throw new InvalidDataException("Invalid photo metadata record.");
            tags.TryAdd((directory, tag), (type, wire.Slice(12, (int)length).ToArray()));
            wire = wire[(12 + (int)length)..];
        }
        (ushort Type, byte[] Bytes) Read(int d, int t) =>
            tags.TryGetValue((d, t), out var tag) ? tag : (0, []);
        var values = new Dictionary<PhotoField, string>();
        foreach (var (field, spec) in Fields)
        {
            var (type, bytes) = Read(spec.Directory, spec.Tag);
            string? value = spec.Type switch
            {
                1 when type == 1 => Encoding.Unicode.GetString(bytes).TrimEnd('\0'),
                2 => ReadText(type, bytes),
                3 when type == 3 && bytes.Length >= 2 => BinaryPrimitives.ReadUInt16LittleEndian(bytes).ToString(Invariant),
                3 when type == 4 && bytes.Length >= 4 => BinaryPrimitives.ReadUInt32LittleEndian(bytes).ToString(Invariant),
                5 or 10 when Rational(bytes, type == 10) is { } pair =>
                    FormatRational(pair.N, pair.D, field == PhotoField.ExposureTime),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(value)) values[field] = value;
        }
        if (ReadText(Read(1, 0xa436).Type, Read(1, 0xa436).Bytes) is { Length: > 0 } title)
            values[PhotoField.Title] = title;
        else if (!values.ContainsKey(PhotoField.Title) && ReadText(Read(0, 0x010d).Type, Read(0, 0x010d).Bytes) is { Length: > 0 } documentName)
            values[PhotoField.Title] = documentName;
        if (!values.ContainsKey(PhotoField.Author) && ReadText(Read(1, 0xa437).Type, Read(1, 0xa437).Bytes) is { Length: > 0 } photographer)
            values[PhotoField.Author] = photographer;

        decimal? ReadCoordinate(int reference, int components, char positive, char negative)
        {
            byte[] direction = Read(2, reference).Bytes;
            var (type, bytes) = Read(2, components);
            if (direction.Length == 0 || (direction[0] != positive && direction[0] != negative) || type != 5 || bytes.Length != 24)
                return null;
            decimal angle = 0;
            for (int i = 0; i < 3; i++)
            {
                var pair = Rational(bytes.AsSpan(i * 8));
                if (pair is null) return null;
                angle += (decimal)pair.Value.N / pair.Value.D / (i == 0 ? 1 : i == 1 ? 60 : 3600);
            }
            return direction[0] == negative ? -angle : angle;
        }
        if (ReadCoordinate(1, 2, 'N', 'S') is { } lat && ReadCoordinate(3, 4, 'E', 'W') is { } lon &&
            Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180)
            values[PhotoField.Coordinates] = CoordinatePair(lat, lon);
        var (heightType, heightBytes) = Read(2, 6);
        if (heightType == 5 && Rational(heightBytes) is { } height)
        {
            byte sign = Read(2, 5).Bytes.FirstOrDefault();
            values[PhotoField.Altitude] = Math.Round((decimal)height.N / height.D * (sign == 1 ? -1 : 1), 3).ToString(Invariant);
        }
        var (dateType, dateBytes) = Read(1, 0x9003);
        var (offsetType, offsetBytes) = Read(1, 0x9011);
        var (orientationType, orientationBytes) = Read(0, 0x0112);
        return new Snapshot(values,
            DateTime.TryParseExact(ReadText(dateType, dateBytes), "yyyy:MM:dd HH:mm:ss", Invariant, DateTimeStyles.None, out var date) ? date : null,
            ReadText(offsetType, offsetBytes),
            orientationType == 3 && orientationBytes.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(orientationBytes) : null);
    }

    private static (long N, uint D)? Rational(ReadOnlySpan<byte> bytes, bool signed = false)
    {
        if (bytes.Length < 8) return null;
        uint denominator = BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]);
        return denominator == 0 ? null : (signed ? BinaryPrimitives.ReadInt32LittleEndian(bytes) :
            BinaryPrimitives.ReadUInt32LittleEndian(bytes), denominator);
    }

    private static string? ReadText(ushort type, byte[] bytes) =>
        type is 2 or 129 ? Encoding.UTF8.GetString(bytes).TrimEnd('\0') : null;

    internal static byte[] EncodePatch(
        string patch,
        DateTime? capture,
        bool wipeAllGpsIfd = false,
        bool stripCameraAndSoftware = false)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        void Add(int directory, int tag, int type, byte[]? bytes, int count = 0)
        {
            writer.Write((ushort)directory);
            writer.Write((ushort)tag);
            writer.Write((ushort)(bytes == null ? 0 : type));
            writer.Write((ushort)0);
            writer.Write((uint)(bytes == null ? 0 : count == 0 ? bytes.Length : count));
            if (bytes != null) writer.Write(bytes);
        }

        var changes = ReadChanges(patch);
        if (capture is { } date)
        {
            byte[] dateBytes = Encoding.ASCII.GetBytes(date.ToString("yyyy:MM:dd HH:mm:ss", Invariant) + "\0");
            Add(0, 0x0132, 2, dateBytes); // DateTime (IFD0)
            Add(1, 0x9003, 2, dateBytes); // DateTimeOriginal (ExifIFD)
            Add(1, 0x9004, 2, dateBytes); // DateTimeDigitized (ExifIFD)
        }

        if (wipeAllGpsIfd)
            Add(2, LivePhotoBox.Interop.NativeMediaService.GpsIfdWipeTag, 0, null);

        if (stripCameraAndSoftware)
        {
            // Software (IFD0 0x0131) and HostComputer (IFD0 0x013C) are not PhotoFields so they never collide with changes.
            Add(0, 0x0131, 0, null);
            Add(0, 0x013C, 0, null);
            foreach (var cameraField in CameraFields)
            {
                if (!changes.ContainsKey(cameraField))
                {
                    var spec = Fields[cameraField];
                    Add(spec.Directory, spec.Tag, 0, null);
                }
            }
        }

        foreach (var (field, value) in changes)
        {
            if (field == PhotoField.Coordinates)
            {
                if (value == null)
                {
                    if (!wipeAllGpsIfd)
                    {
                        for (int tag = 1; tag <= 4; tag++) Add(2, tag, 0, null);
                    }
                }
                else if (TryCoordinates(value, out var lat, out var lon))
                {
                    Add(2, 1, 2, [(byte)(lat < 0 ? 'S' : 'N'), 0]);
                    Add(2, 2, 5, Degrees(lat), 3);
                    Add(2, 3, 2, [(byte)(lon < 0 ? 'W' : 'E'), 0]);
                    Add(2, 4, 5, Degrees(lon), 3);
                }
                else throw new InvalidDataException("Invalid photo coordinates.");
                continue;
            }
            if (field == PhotoField.Altitude)
            {
                if (value == null)
                {
                    if (!wipeAllGpsIfd)
                    {
                        Add(2, 5, 1, null);
                        Add(2, 6, 5, null, 1);
                    }
                }
                else
                {
                    decimal height = decimal.Parse(value, Invariant);
                    Add(2, 5, 1, [(byte)(height < 0 ? 1 : 0)]);
                    Add(2, 6, 5, Fraction((long)Math.Round(Math.Abs(height) * 1000), 1000), 1);
                }
                continue;
            }
            FieldTag spec = Fields[field];
            if (value == null)
            {
                Add(spec.Directory, spec.Tag, 0, null);
                if (field == PhotoField.Title)
                {
                    Add(0, 0x010d, 0, null);
                    Add(1, 0xa436, 0, null);
                }
                if (field == PhotoField.Author) Add(1, 0xa437, 0, null);
                continue;
            }
            switch (spec.Type)
            {
                case 1:
                    Add(spec.Directory, spec.Tag, 1, Encoding.Unicode.GetBytes(value + "\0"));
                    if (field == PhotoField.Title)
                        Add(1, 0xa436, value.All(char.IsAscii) ? 2 : 129, Encoding.UTF8.GetBytes(value + "\0"));
                    break;
                case 2:
                    Add(spec.Directory, spec.Tag, value.All(char.IsAscii) ? 2 : 129, Encoding.UTF8.GetBytes(value + "\0"));
                    break;
                case 3:
                    byte[] single = new byte[2];
                    BinaryPrimitives.WriteUInt16LittleEndian(single, ushort.Parse(value, Invariant));
                    Add(spec.Directory, spec.Tag, 3, single, 1);
                    break;
                case 5 or 10:
                    if (!TryRational(value, spec.Type == 10, out long numerator, out uint denominator))
                        throw new InvalidDataException("Invalid EXIF rational.");
                    Add(spec.Directory, spec.Tag, spec.Type, Fraction(numerator, denominator), 1);
                    break;
            }
        }
        return buffer.ToArray();
    }

    private static byte[] Fraction(long numerator, uint denominator)
    {
        var result = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(result, unchecked((uint)numerator));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), denominator);
        return result;
    }

    private static byte[] Degrees(decimal value)
    {
        value = Math.Abs(value);
        uint degrees = (uint)value;
        decimal minutes = (value - degrees) * 60;
        // Fractional minutes retain precision across the poles and date line.
        return [.. Fraction(degrees, 1), .. Fraction((long)Math.Round(minutes * 10000000), 10000000), .. Fraction(0, 1)];
    }
}
