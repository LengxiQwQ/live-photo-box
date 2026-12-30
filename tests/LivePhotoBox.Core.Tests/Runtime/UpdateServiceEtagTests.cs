using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Runtime;

[Trait("Category", "UpdateService")]
public sealed class UpdateServiceEtagTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string?> ObservedIfNoneMatch { get; } = [];
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            string? inm = request.Headers.IfNoneMatch.Count > 0
                ? string.Join(", ", request.Headers.IfNoneMatch.Select(v => v.ToString()))
                : null;
            ObservedIfNoneMatch.Add(inm);
            return Task.FromResult(responder(request));
        }
    }

    private static string BuildReleaseJson(string tagName) =>
        $$"""
        [
          {
            "tag_name": "{{tagName}}",
            "name": "Release {{tagName}}",
            "html_url": "https://github.com/LengxiQwQ/live-photo-box/releases/tag/{{tagName}}",
            "body": "Release notes for {{tagName}}",
            "draft": false,
            "prerelease": false,
            "assets": [
              {
                "name": "LivePhotoBox-{{tagName}}-portable.zip",
                "browser_download_url": "https://github.com/LengxiQwQ/live-photo-box/releases/download/{{tagName}}/LivePhotoBox-{{tagName}}-portable.zip",
                "size": 1024,
                "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
              }
            ]
          }
        ]
        """;

    [Fact]
    public async Task FetchLatestReleaseResultAsync_PersistsEtag_SendsIfNoneMatch_AndReusesCacheOn304()
    {
        using var ws = new TestFixtureWorkspace();
        string cachePath = Path.Combine(ws.RootDirectory, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/LengxiQwQ/live-photo-box/releases?per_page=100";

        int step = 0;
        using var handler = new StubHttpHandler(_ =>
        {
            step++;
            if (step == 1)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BuildReleaseJson("v3.1.0"), Encoding.UTF8, "application/json")
                };
                ok.Headers.ETag = new EntityTagHeaderValue("\"etag-v310\"", isWeak: true);
                return ok;
            }
            if (step == 2)
            {
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }
            if (step == 3)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BuildReleaseJson("v3.2.0"), Encoding.UTF8, "application/json")
                };
                ok.Headers.ETag = new EntityTagHeaderValue("\"etag-v320\"");
                return ok;
            }

            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        using var invoker = new HttpMessageInvoker(handler);

        // 1. Cold cache -> 200 OK stores ETag + payload
        var first = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: true, cacheFilePath: cachePath);
        Assert.Equal(200, first.HttpStatusCode);
        Assert.False(first.IsNetworkError);
        Assert.Equal("v3.1.0", first.Release?.TagName);
        Assert.Null(handler.ObservedIfNoneMatch[0]);
        Assert.True(File.Exists(cachePath));

        // 2. Warm cache -> sends If-None-Match, handles 304 Not Modified seamlessly
        var second = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: true, cacheFilePath: cachePath);
        Assert.Equal(304, second.HttpStatusCode);
        Assert.False(second.IsNetworkError);
        Assert.Equal("v3.1.0", second.Release?.TagName);
        Assert.Equal("W/\"etag-v310\"", handler.ObservedIfNoneMatch[1]);

        // 3. Upstream changed -> 200 OK updates cache with new ETag + payload
        var third = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: true, cacheFilePath: cachePath);
        Assert.Equal(200, third.HttpStatusCode);
        Assert.Equal("v3.2.0", third.Release?.TagName);
        Assert.Equal("W/\"etag-v310\"", handler.ObservedIfNoneMatch[2]);

        // 4. Subsequent check -> sends updated ETag and serves v3.2.0 from cache on 304
        var fourth = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: true, cacheFilePath: cachePath);
        Assert.Equal(304, fourth.HttpStatusCode);
        Assert.Equal("v3.2.0", fourth.Release?.TagName);
        Assert.Equal("\"etag-v320\"", handler.ObservedIfNoneMatch[3]);
    }

    [Fact]
    public async Task FetchLatestReleaseResultAsync_RateLimited403_BackgroundReusesRecentCache_ManualReportsError()
    {
        using var ws = new TestFixtureWorkspace();
        string cachePath = Path.Combine(ws.RootDirectory, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/LengxiQwQ/live-photo-box/releases?per_page=100";

        int step = 0;
        using var handler = new StubHttpHandler(_ =>
        {
            step++;
            if (step == 1)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BuildReleaseJson("v3.1.0"), Encoding.UTF8, "application/json")
                };
                ok.Headers.ETag = new EntityTagHeaderValue("\"etag-rl\"", isWeak: true);
                return ok;
            }

            var rl = new HttpResponseMessage(HttpStatusCode.Forbidden);
            rl.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            return rl;
        });
        using var invoker = new HttpMessageInvoker(handler);

        // Seed cache
        var seeded = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: false, cacheFilePath: cachePath);
        Assert.Equal("v3.1.0", seeded.Release?.TagName);

        // Background check on 403 reuses recent cache cleanly
        var bg = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: false, cacheFilePath: cachePath);
        Assert.Equal("v3.1.0", bg.Release?.TagName);
        Assert.False(bg.IsNetworkError);
        Assert.Equal(403, bg.HttpStatusCode);

        // Manual check on 403 transparently reports rate limit instead of hiding it
        var manual = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: true, cacheFilePath: cachePath);
        Assert.Null(manual.Release);
        Assert.False(manual.IsNetworkError);
        Assert.Equal(403, manual.HttpStatusCode);
    }

    [Fact]
    public async Task FetchLatestReleaseResultAsync_NetworkFailure_BackgroundReusesRecentCache_ManualReportsError()
    {
        using var ws = new TestFixtureWorkspace();
        string cachePath = Path.Combine(ws.RootDirectory, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/LengxiQwQ/live-photo-box/releases?per_page=100";

        int step = 0;
        using var handler = new StubHttpHandler(_ =>
        {
            step++;
            if (step == 1)
            {
                var ok = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(BuildReleaseJson("v3.1.0"), Encoding.UTF8, "application/json")
                };
                ok.Headers.ETag = new EntityTagHeaderValue("\"etag-net\"", isWeak: true);
                return ok;
            }

            throw new HttpRequestException("Simulated transient DNS failure");
        });
        using var invoker = new HttpMessageInvoker(handler);

        var seeded = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: false, cacheFilePath: cachePath);
        Assert.Equal("v3.1.0", seeded.Release?.TagName);

        var bg = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: false, cacheFilePath: cachePath);
        Assert.Equal("v3.1.0", bg.Release?.TagName);
        Assert.False(bg.IsNetworkError);

        var manual = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: true, cacheFilePath: cachePath);
        Assert.Null(manual.Release);
        Assert.True(manual.IsNetworkError);
    }

    [Fact]
    public async Task FetchLatestReleaseResultAsync_CorruptCachedPayloadOn304_EvictsAndRetriesUnconditionally()
    {
        using var ws = new TestFixtureWorkspace();
        string cachePath = Path.Combine(ws.RootDirectory, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/LengxiQwQ/live-photo-box/releases?per_page=100";

        string corruptStore =
            $$"""
            {
              "entries": {
                "{{testUrl}}": {
                  "etag": "W/\"corrupt-etag\"",
                  "fetchedAtUtc": "{{DateTimeOffset.UtcNow:O}}",
                  "payloadJson": "{not-valid-json"
                }
              }
            }
            """;
        await File.WriteAllTextAsync(cachePath, corruptStore, Encoding.UTF8);

        int step = 0;
        using var handler = new StubHttpHandler(_ =>
        {
            step++;
            if (step == 1)
                return new HttpResponseMessage(HttpStatusCode.NotModified);

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildReleaseJson("v3.3.0"), Encoding.UTF8, "application/json")
            };
            ok.Headers.ETag = new EntityTagHeaderValue("\"fresh-etag\"");
            return ok;
        });
        using var invoker = new HttpMessageInvoker(handler);

        var res = await UpdateService.FetchLatestReleaseResultAsync(
            ct: CancellationToken.None, customInvoker: invoker, requestUrl: testUrl, manual: true, cacheFilePath: cachePath);

        Assert.Equal(2, handler.CallCount);
        Assert.Equal("W/\"corrupt-etag\"", handler.ObservedIfNoneMatch[0]);
        Assert.Null(handler.ObservedIfNoneMatch[1]);
        Assert.Equal(200, res.HttpStatusCode);
        Assert.Equal("v3.3.0", res.Release?.TagName);
    }
}
