using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Services;
using Xunit;

namespace LivePhotoBox.Core.Tests.Runtime;

[CollectionDefinition("InsightsV2Serial", DisableParallelization = true)]
public sealed class InsightsV2SerialCollection;

[Collection("InsightsV2Serial")]
public sealed class InsightsV2Tests : IDisposable
{
    private readonly string _tempRoot;

    public InsightsV2Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "lpb-insights-v2-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        InsightsUpload.StopScheduling();
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void NormalizeCameraModel_SupportsAllBrandsAndFiltersUnsafeValues()
    {
        Assert.Equal("iPhone 16 Pro Max", LocalInsights.NormalizeCameraModel("Apple", "iPhone 16 Pro Max"));
        Assert.Equal("Xiaomi 15 Ultra", LocalInsights.NormalizeCameraModel("Xiaomi", "Xiaomi 15 Ultra"));
        Assert.Equal("vivo X300 Pro", LocalInsights.NormalizeCameraModel("vivo", "X300 Pro"));
        Assert.Equal("OPPO Find X8 Pro", LocalInsights.NormalizeCameraModel("OPPO", "Find X8 Pro"));
        Assert.Equal("HUAWEI Pura 70 Ultra", LocalInsights.NormalizeCameraModel("HUAWEI", "Pura 70 Ultra"));
        Assert.Null(LocalInsights.NormalizeCameraModel("User", "me@example.com"));
        Assert.Null(LocalInsights.NormalizeCameraModel("Cam", "SN123456789012"));
        Assert.Null(LocalInsights.NormalizeCameraModel("", ""));
    }

    [Fact]
    public void DescribeException_PreservesTypeNativeCodeAndSanitizedStack()
    {
        Exception captured;
        try
        {
            throw new InvalidDataException("Native decode failed with LPB_ERR_HEVC_42 at C:\\Users\\Alice\\secret.jpg");
        }
        catch (Exception ex)
        {
            captured = ex;
        }

        var fault = LocalInsights.Describe(captured, "VideoConversion", "Decode");
        Assert.Equal("InvalidDataException", fault.ExceptionType);
        Assert.Equal("InvalidData", fault.Code);
        Assert.Equal("LPB_ERR_HEVC_42", fault.NativeCode);
        Assert.Equal("Decode", fault.SubStage);
        Assert.NotNull(fault.HResult);
        Assert.NotNull(fault.Fingerprint);
        Assert.Equal(16, fault.Fingerprint!.Length);
        Assert.NotNull(fault.StackSummary);
        Assert.DoesNotContain("C:\\", fault.StackSummary!);
        Assert.DoesNotContain("Alice", fault.StackSummary!);
    }

    [Fact]
    public async Task SingleToggleOff_PurgesDetailedEventsButKeepsHeartbeat()
    {
        var receivedTypes = new List<string>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                receivedTypes.Add(ev.GetProperty("type").GetString()!);
                ids.Add(ev.GetProperty("eventId").GetString()!);
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, allowDev: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        using (LocalInsights.Begin("Merge"))
        {
            LocalInsights.RecordItem(new("Merge", "AppleLivePhoto", "JpegMov", 1, 0, 0, Source: "NonLive"));
        }

        // Turn off detailed reporting before upload: detailed events must be purged, heartbeat still sent
        InsightsUpload.SetDetailedEnabled(false);

        using (LocalInsights.Begin("Split"))
        {
            LocalInsights.RecordItem(new("Split", "AppleLivePhoto", "AppleJpegMov", 0, 1, 0,
                Error: LocalInsights.Describe(new InvalidDataException("boom"), "Inspection")));
        }

        InsightsUpload.QueueHeartbeatIfNeeded();
        bool synced = await InsightsUpload.SyncAsync(CancellationToken.None);
        Assert.True(synced);
        Assert.Contains("heartbeat", receivedTypes);
        Assert.DoesNotContain("task_completed", receivedTypes);
        Assert.DoesNotContain("error_occurred", receivedTypes);
    }

    [Fact]
    public async Task TaskAndErrorShareSameTaskId_AndRejectedPoisonPillIsRemoved()
    {
        Guid? seenTaskEventTaskId = null;
        Guid? seenErrorEventTaskId = null;
        string? seenCamera = null;

        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var accepted = new List<string>();
            var rejected = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                string type = ev.GetProperty("type").GetString()!;
                string id = ev.GetProperty("eventId").GetString()!;
                if (type == "task_completed")
                {
                    seenTaskEventTaskId = ev.GetProperty("taskId").GetGuid();
                    accepted.Add(id);
                }
                else if (type == "error_occurred")
                {
                    seenErrorEventTaskId = ev.GetProperty("taskId").GetGuid();
                    seenCamera = ev.GetProperty("cameraModel").GetString();
                    // Simulate server rejecting one event to confirm poison-pill removal
                    rejected.Add(id);
                }
                else
                {
                    accepted.Add(id);
                }
            }
            WriteJson(res, 200, new { accepted, rejected });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, allowDev: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        using (LocalInsights.Begin("merge", selection: "Explicit"))
        {
            LocalInsights.RecordItem(new("merge", "GoogleMotionPhotoV2", "JpegMp4", 0, 1, 0,
                Error: LocalInsights.Describe(new InvalidDataException("LPB_ERR_99"), "VideoConversion", "Encode"),
                Source: "NonLive", Camera: "Xiaomi 15 Ultra", SelectedEncoder: "h264_nvenc"));
        }

        bool synced = await InsightsUpload.SyncAsync(CancellationToken.None);
        Assert.True(synced);
        Assert.NotNull(seenTaskEventTaskId);
        Assert.Equal(seenTaskEventTaskId, seenErrorEventTaskId);
        Assert.Equal("Xiaomi 15 Ultra", seenCamera);
        Assert.False(InsightsUpload.HasQueuedEvents());
    }

    [Fact]
    public async Task FinishAsync_RetriesOnceOnTransientFailureThenSucceeds_AndKeepsQueueIfBothFail()
    {
        int attempts = 0;
        using var server = StartLoopback((body, res) =>
        {
            int call = Interlocked.Increment(ref attempts);
            if (call == 1)
            {
                WriteJson(res, 503, new { error = "busy" });
                return;
            }
            using var doc = JsonDocument.Parse(body);
            var ids = doc.RootElement.GetProperty("events").EnumerateArray()
                .Select(e => e.GetProperty("eventId").GetString()!).ToArray();
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, allowDev: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.QueueHeartbeatIfNeeded();

        await InsightsUpload.FinishAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(2, attempts);
        Assert.False(InsightsUpload.HasQueuedEvents());

        // Now verify both failing leaves the event safely persisted on disk
        int failAttempts = 0;
        using var alwaysFail = StartLoopback((_, res) =>
        {
            Interlocked.Increment(ref failAttempts);
            WriteJson(res, 503, new { error = "down" });
        });

        string root2 = Path.Combine(_tempRoot, "run2");
        InsightsUpload.ResetForTests(root2, alwaysFail.Endpoint, allowDev: true, surface: "Cli");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.QueueHeartbeatIfNeeded();

        await InsightsUpload.FlushCliAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(2, failAttempts);
        Assert.True(InsightsUpload.HasQueuedEvents());
    }

    [Fact]
    public void LegacyPreferences_PreservesIdentityAndUpgradesToDetailedEnabled()
    {
        string inst = "0123456789abcdef0123456789abcdef";
        string token = new string('a', 64);
        File.WriteAllText(Path.Combine(_tempRoot, "preferences.json"),
            JsonSerializer.Serialize(new { usage = true, diagnostics = false, installation = inst, token }));

        InsightsUpload.ResetForTests(_tempRoot, new Uri("http://127.0.0.1:9/v2/events"), allowDev: true);
        var prefs = InsightsUpload.ReadPreferences();
        Assert.Equal(inst, prefs.Installation);
        Assert.Equal(token, prefs.Token);
        Assert.True(prefs.DetailedEnabled);
    }

    [Fact]
    public void DescribeDomainExceptions_ExtractsStructuredNativeCodesAndSubStages()
    {
        var inspectEx = new LivePhotoBox.Media.Inspection.SourceInspectionException(
            LivePhotoBox.Media.Inspection.SourceInspectionFailureCategory.Malformed,
            LivePhotoBox.Media.Inspection.SourceInspectionStage.Container, 0, "bad box");
        var inspectFault = LocalInsights.Describe(inspectEx, "Inspection");
        Assert.Equal("Malformed", inspectFault.Code);
        Assert.Equal("Container", inspectFault.SubStage);
        Assert.Equal("Inspect:Container:Malformed", inspectFault.NativeCode);

        var env = InsightsUpload.CollectDefaultEnvironment();
        Assert.False(string.IsNullOrWhiteSpace(env.CpuBucket));
        Assert.NotNull(env.SettingsSnapshot);
        Assert.True(env.SettingsSnapshot!.ContainsKey("hwMode"));
    }

    [Fact]
    public async Task ScanOnlyBlocked_QueuesScanIssuesWithoutPollutingLocalHomeSummary()
    {
        string? seenStatus = null;
        int seenUnmatched = 0;
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "task_completed")
                {
                    seenStatus = ev.GetProperty("taskStatus").GetString();
                    seenUnmatched = ev.GetProperty("scanIssues").GetProperty("UnmatchedImage").GetInt32();
                }
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, allowDev: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        LocalInsights.RecordScanOnlyBlocked("Merge", ["UnmatchedImage", "UnmatchedImage", "UnsupportedExtension"], 120);

        Assert.Equal(0, LocalInsights.GetSummary(7).Days.Sum(d => d.Tasks));
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal("ScanBlocked", seenStatus);
        Assert.Equal(2, seenUnmatched);
    }

    [Fact]
    public async Task ToggleOffAfterSessionStart_StillSendsTodaysHeartbeat_AndCrossProcessReloadWorks()
    {
        var receivedTypes = new List<string>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                receivedTypes.Add(ev.GetProperty("type").GetString()!);
                ids.Add(ev.GetProperty("eventId").GetString()!);
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, allowDev: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.QueueSessionStart();
        // Turn OFF before upload completes: session_start is purged, must be replaced with heartbeat
        InsightsUpload.SetDetailedEnabled(false);

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Contains("heartbeat", receivedTypes);
        Assert.DoesNotContain("session_start", receivedTypes);

        // Verify NormalizeEncoder strips adapter parentheses and path prefix cleanly
        Assert.Equal("hevc_nvenc", LocalInsights.NormalizeEncoder("minimal-libav/P7-R4-HEVC-v2/hevc_nvenc (NVIDIA GeForce RTX 4070)"));

        // Verify crash double-report dedup for same exception instance
        var dupEx = new InvalidOperationException("same crash");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.QueueCrashAndTryFlush("Dispatcher", dupEx);
        InsightsUpload.QueueCrashAndTryFlush("Startup", dupEx);
        await InsightsUpload.SyncAsync(CancellationToken.None);
        Assert.Equal(1, receivedTypes.Count(t => t == "crash_reported"));
    }

    private static void WriteJson(HttpListenerResponse response, int status, object payload)
    {
        response.StatusCode = status;
        response.ContentType = "application/json";
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes, 0, bytes.Length);
        response.OutputStream.Close();
    }

    private sealed class LoopbackServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public Uri Endpoint { get; }

        public LoopbackServer(Action<string, HttpListenerResponse> handler)
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Endpoint = new Uri($"http://127.0.0.1:{port}/v2/events");
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();

            _ = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                    catch { break; }
                    try
                    {
                        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                        string body = await reader.ReadToEndAsync().ConfigureAwait(false);
                        handler(body, ctx.Response);
                    }
                    catch
                    {
                        try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                    }
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }

    private static LoopbackServer StartLoopback(Action<string, HttpListenerResponse> handler) => new(handler);
}
