using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LivePhotoBox.Models;

internal sealed record EditorPhotoColor(uint Primaries, uint Transfer, uint BitDepth, bool HasIcc, bool HasGainMap);

internal sealed partial record EditorVideoMetadata(
    string Time, string Location, ulong MovieEpoch, uint Primaries, uint Transfer, uint BitDepth,
    uint? AudioTrackCount = null, string AudioFormats = "")
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const ulong QuickTimeEpoch = 2082844800;

    internal DateTimeOffset? CaptureTime
    {
        get
        {
            if (Time.Length > 0 && (Time.EndsWith('Z') || Regex.IsMatch(Time, @"[+-]\d{2}:?\d{2}$")) &&
                DateTimeOffset.TryParse(Time, Invariant, DateTimeStyles.None, out var capture)) return capture;
            return MovieEpoch is >= QuickTimeEpoch and <= QuickTimeEpoch + 4102444800UL
                ? DateTimeOffset.FromUnixTimeSeconds((long)(MovieEpoch - QuickTimeEpoch)) : null;
        }
    }

    internal bool TryPosition(out decimal lat, out decimal lon, out decimal? altitude)
    {
        lat = lon = 0;
        altitude = null;
        var match = IsoPosition().Match(Location);
        if (!match.Success || !decimal.TryParse(match.Groups[1].Value, NumberStyles.Number, Invariant, out lat) ||
            !decimal.TryParse(match.Groups[2].Value, NumberStyles.Number, Invariant, out lon) ||
            Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return false;
        if (match.Groups[3].Success && decimal.TryParse(match.Groups[3].Value, NumberStyles.Number, Invariant, out var meters))
            altitude = meters;
        return true;
    }

    internal static string FormatPosition(decimal lat, decimal lon, decimal? altitude) =>
        lat.ToString("+00.########;-00.########;+00.0", Invariant) +
        lon.ToString("+000.########;-000.########;+000.0", Invariant) +
        (altitude?.ToString("+0.###;-0.###;+0.0", Invariant) ?? string.Empty) + "/";

    [GeneratedRegex(@"^([+-]\d{1,2}(?:\.\d+)?)([+-]\d{1,3}(?:\.\d+)?)([+-]\d+(?:\.\d+)?)?/?$", RegexOptions.CultureInvariant)]
    private static partial Regex IsoPosition();
}
