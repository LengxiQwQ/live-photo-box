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
using LivePhotoBox.Cli.Infrastructure;
using Xunit;

namespace LivePhotoBox.CLI.Tests;

[Trait("Category", "UpdateCheckService")]
public sealed class UpdateCheckServiceEtagTests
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
            "draft": false,
            "prerelease": false,
            "assets": [
              {
                "name": "LivePhotoBox-{{tagName}}-cli.zip",
                "size": 2048,
                "browser_download_url": "https://github.com/LengxiQwQ/live-photo-box/releases/download/{{tagName}}/LivePhotoBox-{{tagName}}-cli.zip",
                "digest": "sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789"
              }
            ]
          }
        ]
        """;

    [Fact]
    public async Task FetchLatestReleaseAsync_PersistsEtag_SendsIfNoneMatch_AndReusesCacheOn304()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lpb_cli_etag_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string cachePath = Path.Combine(tempDir, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/lengxiqwq/live-photo-box/releases?per_page=100";

        try
        {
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
                    ok.Headers.ETag = new EntityTagHeaderValue("\"cli-v310\"", isWeak: true);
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
                    ok.Headers.ETag = new EntityTagHeaderValue("\"cli-v320\"");
                    return ok;
                }
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            });
            using var invoker = new HttpMessageInvoker(handler);

            // 1. Cold fetch -> 200 OK writes ETag + payload
            var first = await UpdateCheckService.FetchLatestReleaseAsync(
                maxAttempts: 1,
                customInvoker: invoker,
                requestUrlOverride: testUrl,
                cacheFilePath: cachePath,
                ct: CancellationToken.None);
            Assert.NotNull(first);
            Assert.Equal("v3.1.0", first.TagName);
            Assert.Equal("3.1.0", first.Version);
            Assert.Single(first.Assets);
            Assert.Null(handler.ObservedIfNoneMatch[0]);
            Assert.True(File.Exists(cachePath));

            // 2. Warm fetch -> sends If-None-Match, reuses cached payload on 304
            var second = await UpdateCheckService.FetchLatestReleaseAsync(
                maxAttempts: 1,
                customInvoker: invoker,
                requestUrlOverride: testUrl,
                cacheFilePath: cachePath,
                ct: CancellationToken.None);
            Assert.NotNull(second);
            Assert.Equal("v3.1.0", second.TagName);
            Assert.Single(second.Assets);
            Assert.Equal("W/\"cli-v310\"", handler.ObservedIfNoneMatch[1]);

            // 3. New release -> 200 OK updates cache with new ETag
            var third = await UpdateCheckService.FetchLatestReleaseAsync(
                maxAttempts: 1,
                customInvoker: invoker,
                requestUrlOverride: testUrl,
                cacheFilePath: cachePath,
                ct: CancellationToken.None);
            Assert.NotNull(third);
            Assert.Equal("v3.2.0", third.TagName);
            Assert.Equal("W/\"cli-v310\"", handler.ObservedIfNoneMatch[2]);

            // 4. Subsequent check -> sends new ETag and returns v3.2.0 from cache on 304
            var fourth = await UpdateCheckService.FetchLatestReleaseAsync(
                maxAttempts: 1,
                customInvoker: invoker,
                requestUrlOverride: testUrl,
                cacheFilePath: cachePath,
                ct: CancellationToken.None);
            Assert.NotNull(fourth);
            Assert.Equal("v3.2.0", fourth.TagName);
            Assert.Equal("\"cli-v320\"", handler.ObservedIfNoneMatch[3]);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FetchLatestReleaseAsync_RateLimited403_ReportsTransparentRateLimitError()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lpb_cli_rl_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string cachePath = Path.Combine(tempDir, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/lengxiqwq/live-photo-box/releases?per_page=100";

        try
        {
            using var handler = new StubHttpHandler(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                response.Headers.Add("X-RateLimit-Remaining", "0");
                return response;
            });
            using var invoker = new HttpMessageInvoker(handler);

            var result = await UpdateCheckService.FetchLatestReleaseAsync(
                maxAttempts: 1,
                customInvoker: invoker,
                requestUrlOverride: testUrl,
                cacheFilePath: cachePath,
                ct: CancellationToken.None);

            Assert.Null(result);
            Assert.Equal("rate limited (HTTP 403)", UpdateCheckService.LastFetchError);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FetchLatestReleaseAsync_Generic403WithoutRateLimitHeader_ReportsGenericHttp403()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lpb_cli_403_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string cachePath = Path.Combine(tempDir, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/lengxiqwq/live-photo-box/releases?per_page=100";

        try
        {
            using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
            using var invoker = new HttpMessageInvoker(handler);

            var result = await UpdateCheckService.FetchLatestReleaseAsync(
                maxAttempts: 1,
                customInvoker: invoker,
                requestUrlOverride: testUrl,
                cacheFilePath: cachePath,
                ct: CancellationToken.None);

            Assert.Null(result);
            Assert.Equal("HTTP 403", UpdateCheckService.LastFetchError);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FetchLatestReleaseAsync_CorruptCachedPayloadOn304_EvictsAndRetriesUnconditionally()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "lpb_cli_corrupt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string cachePath = Path.Combine(tempDir, "update-cache.json");
        const string testUrl = "https://api.github.com/repos/lengxiqwq/live-photo-box/releases?per_page=100";

        try
        {
            string corruptStore =
                $$"""
                {
                  "entries": {
                    "{{testUrl}}": {
                      "etag": "W/\"cli-corrupt\"",
                      "fetchedAtUtc": "{{DateTimeOffset.UtcNow:O}}",
                      "payloadJson": "{corrupted-json"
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
                ok.Headers.ETag = new EntityTagHeaderValue("\"cli-fresh\"");
                return ok;
            });
            using var invoker = new HttpMessageInvoker(handler);

            var res = await UpdateCheckService.FetchLatestReleaseAsync(
                maxAttempts: 1,
                customInvoker: invoker,
                requestUrlOverride: testUrl,
                cacheFilePath: cachePath,
                ct: CancellationToken.None);

            Assert.NotNull(res);
            Assert.Equal("v3.3.0", res.TagName);
            Assert.Equal(2, handler.CallCount);
            Assert.Equal("W/\"cli-corrupt\"", handler.ObservedIfNoneMatch[0]);
            Assert.Null(handler.ObservedIfNoneMatch[1]);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
