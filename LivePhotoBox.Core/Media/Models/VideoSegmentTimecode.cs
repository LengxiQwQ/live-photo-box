using System;
using System.Globalization;

namespace LivePhotoBox.Media.Models;

public static class VideoSegmentTimecode
{
    public static bool TryParseUs(string? text, out long microseconds)
    {
        microseconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string trimmed = text.Trim();
        string[] parts = trimmed.Split(':');
        if (parts.Length < 1 || parts.Length > 3) return false;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!IsAsciiDigits(parts[i])) return false;
        }

        string last = parts[^1];
        int dot = last.IndexOf('.');
        string wholePart;
        string fracPart = string.Empty;
        if (dot < 0)
        {
            wholePart = last;
            if (!IsAsciiDigits(wholePart)) return false;
        }
        else
        {
            wholePart = last[..dot];
            fracPart = last[(dot + 1)..];
            if (!IsAsciiDigits(wholePart)) return false;
            if (fracPart.Length < 1 || fracPart.Length > 6 || !IsAsciiDigits(fracPart)) return false;
        }

        try
        {
            if (!decimal.TryParse(wholePart, NumberStyles.None, CultureInfo.InvariantCulture, out decimal lastSeconds)) return false;
            decimal fraction = fracPart.Length == 0 ? 0m : decimal.Parse("0." + fracPart, CultureInfo.InvariantCulture);

            if (parts.Length == 3)
            {
                if (!decimal.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out decimal hours)) return false;
                if (!decimal.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out decimal minutes)) return false;
                if (minutes >= 60m) return false;
                if (lastSeconds >= 60m) return false;
                decimal total = (hours * 60m + minutes) * 60m + lastSeconds + fraction;
                return TryConvert(total, out microseconds);
            }
            else if (parts.Length == 2)
            {
                if (!decimal.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out decimal minutes)) return false;
                if (lastSeconds >= 60m) return false;
                decimal total = minutes * 60m + lastSeconds + fraction;
                return TryConvert(total, out microseconds);
            }
            else
            {
                decimal total = lastSeconds + fraction;
                return TryConvert(total, out microseconds);
            }
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool IsAsciiDigits(string value)
    {
        if (value.Length == 0) return false;
        foreach (char c in value)
        {
            if (c < '0' || c > '9') return false;
        }
        return true;
    }

    private static bool TryConvert(decimal totalSeconds, out long microseconds)
    {
        microseconds = 0;
        decimal scaled;
        try
        {
            scaled = decimal.Round(totalSeconds * 1_000_000m, 0, MidpointRounding.AwayFromZero);
        }
        catch (OverflowException)
        {
            return false;
        }
        if (scaled < 0m || scaled > long.MaxValue) return false;
        microseconds = (long)scaled;
        return true;
    }

    public static long ParseUs(string text)
    {
        if (!TryParseUs(text, out long microseconds))
            throw new FormatException($"Invalid timecode: '{text}'.");
        return microseconds;
    }

    public static string Format(long microseconds)
    {
        if (microseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(microseconds));

        long totalMilliseconds = microseconds / 1000 + (microseconds % 1000 + 500) / 1000;
        long milliseconds = totalMilliseconds % 1000;
        long totalSeconds = totalMilliseconds / 1000;
        long seconds = totalSeconds % 60;
        long totalMinutes = totalSeconds / 60;

        if (totalMinutes >= 60)
        {
            long hours = totalMinutes / 60;
            long minutes = totalMinutes % 60;
            return string.Create(CultureInfo.InvariantCulture,
                $"{hours:00}:{minutes:00}:{seconds:00}.{milliseconds:000}");
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"{totalMinutes:00}:{seconds:00}.{milliseconds:000}");
    }
}
