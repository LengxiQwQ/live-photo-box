using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Editor;

public sealed class PhotoAddressLookupTests
{
    [Theory]
    [InlineData("CN", "MY", true)]
    [InlineData("US", "CN", true)]
    [InlineData("HK", "TW", false)]
    [InlineData("CN", null, true)]
    [InlineData("MY", null, false)]
    public void AutoRegion_UsesEitherMainlandSignal(string system, string? network, bool mainland)
        => Assert.Equal(mainland ? PhotoAddressRegion.Mainland : PhotoAddressRegion.Overseas,
            PhotoAddressLookup.ResolveRegion(PhotoAddressRegion.Auto, system, network));

    [Theory]
    [InlineData("CN", "MY", 0, true)]
    [InlineData("US", "CN", 0, true)]
    [InlineData("MY", "US", 0, false)]
    [InlineData("CN", "CN", 2, false)]
    [InlineData("MY", "US", 1, true)]
    public async Task RoutesCoordinatesOnlyToSelectedProvider(string system, string network, int mode, bool mainland)
    {
        using var handler = new AddressHandler(network);
        using var http = new HttpClient(handler);
        var lookup = new PhotoAddressLookup(http, _ => "test", () => system);
        var result = await lookup.FindAsync(3.15m, 101.71m, "zh", (PhotoAddressRegion)mode, CancellationToken.None);
        Assert.Equal(PhotoAddressStatus.Found, result.Status);
        var last = handler.Requests[^1];
        Assert.Equal(mainland ? "restapi.amap.com" : "api.geoapify.com", last.Host);
        if (mode == 0)
        {
            Assert.Equal("/v1/ipinfo", handler.Requests[0].AbsolutePath);
            Assert.DoesNotContain("101.71", handler.Requests[0].Query);
        }
        else Assert.DoesNotContain(handler.Requests, uri => uri.AbsolutePath.EndsWith("ipinfo", StringComparison.Ordinal));
        if (mainland) Assert.Contains("101.72", last.Query);
    }

    [Fact]
    public async Task MissingMainlandKey_DoesNotSendPhotoCoordinatesToOverseasProvider()
    {
        using var handler = new AddressHandler("CN");
        using var http = new HttpClient(handler);
        var lookup = new PhotoAddressLookup(http, name => name == "LPB_GEOAPIFY_API_KEY" ? "test" : null, () => "MY");
        var result = await lookup.FindAsync(3.15m, 101.71m, "zh", PhotoAddressRegion.Auto, CancellationToken.None);
        Assert.Equal(PhotoAddressStatus.NotConfigured, result.Status);
        Assert.Equal("/v1/ipinfo", Assert.Single(handler.Requests).AbsolutePath);
    }

    [Fact]
    public async Task CancelledLookup_SendsNeitherNetworkRegionNorAddressRequest()
    {
        using var handler = new AddressHandler("CN");
        using var http = new HttpClient(handler);
        var lookup = new PhotoAddressLookup(http, _ => "test", () => "MY");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            lookup.FindAsync(3.15m, 101.71m, "zh", PhotoAddressRegion.Auto, new CancellationToken(true)));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("CN", true)]
    [InlineData("MY", false)]
    public async Task UnknownNetworkRegion_UsesWindowsSignal(string system, bool mainland)
    {
        using var handler = new AddressHandler(null);
        using var http = new HttpClient(handler);
        var lookup = new PhotoAddressLookup(http, _ => "test", () => system);
        var result = await lookup.FindAsync(3.15m, 101.71m, "zh", PhotoAddressRegion.Auto, CancellationToken.None);
        Assert.Equal(PhotoAddressStatus.Found, result.Status);
        Assert.Equal(mainland ? "restapi.amap.com" : "api.geoapify.com", handler.Requests[^1].Host);
    }

    private sealed class AddressHandler(string? network) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            Requests.Add(uri);
            if (network == null && uri.AbsolutePath == "/v1/ipinfo")
                throw new HttpRequestException("Network region not available.");
            string json = uri.AbsolutePath switch
            {
                "/v1/ipinfo" => "{\"country\":{\"iso_code\":\"" + network + "\"}}",
                "/v3/assistant/coordinate/convert" => """{"status":"1","locations":"101.72,3.16"}""",
                "/v3/geocode/regeo" => """{"status":"1","regeocode":{"formatted_address":"Amap address"}}""",
                _ => """{"results":[{"formatted":"Geoapify address"}]}"""
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
