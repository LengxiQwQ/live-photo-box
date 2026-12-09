using System;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LivePhotoBox.Services;

internal enum PhotoAddressRegion { Auto, Mainland, Overseas }
internal enum PhotoAddressStatus { Found, NotFound, NotConfigured, Unavailable }
internal readonly record struct PhotoAddressResult(PhotoAddressStatus Status, string? Address = null);

internal sealed class PhotoAddressLookup(HttpClient http, Func<string, string?> configuration, Func<string?> systemRegion)
{
    internal static PhotoAddressLookup Default { get; } =
        new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }), Environment.GetEnvironmentVariable, ReadWindowsRegion);

    internal static PhotoAddressRegion ResolveRegion(PhotoAddressRegion preference, string? windows, string? network) =>
        preference != PhotoAddressRegion.Auto ? preference :
        string.Equals(windows, "CN", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(network, "CN", StringComparison.OrdinalIgnoreCase) ? PhotoAddressRegion.Mainland : PhotoAddressRegion.Overseas;

    internal async Task<PhotoAddressResult> FindAsync(decimal latitude, decimal longitude,
        string language, PhotoAddressRegion preference, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (latitude is < -90 or > 90 || longitude is < -180 or > 180)
            return new(PhotoAddressStatus.NotFound);
        string? geoapifyKey = configuration("LPB_GEOAPIFY_API_KEY");
        string? amapKey = configuration("LPB_AMAP_API_KEY");
        string? windows = preference == PhotoAddressRegion.Auto ? systemRegion() : null;
        string? network = preference == PhotoAddressRegion.Auto && !string.IsNullOrWhiteSpace(geoapifyKey)
            ? await TryNetworkRegionAsync(geoapifyKey, token).ConfigureAwait(false) : null;
        var region = ResolveRegion(preference, windows, network);
        string? key = region == PhotoAddressRegion.Mainland ? amapKey : geoapifyKey;
        if (string.IsNullOrWhiteSpace(key)) return new(PhotoAddressStatus.NotConfigured);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            string encodedKey = Uri.EscapeDataString(key);
            string address;
            if (region == PhotoAddressRegion.Mainland)
            {
                // The conversion only affects the request. Editable EXIF stays in GPS coordinates.
                string pair = FormattableString.Invariant($"{longitude:0.######},{latitude:0.######}");
                using var converted = await JsonAsync(
                    $"https://restapi.amap.com/v3/assistant/coordinate/convert?coordsys=gps&locations={pair}&key={encodedKey}",
                    timeout.Token).ConfigureAwait(false);
                if (Text(converted.RootElement, "status") != "1" ||
                    Text(converted.RootElement, "locations") is not { Length: > 0 } position)
                    return new(PhotoAddressStatus.Unavailable);
                if (!Models.PhotoMetadata.TryCoordinates(ReverseCoordinateOrder(position), out _, out _))
                    return new(PhotoAddressStatus.Unavailable);
                using var result = await JsonAsync(
                    $"https://restapi.amap.com/v3/geocode/regeo?extensions=base&location={Uri.EscapeDataString(position)}&key={encodedKey}",
                    timeout.Token).ConfigureAwait(false);
                if (Text(result.RootElement, "status") != "1") return new(PhotoAddressStatus.Unavailable);
                address = result.RootElement.TryGetProperty("regeocode", out var geocode)
                    ? Text(geocode, "formatted_address") ?? "" : "";
            }
            else
            {
                string pair = FormattableString.Invariant($"lat={latitude:0.########}&lon={longitude:0.########}");
                using var result = await JsonAsync(
                    $"https://api.geoapify.com/v1/geocode/reverse?{pair}&format=json&limit=1&lang={Uri.EscapeDataString(language)}&apiKey={encodedKey}",
                    timeout.Token).ConfigureAwait(false);
                address = result.RootElement.TryGetProperty("results", out var rows) &&
                    rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() > 0
                    ? Text(rows[0], "formatted") ?? "" : "";
            }
            token.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(address) ? new(PhotoAddressStatus.NotFound) : new(PhotoAddressStatus.Found, address);
        }
        catch (Exception error) when (IsLookupFailure(error, token))
        {
            return new(PhotoAddressStatus.Unavailable);
        }
    }

    private async Task<string?> TryNetworkRegionAsync(string key, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var result = await JsonAsync($"https://api.geoapify.com/v1/ipinfo?apiKey={Uri.EscapeDataString(key)}",
                timeout.Token).ConfigureAwait(false);
            return result.RootElement.TryGetProperty("country", out var country) ? Text(country, "iso_code") : null;
        }
        catch (Exception error) when (IsLookupFailure(error, token)) { return null; }
    }

    private async Task<JsonDocument> JsonAsync(string address, CancellationToken token)
    {
        using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[64 * 1024];
        int length = await input.ReadAtLeastAsync(bytes, bytes.Length, false, token).ConfigureAwait(false);
        if (length == bytes.Length) throw new JsonException("Address query exceeded its response limit.");
        return JsonDocument.Parse(bytes.AsMemory(0, length));
    }

    private static bool IsLookupFailure(Exception error, CancellationToken caller) =>
        error is HttpRequestException or System.IO.IOException or JsonException or InvalidOperationException ||
        (error is OperationCanceledException && !caller.IsCancellationRequested);

    private static string? Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var node) &&
        node.ValueKind == JsonValueKind.String ? node.GetString() : null;

    private static string ReverseCoordinateOrder(string pair)
    {
        var parts = pair.Split(',');
        return parts.Length == 2 ? parts[1] + "," + parts[0] : "";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetUserDefaultGeoName(StringBuilder name, int capacity);

    private static string? ReadWindowsRegion()
    {
        var region = new StringBuilder(16);
        return OperatingSystem.IsWindows() && GetUserDefaultGeoName(region, region.Capacity) > 0
            ? region.ToString() : null;
    }
}
