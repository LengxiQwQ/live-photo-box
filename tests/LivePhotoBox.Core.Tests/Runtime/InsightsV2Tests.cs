using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Media.Models;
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
    public void UnreadablePreferences_DoNotOptBackInOrOverwriteAndCanRecover()
    {
        InsightsUpload.ResetForTests(_tempRoot, new Uri("http://127.0.0.1:1/"));
        string prefs = Path.Combine(_tempRoot, "preferences.json");
        File.WriteAllText(prefs, "{");
        InsightsUpload.EnsureInitialized();
        InsightsUpload.QueueSessionStart();
        Assert.False(InsightsUpload.IsDetailedEnabled);
        Assert.Equal("{", File.ReadAllText(prefs));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "release-queue.jsonl")));
        File.WriteAllText(prefs, """{"detailedEnabled":true}""");
        Assert.True(InsightsUpload.IsDetailedEnabled);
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

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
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

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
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

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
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
        InsightsUpload.ResetForTests(root2, alwaysFail.Endpoint, eligible: true, surface: "Cli");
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

        InsightsUpload.ResetForTests(_tempRoot, new Uri("http://127.0.0.1:9/v2/events"), eligible: true);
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

        InsightsUpload.ConfigureContext("Gui", "Test");
        var env = InsightsUpload.CollectDefaultEnvironment();
        Assert.False(string.IsNullOrWhiteSpace(env.CpuBucket));
        Assert.NotNull(env.SettingsSnapshot);
        Assert.True(env.SettingsSnapshot!.ContainsKey("hwMode"));
        Assert.False(string.IsNullOrWhiteSpace(env.AppLanguage));
    }

    [Fact]
    public async Task ServerRetryAfter_AppliesToCliAndExplicitFlush()
    {
        int sent = 0;
        using var server = StartLoopback((_, res) =>
        {
            Interlocked.Increment(ref sent);
            res.AddHeader("Retry-After", "60");
            WriteJson(res, 429, new { error = "busy" });
        });
        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint);
        InsightsUpload.QueueHeartbeatIfNeeded();
        await InsightsUpload.FlushCliAsync(TimeSpan.FromSeconds(2));
        await InsightsUpload.SyncAsync(CancellationToken.None);
        Assert.Equal(1, sent);
        Assert.True(InsightsUpload.HasQueuedEvents());
    }

    [Fact]
    public async Task SplitCountsOneInputTwoOutputs_AndCancelledWorkIsNotCompleted()
    {
        var results = new List<(int Total, int Images, int Videos, string Status)>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var events = doc.RootElement.GetProperty("events").EnumerateArray().ToArray();
            foreach (var e in events.Where(e => e.GetProperty("type").GetString() == "task_completed"))
                results.Add((e.GetProperty("totalItems").GetInt32(), e.GetProperty("imageCount").GetInt32(),
                    e.GetProperty("videoCount").GetInt32(), e.GetProperty("taskStatus").GetString()!));
            WriteJson(res, 200, new { accepted = events.Select(e => e.GetProperty("eventId").GetString()).ToArray() });
        });
        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint);
        using (LocalInsights.Begin("Split")) LocalInsights.RecordItem(new("Split", null, null, 0, 0, 0, Images: 1, Videos: 1));
        using (LocalInsights.Begin("Split")) LocalInsights.RecordItem(new("Split", null, null, 0, 0, 1));
        await InsightsUpload.SyncAsync(CancellationToken.None);
        Assert.Contains((1, 1, 1, "Completed"), results);
        Assert.Contains((1, 0, 0, "Cancelled"), results);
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

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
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

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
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

    [Fact]
    public void OnlyMatchingOfficialReleaseMetadataSelectsAProductionChannel()
    {
        var builtVersion = new Version(3, 0, 0, 0);

        Assert.Null(InsightsUploadPolicy.GetReleaseChannel(null, builtVersion, null));
        Assert.Null(InsightsUploadPolicy.GetReleaseChannel(null, builtVersion, "v3.0.0-beta.3"));
        Assert.Null(InsightsUploadPolicy.GetReleaseChannel("v3.0.1", builtVersion, null));
        Assert.Null(InsightsUploadPolicy.GetReleaseChannel("v3.0.0", builtVersion, "v3.0.0-beta.3"));
        Assert.Null(InsightsUploadPolicy.GetReleaseChannel("v3.0.0-beta.2", builtVersion, "v3.0.0-beta.3"));
        Assert.Equal("Stable", InsightsUploadPolicy.GetReleaseChannel("v3.0.0", builtVersion, null));
        Assert.Equal("Beta", InsightsUploadPolicy.GetReleaseChannel("v3.0.0-beta.3", builtVersion, "v3.0.0-beta.3"));
    }

    [Theory]
    [InlineData("Gui")]
    [InlineData("Cli")]
    public async Task IneligibleProcessesCannotSendOrChangeAnExistingQueue_AndKeepLocalTotals(string surface)
    {
        int posts = 0;
        using var server = StartLoopback((_, response) =>
        {
            Interlocked.Increment(ref posts);
            WriteJson(response, 200, new { accepted = Array.Empty<string>() });
        });
        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: false, surface: surface);
        Assert.False(InsightsUpload.CanUpload);

        string currentQueue = Path.Combine(_tempRoot, "release-queue.jsonl");
        string oldQueue = Path.Combine(_tempRoot, "queue.jsonl");
        string pending = MakeHeartbeat(Guid.NewGuid());
        File.WriteAllText(currentQueue, pending);
        File.WriteAllText(oldQueue, pending);

        InsightsUpload.Start(surface);
        InsightsUpload.EnsureInitialized(surface);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "preferences.json")));
        InsightsUpload.QueueStartupHeartbeat();
        InsightsUpload.QueueSessionStart();
        InsightsUpload.QueueHeartbeatIfNeeded();
        InsightsUpload.QueueException("Convert", "QA", new IOException("test failure"));
        InsightsUpload.QueueCrashAndTryFlush("QA", new IOException("test crash"));
        using (LocalInsights.Begin("Convert"))
            LocalInsights.RecordItem(new("Convert", null, "Mp4", 0, 0, 0, Videos: 1));

        InsightsUpload.TryStartCliFlush();
        Assert.False(InsightsUpload.HasQueuedEvents());
        await InsightsUpload.FlushCliAsync(TimeSpan.FromSeconds(1));
        await InsightsUpload.FinishAsync(TimeSpan.FromSeconds(1));
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));

        Assert.Equal(0, Volatile.Read(ref posts));
        Assert.Equal(pending, File.ReadAllText(currentQueue));
        Assert.Equal(pending, File.ReadAllText(oldQueue));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "release-flush.lock")));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "release-heartbeat.txt")));
        Assert.Equal(1, LocalInsights.GetSummary(7).Days.Sum(d => d.Tasks));
    }

    [Fact]
    public async Task EligibleUploadUsesOnlyTheReleaseQueue()
    {
        Guid legacyId = Guid.NewGuid();
        string legacy = MakeHeartbeat(legacyId);
        string legacyQueue = Path.Combine(_tempRoot, "queue.jsonl");
        File.WriteAllText(legacyQueue, legacy);
        string oldOutbox = Path.Combine(_tempRoot, "outbox");
        Directory.CreateDirectory(oldOutbox);
        File.WriteAllText(Path.Combine(oldOutbox, "old.json"), "{}");
        var sent = new List<Guid>();
        using var server = StartLoopback((body, response) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = doc.RootElement.GetProperty("events").EnumerateArray()
                .Select(ev => ev.GetProperty("eventId").GetGuid()).ToArray();
            sent.AddRange(ids);
            WriteJson(response, 200, new { accepted = ids });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, surface: "Cli");
        InsightsUpload.EnsureInitialized("Cli");
        InsightsUpload.QueueHeartbeatIfNeeded();
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));

        Assert.Single(sent);
        Assert.DoesNotContain(legacyId, sent);
        Assert.Equal(legacy, File.ReadAllText(legacyQueue));
        Assert.True(File.Exists(Path.Combine(oldOutbox, "old.json")));
    }

    [Fact]
    public async Task LegacyUsageOptOutDoesNotBecomeAnAnonymousHeartbeat()
    {
        string prefs = Path.Combine(_tempRoot, "preferences.json");
        File.WriteAllText(prefs, """{"usage":false,"diagnostics":false}""");
        int posts = 0;
        using var server = StartLoopback((_, response) =>
        {
            Interlocked.Increment(ref posts);
            WriteJson(response, 200, new { accepted = Array.Empty<string>() });
        });
        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint);
        Assert.False(InsightsUpload.IsDetailedEnabled);
        Assert.True(InsightsUpload.ReadPreferences().LegacyOptOut);
        InsightsUpload.EnsureInitialized();
        InsightsUpload.QueueSessionStart();
        InsightsUpload.QueueHeartbeatIfNeeded();
        InsightsUpload.QueueCrashAndTryFlush("QA", new IOException("must not send"));
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(0, Volatile.Read(ref posts));
        Assert.False(InsightsUpload.HasQueuedEvents());
    }

    [Fact]
    public void TestsCannotSetAProductionOrArbitraryNetworkEndpoint()
    {
        Assert.Throws<ArgumentException>(() =>
            InsightsUpload.ResetForTests(_tempRoot, new Uri("https://example.invalid/v2/events")));
        Assert.Throws<ArgumentException>(() =>
            InsightsUpload.ResetForTests(_tempRoot, new Uri("http://192.0.2.1/v2/events")));
    }

    [Fact]
    public void ExportGifNormalization_AndNativeTokenPattern_WorkAsExpected()
    {
        Assert.Equal("ExportGif", LocalInsights.NormalizeOperation("exportgif"));
        Assert.Equal("ExportGif", LocalInsights.NormalizeOperation("ExportGif"));
        Assert.Equal("Gif", LocalInsights.ActualFormat(["C:\\out\\anim.gif"]));

        var bracketFault = LocalInsights.Describe(new InvalidDataException("[Unsupported] codec mismatch"), "Inspection");
        Assert.Equal("Unsupported", bracketFault.NativeCode);

        var httpFault = LocalInsights.Describe(new InvalidOperationException("Upstream failed Http-503"), "FetchRelease");
        Assert.Equal("Http-503", httpFault.NativeCode);

        var writerFault = LocalInsights.Describe(new InvalidOperationException("Failed in target_writer:samsung_mpv3"), "Writer");
        Assert.Equal("target_writer:samsung_mpv3", writerFault.NativeCode);
    }

    [Fact]
    public void ElementThemeDefault_IsSystemWhenUnset()
    {
        Assert.Equal("System", InsightsUpload.ResolveSettingsTheme((_, defaultVal) => defaultVal));
        Assert.Equal("Light", InsightsUpload.ResolveSettingsTheme((_, _) => 1));
        Assert.Equal("Dark", InsightsUpload.ResolveSettingsTheme((_, _) => 2));
        Assert.Equal("System", InsightsUpload.ResolveSettingsTheme((_, _) => 0));
    }

    [Fact]
    public async Task HardwareFallbackSuccess_DoesNotEmitError_AndNonFallbackReasonIsStripped()
    {
        var receivedTypes = new List<string>();
        int seenHwFallbackCount = -1;
        string? seenErrorFallbackReason = "unset";

        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                string type = ev.GetProperty("type").GetString()!;
                receivedTypes.Add(type);
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (type == "task_completed")
                    seenHwFallbackCount = ev.GetProperty("hwFallbackCount").GetInt32();
                if (type == "error_occurred")
                    seenErrorFallbackReason = ev.TryGetProperty("fallbackReason", out var fb) ? fb.GetString() : null;
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        var fallbackVideo = new VideoExecutionRecord
        {
            InputContainer = VideoContainer.Mov,
            InputCodec = VideoCodec.Hevc,
            RequestedContainer = VideoContainer.Mp4,
            RequestedCodec = VideoCodec.H264,
            OutputContainer = VideoContainer.Mp4,
            OutputCodec = VideoCodec.H264,
            RemuxUsed = false,
            SelectedEncoder = "libx264",
            HardwareFallbackOccurred = true,
            HardwareFallbackReason = "NVENC init failed (0x80070005)"
        };

        var successOutcome = new ProductOperationOutcome
        {
            OperationId = Guid.NewGuid(),
            Operation = ProductOperationKind.Merge,
            Status = ProductOperationStatus.Success,
            CompletionKind = ProductCompletionKind.TargetCompleted,
            SourceProtocol = SourceProtocol.AppleLivePhoto,
            RequestedSelection = new ProductRequestedSelection
            {
                TargetProtocol = TargetProtocol.GoogleMotionPhotoV2,
                OutputFormat = OutputMediaFormat.JpegMp4
            },
            CommittedOutputs = [new ProductCommittedArtifact { Role = "TargetLivePhoto", Path = "out.jpg" }],
            PreparationExecution = new NeutralPreparationExecution { Videos = [fallbackVideo] }
        };

        using (LocalInsights.Begin("Merge"))
        {
            LocalInsights.Record(successOutcome);
        }

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(1, seenHwFallbackCount);
        Assert.DoesNotContain("error_occurred", receivedTypes);

        // Now verify failed outcome with HardwareFallbackOccurred=false strips non-fallback execution notes
        var normalNoteVideo = new VideoExecutionRecord
        {
            InputContainer = VideoContainer.Mp4,
            InputCodec = VideoCodec.H264,
            RequestedContainer = VideoContainer.Mp4,
            RequestedCodec = VideoCodec.H264,
            OutputContainer = VideoContainer.Mp4,
            OutputCodec = VideoCodec.H264,
            RemuxUsed = true,
            SelectedEncoder = "copy",
            HardwareFallbackOccurred = false,
            HardwareFallbackReason = "Minimal-libav sidecar completed cleanly with no fallback"
        };

        var failedOutcome = new ProductOperationOutcome
        {
            OperationId = Guid.NewGuid(),
            Operation = ProductOperationKind.Merge,
            Status = ProductOperationStatus.Failed,
            CompletionKind = ProductCompletionKind.NoOutput,
            SourceProtocol = SourceProtocol.AppleLivePhoto,
            RequestedSelection = new ProductRequestedSelection
            {
                TargetProtocol = TargetProtocol.GoogleMotionPhotoV2,
                OutputFormat = OutputMediaFormat.JpegMp4
            },
            Diagnostic = ProductOutcomeCompletion.Failure(new InvalidDataException("bad box"), ProductOperationStage.Writer),
            PreparationExecution = new NeutralPreparationExecution { Videos = [normalNoteVideo] }
        };

        using (LocalInsights.Begin("Merge"))
        {
            LocalInsights.Record(failedOutcome);
        }

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Contains("error_occurred", receivedTypes);
        Assert.Null(seenErrorFallbackReason);
    }

    [Fact]
    public async Task CaptureInnerOutcome_PreventsDoubleCount_AndPreservesEncoderAndRootCauseFault()
    {
        var taskEvents = new List<JsonElement>();
        var errorEvents = new List<JsonElement>();

        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                string type = ev.GetProperty("type").GetString()!;
                if (type == "task_completed") taskEvents.Add(ev.Clone());
                else if (type == "error_occurred") errorEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        // Success path: EditSave wraps inner Merge outcome -> only ONE EditSave route, inherits encoder & remux/reencode
        var innerSuccess = new ProductOperationOutcome
        {
            OperationId = Guid.NewGuid(),
            Operation = ProductOperationKind.Merge,
            Status = ProductOperationStatus.Success,
            CompletionKind = ProductCompletionKind.TargetCompleted,
            SourceProtocol = SourceProtocol.AppleLivePhoto,
            RequestedSelection = new ProductRequestedSelection
            {
                TargetProtocol = TargetProtocol.OppoLivePhoto,
                OutputFormat = OutputMediaFormat.JpegMp4
            },
            CommittedOutputs = [new ProductCommittedArtifact { Role = "TargetLivePhoto", Path = "saved.jpg" }],
            PreparationExecution = new NeutralPreparationExecution
            {
                Videos =
                [
                    new VideoExecutionRecord
                    {
                        InputContainer = VideoContainer.Mov,
                        InputCodec = VideoCodec.Hevc,
                        RequestedContainer = VideoContainer.Mp4,
                        RequestedCodec = VideoCodec.H264,
                        OutputContainer = VideoContainer.Mp4,
                        OutputCodec = VideoCodec.H264,
                        RemuxUsed = false,
                        SelectedEncoder = "h264_nvenc (NVIDIA RTX 4070)",
                        HardwareFallbackOccurred = false,
                        HardwareFallbackReason = "Project-owned remux skipped cleanly"
                    }
                ]
            }
        };

        using (LocalInsights.Begin("EditSave"))
        {
            Func<ProductOperationOutcome?>? getCaptured;
            using (LocalInsights.CaptureInnerOutcome(out getCaptured))
            {
                LocalInsights.Record(innerSuccess);
            }

            LocalInsights.RecordItem(LocalInsights.BuildItemFromCapturedOutcome(
                operation: "EditSave",
                inner: getCaptured(),
                target: "OppoLivePhoto",
                format: "JpegMp4",
                exported: 1,
                failed: 0,
                cancelled: 0,
                source: "AppleLivePhoto",
                actualFormat: "Jpeg",
                durationMs: 320));
        }

        // Failure path: Cover wraps inner Merge failure -> single Cover error with inner root-cause fault (not wrapper InvalidOperationException)
        var innerFailure = new ProductOperationOutcome
        {
            OperationId = Guid.NewGuid(),
            Operation = ProductOperationKind.Merge,
            Status = ProductOperationStatus.Failed,
            CompletionKind = ProductCompletionKind.NoOutput,
            SourceProtocol = SourceProtocol.GoogleMotionPhotoV2,
            RequestedSelection = new ProductRequestedSelection
            {
                TargetProtocol = TargetProtocol.GoogleMotionPhotoV2,
                OutputFormat = OutputMediaFormat.JpegMp4
            },
            Diagnostic = ProductOutcomeCompletion.Failure(
                new InvalidDataException("LPB_ERR_MP4_ATOM"),
                ProductOperationStage.Writer)
        };

        using (LocalInsights.Begin("Cover"))
        {
            Func<ProductOperationOutcome?>? getCaptured;
            using (LocalInsights.CaptureInnerOutcome(out getCaptured))
            {
                LocalInsights.Record(innerFailure);
            }

            LocalInsights.RecordItem(LocalInsights.BuildItemFromCapturedOutcome(
                operation: "Cover",
                inner: getCaptured(),
                target: null,
                format: null,
                exported: 0,
                failed: 1,
                cancelled: 0,
                fallbackError: LocalInsights.Describe(new InvalidOperationException("outer wrapper"), "Cover"),
                source: "GoogleMotionPhotoV2"));
        }

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(2, taskEvents.Count);

        var editTask = taskEvents.Single(e => e.GetProperty("operation").GetString() == "EditSave");
        Assert.Equal(1, editTask.GetProperty("totalItems").GetInt32());
        Assert.Equal(1, editTask.GetProperty("succeededItems").GetInt32());
        Assert.Equal(1, editTask.GetProperty("reencodeCount").GetInt32());
        var editRoutes = editTask.GetProperty("routes").EnumerateArray().ToArray();
        Assert.Single(editRoutes);
        Assert.Equal("EditSave", editRoutes[0].GetProperty("operation").GetString());
        Assert.Equal("h264_nvenc", editRoutes[0].GetProperty("selectedEncoder").GetString());

        var coverError = Assert.Single(errorEvents);
        Assert.Equal("Cover", coverError.GetProperty("operation").GetString());
        Assert.Equal("Writer", coverError.GetProperty("stage").GetString());
        Assert.Equal("InvalidDataException", coverError.GetProperty("exceptionType").GetString());
        Assert.Equal("LPB_ERR_MP4_ATOM", coverError.GetProperty("nativeCode").GetString());
    }

    [Fact]
    public async Task QuickRepairNormalizesRouteOperation_AndDiscardSuppressesNestedBatch()
    {
        var taskOps = new List<(string Op, string RouteOp)>();

        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "task_completed")
                {
                    string op = ev.GetProperty("operation").GetString()!;
                    string routeOp = ev.GetProperty("routes").EnumerateArray().FirstOrDefault().ValueKind == JsonValueKind.Object
                        ? ev.GetProperty("routes")[0].GetProperty("operation").GetString()!
                        : "";
                    taskOps.Add((op, routeOp));
                }
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        using (LocalInsights.Begin("QuickRepair"))
        {
            LocalInsights.RecordItem(new("Repair", null, null, 0, 0, 0, Images: 1));
        }

        // Outer batch (like CLI Program.cs) discarded from inner scope (like CoverCommand view-only / validation error)
        using (LocalInsights.Begin("Cover", enabled: true, selection: "Default"))
        {
            using (LocalInsights.Begin("Cover", enabled: false))
            {
                LocalInsights.Discard();
            }
            LocalInsights.SetTaskStatus("PreparationFailed");
        }

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var single = Assert.Single(taskOps);
        Assert.Equal(("QuickRepair", "QuickRepair"), single);

        // Local Home summary counts QuickRepair (Images=1) as Exported=1 and ignores discarded Cover batch
        var summary = LocalInsights.GetSummary(7);
        Assert.Equal(1, summary.Days.Sum(d => d.Tasks));
        Assert.Equal(1, summary.Days.Sum(d => d.Exported));
    }

    [Fact]
    public async Task SucceededItemsAndZeroRouteSelection_PropagateToUploadAndHomeSummary()
    {
        var taskEvents = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "task_completed")
                    taskEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        // Split item produces 1 image + 1 video (1 succeeded item, 0 live)
        using (LocalInsights.Begin("Split", selection: "Explicit"))
        {
            LocalInsights.RecordItem(new("Split", null, "KeepSource", 0, 0, 0, Images: 1, Videos: 1));
        }

        // 0-route task preserves its Explicit selection
        using (LocalInsights.Begin("Merge", selection: "Explicit"))
        {
            LocalInsights.SetTaskStatus("NoWork");
        }

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var splitTask = taskEvents.Single(e => e.GetProperty("operation").GetString() == "Split");
        Assert.Equal(1, splitTask.GetProperty("succeededItems").GetInt32());
        Assert.Equal(1, splitTask.GetProperty("routes")[0].GetProperty("succeededItems").GetInt32());

        var noWorkTask = taskEvents.Single(e => e.GetProperty("operation").GetString() == "Merge");
        Assert.Equal("Explicit", noWorkTask.GetProperty("selection").GetString());
        Assert.Equal(0, noWorkTask.GetProperty("succeededItems").GetInt32());

        // Home summary Exported reflects Split's 1 succeeded item
        Assert.Equal(1, LocalInsights.GetSummary(7).Days.Sum(d => d.Exported));
    }

    [Fact]
    public async Task MultiSurfaceHeartbeatAndCliSessionStart_DoNotOverwriteEachOther()
    {
        var received = new List<(string Type, string Surface)>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                received.Add((ev.GetProperty("type").GetString()!, ev.GetProperty("surface").GetString()!));
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(false);
        InsightsUpload.QueueHeartbeatIfNeeded();

        InsightsUpload.ConfigureContext("Cli", "Winget");
        InsightsUpload.QueueHeartbeatIfNeeded();

        // Re-running GUI heartbeat on the same day must NOT emit a second GUI heartbeat
        InsightsUpload.ConfigureContext("Gui", "Portable");
        InsightsUpload.QueueHeartbeatIfNeeded();

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(1, received.Count(x => x == ("heartbeat", "Gui")));
        Assert.Equal(1, received.Count(x => x == ("heartbeat", "Cli")));

        // Enabling detailed and calling QueueCliSessionStartIfNeeded twice sends exactly ONE CLI session_start
        received.Clear();
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.ConfigureContext("Cli", "Winget", () => new InsightsUpload.EnvironmentSnapshot(
            "Windows 11", "26100", "x64", "Winget", "NVIDIA", "RTX 4070", 3u, "zh-CN", "32GB", "10-16c"));
        InsightsUpload.QueueCliSessionStartIfNeeded();
        InsightsUpload.QueueCliSessionStartIfNeeded();

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(1, received.Count(x => x == ("session_start", "Cli")));
    }

    [Fact]
    public async Task PartialPreferencesWithoutIdentity_PersistsGeneratedIdentityToDisk()
    {
        string prefsPath = Path.Combine(_tempRoot, "preferences.json");
        File.WriteAllText(prefsPath, """{"detailedEnabled":true}""");

        string? seenNativeCode = null;
        string? seenFingerprint = null;
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "error_occurred")
                {
                    seenNativeCode = ev.TryGetProperty("nativeCode", out var nc) ? nc.GetString() : null;
                    seenFingerprint = ev.TryGetProperty("fingerprint", out var fp) ? fp.GetString() : null;
                }
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "HttpStatus", "Http-503", "confirmed"));

        // Identity must have been persisted to preferences.json even though the file already existed
        var persisted = InsightsUpload.ReadPreferences();
        Assert.NotNull(persisted.Installation);
        Assert.Equal(32, persisted.Installation!.Length);
        Assert.NotNull(persisted.Token);
        Assert.Equal(64, persisted.Token!.Length);

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal("Http-503", seenNativeCode);
        Assert.False(string.IsNullOrWhiteSpace(seenFingerprint));
    }

    [Fact]
    public async Task Http413_ShrinksBatchInsteadOfDroppingAllEvents()
    {
        var acceptedIds = new List<Guid>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var events = doc.RootElement.GetProperty("events").EnumerateArray().ToArray();
            if (events.Length > 1)
            {
                WriteJson(res, 413, new { error = "payload too large" });
                return;
            }
            var ids = events.Select(e => e.GetProperty("eventId").GetGuid()).ToArray();
            acceptedIds.AddRange(ids);
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<Guid>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "HttpStatus", "Http-502", "confirmed"));
        InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "HttpStatus", "Http-503", "confirmed"));
        InsightsUpload.QueueDiagnostic("Update", new("FetchRelease", "HttpStatus", "Http-504", "confirmed"));

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(3, acceptedIds.Count);
        Assert.False(InsightsUpload.HasQueuedEvents());
    }

    [Fact]
    public async Task ReportPendingNativeCrashArtifacts_IsIdempotentSkipsManagedDumpsAndRespectsEligibility()
    {
        string logDir = Path.Combine(_tempRoot, "Logs");
        string dumpDir = Path.Combine(logDir, "Dumps");
        Directory.CreateDirectory(dumpDir);

        File.WriteAllText(Path.Combine(logDir, "shutdown-timeout.txt"),
            "Forced shutdown after 10 seconds. UTC=2026-01-01T00:00:00Z; Tick=123; Stage=drain.begin; Active=[Merge]; Debugger=False\n");
        File.WriteAllBytes(Path.Combine(dumpDir, "Live Photo Box.exe.1234.dmp"), [1, 2, 3]);
        // Managed dumps already reported by CrashHandler must be skipped
        File.WriteAllBytes(Path.Combine(dumpDir, "crash-UI-UnhandledException-20260101-1234.dmp"), [1]);
        File.WriteAllBytes(Path.Combine(dumpDir, "crash-AppDomain-UnhandledException-20260101-1234.dmp"), [1]);
        File.WriteAllBytes(Path.Combine(dumpDir, "crash-TaskScheduler-UnobservedTask-20260101-1234.dmp"), [1]);

        // Ineligible run must NOT write reported-crash-artifacts.txt or queue events
        string rootIneligible = Path.Combine(_tempRoot, "ineligible");
        Directory.CreateDirectory(rootIneligible);
        InsightsUpload.ResetForTests(rootIneligible, new Uri("http://127.0.0.1:9/v2/events"), eligible: false);
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir);
        Assert.False(File.Exists(Path.Combine(rootIneligible, "reported-crash-artifacts.txt")));
        Assert.False(File.Exists(Path.Combine(rootIneligible, "release-queue.jsonl")));

        // Eligible run queues ShutdownTimeout + NativeDump once, and skips managed dumps
        var crashes = new List<(string Source, string ExType, string? HResult, string? Stack)>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "crash_reported")
                {
                    crashes.Add((
                        ev.GetProperty("crashSource").GetString()!,
                        ev.GetProperty("exceptionType").GetString()!,
                        ev.TryGetProperty("hresult", out var hr) ? hr.GetString() : null,
                        ev.TryGetProperty("stackSummary", out var st) ? st.GetString() : null));
                }
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        string rootEligible = Path.Combine(_tempRoot, "eligible");
        Directory.CreateDirectory(rootEligible);
        InsightsUpload.ResetForTests(rootEligible, server.Endpoint, eligible: true);
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir);
        // Second call must be idempotent (no duplicates)
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir);

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(2, crashes.Count);
        Assert.Contains(("ShutdownTimeout", "ShutdownTimeout", "0x000005b4", "Shutdown.Stage:drain.begin"), crashes);
        Assert.Contains(("NativeDump", "NativeCrash", null, null), crashes);
        Assert.True(File.Exists(Path.Combine(rootEligible, "reported-crash-artifacts.txt")));
    }

    [Fact]
    public void MiniDumpHeaderReader_ParsesSyntheticDump_AndProducesDistinctFingerprints()
    {
        string dumpA = Path.Combine(_tempRoot, "crash-a.dmp");
        string dumpB = Path.Combine(_tempRoot, "crash-b.dmp");
        string corrupt = Path.Combine(_tempRoot, "corrupt.dmp");

        WriteSyntheticMiniDump(dumpA, 0xC0000005u, 0x00007FF810000000UL, 0x00100000u, 0x1234UL,
            @"C:\Users\Alice\App\LivePhotoBox.Native.dll");
        WriteSyntheticMiniDump(dumpB, 0xC000001Du, 0x00007FF820000000UL, 0x00200000u, 0x4560UL,
            @"C:\Windows\System32\nvcuda.dll");
        File.WriteAllBytes(corrupt, [0x4D, 0x44, 0x4D, 0x50, 0x00]); // truncated

        var infoA = MiniDumpHeaderReader.TryRead(dumpA);
        var infoB = MiniDumpHeaderReader.TryRead(dumpB);

        Assert.NotNull(infoA);
        Assert.Equal("0xc0000005", infoA!.ExceptionCodeHex);
        Assert.Equal("LivePhotoBox.Native.dll", infoA.ModuleName);
        Assert.Equal("0x1234", infoA.ModuleRvaHex);

        Assert.NotNull(infoB);
        Assert.Equal("0xc000001d", infoB!.ExceptionCodeHex);
        Assert.Equal("nvcuda.dll", infoB.ModuleName);
        Assert.Equal("0x4560", infoB.ModuleRvaHex);

        string fpA = LocalInsights.ComputeFingerprint("Crash", "NativeDump", "NativeCrash",
            infoA.ExceptionCodeHex, infoA.ModuleName, $"{infoA.ModuleName}+{infoA.ModuleRvaHex}");
        string fpB = LocalInsights.ComputeFingerprint("Crash", "NativeDump", "NativeCrash",
            infoB.ExceptionCodeHex, infoB.ModuleName, $"{infoB.ModuleName}+{infoB.ModuleRvaHex}");
        Assert.NotEqual(fpA, fpB);

        Assert.Null(MiniDumpHeaderReader.TryRead(corrupt));
    }

    [Fact]
    public async Task ReportPendingNativeCrashArtifacts_AttributesPreviousVersionParsesDumpAndReportsUncleanExit()
    {
        var crashEvents = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "crash_reported")
                    crashEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        // Case 1: timeout with embedded Version= + valid MDMP dump attributed to last-session-meta.json prevVersion
        string root1 = Path.Combine(_tempRoot, "crash-attr-1");
        string logDir1 = Path.Combine(root1, "Logs");
        string dumpDir1 = Path.Combine(logDir1, "Dumps");
        Directory.CreateDirectory(dumpDir1);

        File.WriteAllText(Path.Combine(root1, "last-session-meta.json"),
            """{"version":"2.9.0","channel":"Stable","startedUtc":"2026-01-01T00:00:00Z"}""");
        File.WriteAllText(Path.Combine(logDir1, "shutdown-timeout.txt"),
            "Forced shutdown after 10 seconds. UTC=2026-01-01T00:05:00Z; Version=2.8.5; Tick=123; Stage=drain.begin; Active=[Merge]; Debugger=False\n");
        string dumpFile = Path.Combine(dumpDir1, "Live Photo Box.exe.4321.dmp");
        WriteSyntheticMiniDump(dumpFile, 0xC0000005u, 0x00007FF810000000UL, 0x00100000u, 0x1234UL,
            @"C:\Program Files\LivePhotoBox\LivePhotoBox.Native.dll");

        InsightsUpload.ResetForTests(root1, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        // lastSessionCrashed=true should NOT emit duplicate UncleanExit when real artifacts were found
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir1, lastSessionCrashed: true);

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(2, crashEvents.Count);

        var timeoutEv = crashEvents.Single(e => e.GetProperty("crashSource").GetString() == "ShutdownTimeout");
        Assert.Equal("2.8.5", timeoutEv.GetProperty("appVersion").GetString());
        Assert.Equal("Shutdown.Stage:drain.begin", timeoutEv.GetProperty("stackSummary").GetString());

        var dumpEv = crashEvents.Single(e => e.GetProperty("crashSource").GetString() == "NativeDump");
        Assert.Equal("2.9.0", dumpEv.GetProperty("appVersion").GetString());
        Assert.Equal("0xc0000005", dumpEv.GetProperty("hresult").GetString());
        Assert.Equal("LivePhotoBox.Native.dll+0x1234", dumpEv.GetProperty("stackSummary").GetString());
        string expectedDumpFp = LocalInsights.ComputeFingerprint(
            "Crash", "NativeDump", "NativeCrash", "0xc0000005", "LivePhotoBox.Native.dll", "LivePhotoBox.Native.dll+0x1234");
        Assert.Equal(expectedDumpFp, dumpEv.GetProperty("fingerprint").GetString());

        // Case 2: UncleanExit with no dump/timeout -> attributed to last-session-meta.json and idempotent
        crashEvents.Clear();
        string root2 = Path.Combine(_tempRoot, "crash-attr-2");
        string logDir2 = Path.Combine(root2, "Logs");
        Directory.CreateDirectory(logDir2);
        File.WriteAllText(Path.Combine(root2, "last-session-meta.json"),
            """{"version":"2.9.1","channel":"Beta","startedUtc":"2026-01-02T00:00:00Z"}""");

        InsightsUpload.ResetForTests(root2, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir2, lastSessionCrashed: true);
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir2, lastSessionCrashed: true);

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var uncleanEv = Assert.Single(crashEvents);
        Assert.Equal("UncleanExit", uncleanEv.GetProperty("crashSource").GetString());
        Assert.Equal("UncleanShutdown", uncleanEv.GetProperty("exceptionType").GetString());
        Assert.Equal("2.9.1", uncleanEv.GetProperty("appVersion").GetString());
    }

    [Fact]
    public async Task QueueUpdateEvent_EmitsUpdateEventPayload_AndRespectsPreferences()
    {
        var updateEvents = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "update_event")
                    updateEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.QueueUpdateEvent("prompted", targetVersion: "v3.1.0");
        InsightsUpload.QueueUpdateEvent("check_failed", errorCode: "Http-503", nativeCode: "Http-503");

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Equal(2, updateEvents.Count);
        var prompted = updateEvents.Single(e => e.GetProperty("action").GetString() == "prompted");
        Assert.Equal("3.1.0", prompted.GetProperty("targetVersion").GetString());
        var failed = updateEvents.Single(e => e.GetProperty("action").GetString() == "check_failed");
        Assert.Equal("Http-503", failed.GetProperty("errorCode").GetString());
        Assert.Equal("Http-503", failed.GetProperty("nativeCode").GetString());
    }

    [Fact]
    public async Task SessionStart_IncludesSessionMetaAndAppLanguage_AndCliLeavesSettingsSnapshotNull()
    {
        var sessionEvents = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "session_start")
                    sessionEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        // GUI session_start with prevVersion, startupMs, uncleanPrevExit, appLanguage, gpuDriver
        string guiRoot = Path.Combine(_tempRoot, "sess-gui");
        Directory.CreateDirectory(guiRoot);
        File.WriteAllText(Path.Combine(guiRoot, "last-session-meta.json"),
            """{"version":"2.9.9","channel":"Stable","startedUtc":"2026-01-01T00:00:00Z"}""");

        InsightsUpload.ResetForTests(guiRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.ConfigureContext("Gui", "Portable", () => new InsightsUpload.EnvironmentSnapshot(
            "Windows 11", "26100", "x64", "Portable", "NVIDIA", "RTX 4070", 3u, "zh-CN", "32GB", "10-16c",
            new Dictionary<string, object> { ["theme"] = "System" },
            GpuDriver: "32.0.15.6636",
            AppLanguage: "zh-CN"));
        InsightsUpload.QueueSessionStart(startupMs: 412, uncleanPrevExit: true);

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var guiSess = Assert.Single(sessionEvents);
        Assert.True(guiSess.TryGetProperty("sessionId", out var sid) && Guid.TryParse(sid.GetString(), out _));
        Assert.Equal("2.9.9", guiSess.GetProperty("prevVersion").GetString());
        Assert.Equal(412, guiSess.GetProperty("startupMs").GetInt32());
        Assert.True(guiSess.GetProperty("uncleanPrevExit").GetBoolean());
        Assert.Equal("zh-CN", guiSess.GetProperty("appLanguage").GetString());
        Assert.Equal("32.0.15.6636", guiSess.GetProperty("gpuDriver").GetString());
        Assert.True(guiSess.TryGetProperty("settingsSnapshot", out var guiSnap) && guiSnap.ValueKind == JsonValueKind.Object);

        // CLI environment MUST emit SettingsSnapshot = null, and discarded CLI batch MUST NOT emit session_start
        sessionEvents.Clear();
        string cliRoot = Path.Combine(_tempRoot, "sess-cli");
        Directory.CreateDirectory(cliRoot);
        InsightsUpload.ResetForTests(cliRoot, server.Endpoint, eligible: true, surface: "Cli");
        InsightsUpload.SetDetailedEnabled(true);

        var cliEnv = InsightsUpload.CollectDefaultEnvironment();
        Assert.Null(cliEnv.SettingsSnapshot);

        // Discarded CLI batch (like view-only cover) must NOT queue session_start
        using (LocalInsights.Begin("Cover", enabled: true, selection: "Default"))
        {
            LocalInsights.Discard();
        }
        Assert.False(LocalInsights.LastBatchRecorded);
        Assert.False(InsightsUpload.HasQueuedEvents());

        // Real CLI batch with a route triggers session_start inside Batch.Dispose()
        InsightsUpload.ConfigureContext("Cli", "Winget", () => new InsightsUpload.EnvironmentSnapshot(
            "Windows 11", "26100", "x64", "Winget", "NVIDIA", "RTX 4070", 3u, "en-US", "32GB", "10-16c",
            SettingsSnapshot: null, GpuDriver: "32.0.15.6636", AppLanguage: "en-US"));
        using (LocalInsights.Begin("Merge", enabled: true, selection: "Explicit"))
        {
            LocalInsights.RecordItem(new("Merge", "GoogleMotionPhotoV2", "JpegMp4", 1, 0, 0, Source: "AppleLivePhoto"));
        }
        Assert.True(LocalInsights.LastBatchRecorded);
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var cliSess = Assert.Single(sessionEvents);
        Assert.Equal("Cli", cliSess.GetProperty("surface").GetString());
        Assert.False(cliSess.TryGetProperty("settingsSnapshot", out _));
    }

    [Fact]
    public void NormalizeCameraModel_RejectsPlaceholderStrings()
    {
        Assert.Null(LocalInsights.NormalizeCameraModel("Unknown", "Unknown"));
        Assert.Null(LocalInsights.NormalizeCameraModel("", "unknown"));
        Assert.Null(LocalInsights.NormalizeCameraModel("N/A", "n/a"));
        Assert.Null(LocalInsights.NormalizeCameraModel("None", "null"));
        Assert.Null(LocalInsights.NormalizeCameraModel("Default", "generic"));
        Assert.Null(LocalInsights.NormalizeCameraModel("-", "-"));
        Assert.Equal("iPhone 16 Pro", LocalInsights.NormalizeCameraModel("Unknown", "iPhone 16 Pro"));
        Assert.Equal("vivo X200", LocalInsights.NormalizeCameraModel("vivo", "X200"));
    }

    [Fact]
    public async Task FailedVideoConversion_DoesNotIncrementReencodeCount_AndMultiSegmentFallbackCountsReencode()
    {
        var taskEvents = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "task_completed")
                    taskEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        // Failed video conversion at SourceInspection with empty encoder -> reencodeCount MUST be 0
        var failedInspectionVideo = new VideoExecutionRecord
        {
            InputContainer = VideoContainer.Mov,
            InputCodec = VideoCodec.Hevc,
            RequestedContainer = VideoContainer.Mp4,
            RequestedCodec = VideoCodec.H264,
            OutputContainer = VideoContainer.Unknown,
            OutputCodec = VideoCodec.Unknown,
            RemuxUsed = false,
            SelectedEncoder = "",
            Truth = new ConversionExecutionTruth
            {
                FailureStage = ConversionFailureStage.SourceInspection,
                FailureCategory = ConversionFailureCategory.SourceInspection
            }
        };
        var failedOutcome = new ProductOperationOutcome
        {
            OperationId = Guid.NewGuid(),
            Operation = ProductOperationKind.Merge,
            Status = ProductOperationStatus.Failed,
            CompletionKind = ProductCompletionKind.NoOutput,
            SourceProtocol = SourceProtocol.AppleLivePhoto,
            RequestedSelection = new ProductRequestedSelection
            {
                TargetProtocol = TargetProtocol.GoogleMotionPhotoV2,
                OutputFormat = OutputMediaFormat.JpegMp4
            },
            Diagnostic = ProductOutcomeCompletion.Failure(new InvalidDataException("corrupt"), ProductOperationStage.VideoConversion),
            PreparationExecution = new NeutralPreparationExecution { Videos = [failedInspectionVideo] }
        };
        using (LocalInsights.Begin("Merge"))
            LocalInsights.Record(failedOutcome);

        // Multi-segment: segment 1 re-encoded with hwFallback, segment 2 remuxed -> reencodeCount=1, hwFallbackCount=1
        var multiSegOutcome = new ProductOperationOutcome
        {
            OperationId = Guid.NewGuid(),
            Operation = ProductOperationKind.Merge,
            Status = ProductOperationStatus.Success,
            CompletionKind = ProductCompletionKind.TargetCompleted,
            SourceProtocol = SourceProtocol.AppleLivePhoto,
            RequestedSelection = new ProductRequestedSelection
            {
                TargetProtocol = TargetProtocol.GoogleMotionPhotoV2,
                OutputFormat = OutputMediaFormat.JpegMp4
            },
            CommittedOutputs = [new ProductCommittedArtifact { Role = "TargetLivePhoto", Path = "out.jpg" }],
            PreparationExecution = new NeutralPreparationExecution
            {
                Videos =
                [
                    new VideoExecutionRecord
                    {
                        InputContainer = VideoContainer.Mov,
                        InputCodec = VideoCodec.Hevc,
                        RequestedContainer = VideoContainer.Mp4,
                        RequestedCodec = VideoCodec.H264,
                        OutputContainer = VideoContainer.Mp4,
                        OutputCodec = VideoCodec.H264,
                        RemuxUsed = false,
                        SelectedEncoder = "libx264",
                        HardwareFallbackOccurred = true,
                        HardwareFallbackReason = "NVENC unavailable"
                    },
                    new VideoExecutionRecord
                    {
                        InputContainer = VideoContainer.Mp4,
                        InputCodec = VideoCodec.H264,
                        RequestedContainer = VideoContainer.Mp4,
                        RequestedCodec = VideoCodec.H264,
                        OutputContainer = VideoContainer.Mp4,
                        OutputCodec = VideoCodec.H264,
                        RemuxUsed = true,
                        SelectedEncoder = "ProjectIsoBmffStreamRemux"
                    }
                ]
            }
        };
        using (LocalInsights.Begin("Split"))
            LocalInsights.Record(multiSegOutcome);

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var failedTask = taskEvents.Single(e => e.GetProperty("operation").GetString() == "Merge");
        Assert.Equal(0, failedTask.GetProperty("reencodeCount").GetInt32());
        Assert.Equal(0, failedTask.GetProperty("remuxCount").GetInt32());

        var multiTask = taskEvents.Single(e => e.GetProperty("operation").GetString() == "Split");
        Assert.Equal(1, multiTask.GetProperty("reencodeCount").GetInt32());
        Assert.Equal(1, multiTask.GetProperty("hwFallbackCount").GetInt32());
    }

    [Fact]
    public async Task ZeroRouteTasks_DoNotPolluteLocalSummary_AndPreparationFailedPersistsAfterRecordFailure()
    {
        var taskEvents = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "task_completed")
                    taskEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        using (LocalInsights.Begin("Merge", selection: "Default"))
        {
            LocalInsights.SetTaskStatus("NoWork");
        }

        // Local summary must NOT record 0-route tasks
        var summary = LocalInsights.GetSummary(7);
        Assert.Equal(0, summary.Days.Sum(d => d.Tasks));
        Assert.Empty(summary.Recent);

        // PreparationFailed set AFTER RecordFailure must still resolve to "PreparationFailed"
        using (LocalInsights.Begin("Split", selection: "Default"))
        {
            LocalInsights.RecordFailure(new("Inspection", "SourceProtectionFailed", "SourceProtection", "confirmed"));
            LocalInsights.SetTaskStatus("PreparationFailed");
        }

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var prepTask = taskEvents.Single(e => e.GetProperty("operation").GetString() == "Split");
        Assert.Equal("PreparationFailed", prepTask.GetProperty("taskStatus").GetString());
    }

    [Fact]
    public async Task EditFeaturesMaskAndMediaSample_SerializeOnTaskCompleted()
    {
        var taskEvents = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                if (ev.GetProperty("type").GetString() == "task_completed")
                    taskEvents.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        InsightsUpload.ResetForTests(_tempRoot, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);

        var outcome = new ProductOperationOutcome
        {
            OperationId = Guid.NewGuid(),
            Operation = ProductOperationKind.Merge,
            Status = ProductOperationStatus.Success,
            CompletionKind = ProductCompletionKind.TargetCompleted,
            SourceProtocol = SourceProtocol.AppleLivePhoto,
            RequestedSelection = new ProductRequestedSelection
            {
                TargetProtocol = TargetProtocol.GoogleMotionPhotoV2,
                OutputFormat = OutputMediaFormat.HeicMov
            },
            CommittedOutputs = [new ProductCommittedArtifact { Role = "TargetLivePhoto", Path = "out.heic" }],
            PreparationSemantics = new NeutralMediaSemantics
            {
                PrimaryImage = new NeutralArtifactSemantics { Role = NeutralArtifactRole.PrimaryImage, ImageContainer = ImageContainer.Heic },
                MotionVideo = new NeutralArtifactSemantics { Role = NeutralArtifactRole.MotionVideo, VideoCodec = VideoCodec.Hevc },
                ColorHdr = new NeutralColorHdrSemantics { HdrState = NeutralHdrState.GainMapPresent }
            },
            PreparationExecution = new NeutralPreparationExecution
            {
                Image = new ImageExecutionRecord
                {
                    InputContainer = ImageContainer.Heic,
                    OutputContainer = ImageContainer.Heic,
                    Truth = new ConversionExecutionTruth { InputProfile = "HDR-GainMap" }
                },
                Videos =
                [
                    new VideoExecutionRecord
                    {
                        InputContainer = VideoContainer.Mov,
                        InputCodec = VideoCodec.Hevc,
                        RequestedContainer = VideoContainer.Mov,
                        RequestedCodec = VideoCodec.Hevc,
                        OutputContainer = VideoContainer.Mov,
                        OutputCodec = VideoCodec.Hevc,
                        RemuxUsed = true,
                        Duration = TimeSpan.FromSeconds(2.5)
                    }
                ]
            }
        };

        using (LocalInsights.Begin("EditSave", selection: "Explicit"))
        {
            LocalInsights.SetEditFeaturesMask(1 | 2 | 16 | 128);
            LocalInsights.Record(outcome);
        }

        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        var ev = Assert.Single(taskEvents);
        Assert.Equal(1 | 2 | 16 | 128, ev.GetProperty("editFeaturesMask").GetInt32());
        var sample = ev.GetProperty("mediaSample");
        Assert.Equal("Heic", sample.GetProperty("imageContainer").GetString());
        Assert.Equal("Hevc", sample.GetProperty("videoCodec").GetString());
        Assert.True(sample.GetProperty("isHdr").GetBoolean());
        Assert.True(sample.GetProperty("hasGainMap").GetBoolean());
        Assert.Equal("1.5-3.5s", sample.GetProperty("videoDurationBucket").GetString());
    }

    [Fact]
    public void ResolveAppLanguage_MatchesSettingsPageIndices()
    {
        Assert.Equal("Auto", InsightsUpload.ResolveAppLanguage((_, _) => 0));
        Assert.Equal("en-US", InsightsUpload.ResolveAppLanguage((_, _) => 1));
        Assert.Equal("zh-Hans", InsightsUpload.ResolveAppLanguage((_, _) => 2));
    }

    [Fact]
    public async Task ManagedFatalCrash_DoesNotDoubleReportUncleanExit_AndFingerprintsIgnoreActiveBatch()
    {
        var events = new List<JsonElement>();
        using var server = StartLoopback((body, res) =>
        {
            using var doc = JsonDocument.Parse(body);
            var ids = new List<string>();
            foreach (var ev in doc.RootElement.GetProperty("events").EnumerateArray())
            {
                ids.Add(ev.GetProperty("eventId").GetString()!);
                events.Add(ev.Clone());
            }
            WriteJson(res, 200, new { accepted = ids, rejected = Array.Empty<string>() });
        });

        // 1. Session 1 has a managed fatal crash (with a crash-UI-*.dmp written)
        string root = Path.Combine(_tempRoot, "managed-crash-dedup");
        string logDir = Path.Combine(root, "Logs");
        string dumpDir = Path.Combine(logDir, "Dumps");
        Directory.CreateDirectory(dumpDir);

        InsightsUpload.ResetForTests(root, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.QueueCrashAndTryFlush("Dispatcher", new InvalidOperationException("ui boom"));
        File.WriteAllBytes(Path.Combine(dumpDir, "crash-UI-UnhandledException-20261224-1.dmp"), [1, 2, 3, 4]);
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.Single(events, e => e.GetProperty("type").GetString() == "crash_reported");

        // 2. Next launch sees lastSessionCrashed=true -> MUST NOT emit duplicate UncleanExit!
        events.Clear();
        InsightsUpload.ResetForTests(root, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir, lastSessionCrashed: true);
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() == "crash_reported");

        // 3. Even if session meta was missing, a fresh crash-UI-*.dmp alone suppresses UncleanExit
        string root2 = Path.Combine(_tempRoot, "managed-dump-only");
        string logDir2 = Path.Combine(root2, "Logs");
        string dumpDir2 = Path.Combine(logDir2, "Dumps");
        Directory.CreateDirectory(dumpDir2);
        File.WriteAllBytes(Path.Combine(dumpDir2, "crash-AppDomain-UnhandledException-20261224-1.dmp"), [1, 2, 3, 4]);
        InsightsUpload.ResetForTests(root2, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        InsightsUpload.ReportPendingNativeCrashArtifacts(logDir2, lastSessionCrashed: true);
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));
        Assert.DoesNotContain(events, e => e.GetProperty("type").GetString() == "crash_reported");

        // 4. Crash fingerprint is invariant to concurrent ActiveOperation, and QueueDiagnostic hashes normOp
        events.Clear();
        string root3 = Path.Combine(_tempRoot, "fp-stability");
        InsightsUpload.ResetForTests(root3, server.Endpoint, eligible: true, surface: "Gui");
        InsightsUpload.SetDetailedEnabled(true);
        var ex1 = new InvalidOperationException("same crash");
        var ex2 = new InvalidOperationException("same crash");
        InsightsUpload.QueueCrashDeferred("UnobservedTask", ex1);
        using (LocalInsights.Begin("Merge"))
        {
            InsightsUpload.QueueCrashDeferred("UnobservedTask", ex2);
        }
        var diagEx = new UnauthorizedAccessException("denied");
        InsightsUpload.QueueDiagnostic("Editor", LocalInsights.Describe(diagEx, "PreviewMetadata"));
        Assert.True(await InsightsUpload.SyncAsync(CancellationToken.None));

        var crashFps = events.Where(e => e.GetProperty("type").GetString() == "crash_reported")
            .Select(e => e.GetProperty("fingerprint").GetString()).ToArray();
        Assert.Equal(2, crashFps.Length);
        Assert.Equal(crashFps[0], crashFps[1]);

        var diagEv = Assert.Single(events, e => e.GetProperty("type").GetString() == "error_occurred");
        string expectedDiagFp = LocalInsights.ComputeFingerprint("Editor", "PreviewMetadata", "UnauthorizedAccessException", "AccessDenied", null, null);
        Assert.Equal(expectedDiagFp, diagEv.GetProperty("fingerprint").GetString());
    }

    private static void WriteSyntheticMiniDump(
        string path,
        uint exceptionCode,
        ulong moduleBase,
        uint moduleSize,
        ulong exceptionRva,
        string moduleFullPath)
    {
        // Layout:
        // 0..32: MINIDUMP_HEADER (32 bytes)
        // 32..56: 2 x MINIDUMP_DIRECTORY (24 bytes)
        // 56..96: MINIDUMP_EXCEPTION_STREAM (40 bytes)
        // 96..208: MINIDUMP_MODULE_LIST (4 + 108 = 112 bytes)
        // 208..: MINIDUMP_STRING (4 + UTF-16LE bytes + 2 NUL)
        const uint dirRva = 32;
        const uint exRva = 56;
        const uint exSize = 40;
        const uint modRva = 96;
        const uint modSize = 4 + 108;
        const uint strRva = 208;

        byte[] pathBytes = Encoding.Unicode.GetBytes(moduleFullPath);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);

        // MINIDUMP_HEADER
        bw.Write(0x504D444Du); // 'MDMP'
        bw.Write(0x0000A793u); // Version
        bw.Write(2u);          // NumberOfStreams
        bw.Write(dirRva);      // StreamDirectoryRva
        bw.Write(0u);          // CheckSum
        bw.Write(0u);          // TimeDateStamp
        bw.Write(0UL);         // Flags

        // Directory 0: ExceptionStream (6)
        bw.Write(6u);
        bw.Write(exSize);
        bw.Write(exRva);
        // Directory 1: ModuleListStream (4)
        bw.Write(4u);
        bw.Write(modSize);
        bw.Write(modRva);

        // MINIDUMP_EXCEPTION_STREAM (at 56)
        bw.Write(100u);                        // ThreadId
        bw.Write(0u);                          // __alignment
        bw.Write(exceptionCode);               // ExceptionCode
        bw.Write(0u);                          // ExceptionFlags
        bw.Write(0UL);                         // ExceptionRecord
        bw.Write(moduleBase + exceptionRva);   // ExceptionAddress
        bw.Write(0u);                          // NumberParameters
        bw.Write(0u);                          // __unusedAlignment

        // MINIDUMP_MODULE_LIST (at 96)
        bw.Write(1u);                          // NumberOfModules
        bw.Write(moduleBase);                  // BaseOfImage (8)
        bw.Write(moduleSize);                  // SizeOfImage (4)
        bw.Write(0u);                          // CheckSum (4)
        bw.Write(0u);                          // TimeDateStamp (4)
        bw.Write(strRva);                      // ModuleNameRva (4)
        bw.Write(new byte[108 - 24]);          // VersionInfo + CvRecord + MiscRecord + Reserved0/1

        // MINIDUMP_STRING (at 208)
        bw.Write((uint)pathBytes.Length);
        bw.Write(pathBytes);
        bw.Write((ushort)0);
    }

    private static string MakeHeartbeat(Guid id) => JsonSerializer.Serialize(new
    {
        eventId = id,
        occurredAt = DateTimeOffset.UtcNow,
        type = "heartbeat",
        channel = "Stable",
        surface = "Gui"
    });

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
