using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Extraction;
using LivePhotoBox.Media.Inspection;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Protocols.Cleaning;

namespace LivePhotoBox.Services;

internal static class LocalInsights
{
    internal sealed record Route(
        string Operation,
        string? Target,
        string? Format,
        int Exported,
        int Failed,
        int Cancelled,
        string? Source = null,
        int Images = 0,
        int Videos = 0,
        string? Camera = null,
        string? Selection = null,
        string? ActualFormat = null,
        int CameraCount = 0,
        int Skipped = 0,
        int Unsupported = 0,
        int NotNeeded = 0,
        int Unstarted = 0,
        string? SelectedEncoder = null,
        int AvgDurationMs = 0,
        int SucceededItems = 0);

    internal sealed record TaskResult(
        Guid Id,
        DateTimeOffset Completed,
        string Operation,
        Route[] Routes,
        string? Status = null,
        long DurationMs = 0,
        int RemuxCount = 0,
        int ReencodeCount = 0,
        int HdrDegradedCount = 0,
        int HwFallbackCount = 0,
        Dictionary<string, int>? ScanIssues = null,
        int TotalItems = 0,
        int SucceededItems = 0,
        string Selection = "Unknown",
        int? EditFeaturesMask = null,
        Dictionary<string, object>? MediaSample = null);

    internal sealed record Item(
        string Operation,
        string? Target,
        string? Format,
        int Exported,
        int Failed,
        int Cancelled,
        Fault? Error = null,
        string? Source = null,
        int Images = 0,
        int Videos = 0,
        string? Camera = null,
        string? ActualFormat = null,
        bool? ExportCompleted = null,
        string? CameraSource = null,
        int Skipped = 0,
        int Unsupported = 0,
        int NotNeeded = 0,
        int Unstarted = 0,
        long DurationMs = 0,
        bool RemuxUsed = false,
        bool Reencoded = false,
        bool HdrDegraded = false,
        bool HardwareFallback = false,
        string? SelectedEncoder = null,
        string? FallbackReason = null,
        Dictionary<string, object>? MediaProfile = null,
        Dictionary<string, object>? MediaSample = null);

    internal sealed record Fault(
        string Stage,
        string Code,
        string Evidence,
        string Confidence,
        string? SourceState = null,
        string? CleanupState = null,
        string? SubStage = null,
        string? Category = null,
        string? ExceptionType = null,
        string? NativeCode = null,
        string? HResult = null,
        string? StackSummary = null,
        string? Fingerprint = null);

    internal sealed record Day(DateOnly Date, int Exported, int Failed, int Tasks);
    internal sealed record Summary(Day[] Days, TaskResult[] Recent);
    private sealed record Totals(int Exported, int Failed, int Tasks);
    private sealed record Data(Dictionary<DateOnly, Totals> Days, List<TaskResult> Recent);

    private sealed class InnerOutcomeCapture
    {
        public ProductOperationOutcome? Outcome;
    }

    private sealed class InnerOutcomeCaptureScope : IDisposable
    {
        private readonly InnerOutcomeCapture? _previous;

        public InnerOutcomeCaptureScope(InnerOutcomeCapture current)
        {
            _previous = ActiveInnerCapture.Value;
            ActiveInnerCapture.Value = current;
        }

        public void Dispose() => ActiveInnerCapture.Value = _previous;
    }

    private static readonly AsyncLocal<Batch?> Current = new();
    private static readonly AsyncLocal<InnerOutcomeCapture?> ActiveInnerCapture = new();
    private static bool _lastBatchRecorded;
    private static readonly HashSet<string> PlaceholderCameraTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "unknown", "n/a", "none", "null", "default", "generic", "-"
    };
    private static readonly Regex UnsafeCameraChars = new(@"[^A-Za-z0-9 ._+/\-]", RegexOptions.Compiled);
    private static readonly Regex LongDigitRun = new(@"\d{8,}", RegexOptions.Compiled);
    private static readonly Regex NativeTokenPattern = new(
        @"(?:\b(LPB_[A-Z0-9_]+|NativeResult\.[A-Za-z0-9_]+|Win32-\d+|0x[0-9A-Fa-f]{8}|Http-\d{3}|target_writer:[A-Za-z0-9_.-]+)\b|\[(Unsupported|Malformed|InvalidInput|IoError|TargetValidation|AuthorityViolation)\])",
        RegexOptions.Compiled);

    internal static string Root { get; private set; } = ResolveDefaultRoot();
    private static string SummaryPath => Path.Combine(Root, "summary.json");
    private static Mutex FileLock = CreateLock(Root);
    internal static event Action? Changed;

    private static string ResolveDefaultRoot() =>
        Environment.GetEnvironmentVariable("LPB_INSIGHTS_DIRECTORY") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LivePhotoBox", "Insights");

    private static Mutex CreateLock(string root) =>
        new(false, @"Local\LivePhotoBox.Insights." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..24]);

    internal static void OverrideRootForTests(string root)
    {
        Root = root;
        FileLock = CreateLock(root);
    }

    internal static string? ActiveOperation => Current.Value?.Operation;
    internal static bool LastBatchRecorded => Volatile.Read(ref _lastBatchRecorded);
    internal static bool HasRecordedItems => Current.Value?.HasRecordedItems == true;

    internal static void SetEditFeaturesMask(int mask)
    {
        if (Current.Value is { Enabled: true } batch)
            batch.SetEditFeaturesMask(mask);
    }

    private static bool IsVideoRecordReencoded(VideoExecutionRecord video, bool operationCompleted)
    {
        if (video.RemuxUsed || video.StreamCopied) return false;
        if (video.Truth.FailureStage is ConversionFailureStage.SourceInspection
            or ConversionFailureStage.InvalidRequest
            or ConversionFailureStage.TrustedFactsMismatch
            or ConversionFailureStage.PolicyRejection
            or ConversionFailureStage.BackendUnavailable)
            return false;
        string normalized = NormalizeEncoder(video.SelectedEncoder);
        bool hasRealEncoder = !string.IsNullOrEmpty(normalized) &&
            !string.Equals(normalized, "ProjectIsoBmffStreamRemux", StringComparison.OrdinalIgnoreCase);
        return operationCompleted || hasRealEncoder;
    }

    private static (bool RemuxUsed, bool Reencoded, string? SelectedEncoder, bool HwFallback, string? FallbackReason) SummarizeVideoExecution(
        IReadOnlyList<VideoExecutionRecord>? videos,
        bool operationCompleted)
    {
        var primaryVideo = videos is { Count: > 0 } ? videos[^1] : null;
        bool anyReencoded = videos != null && videos.Any(v =>
            IsVideoRecordReencoded(v, operationCompleted && ReferenceEquals(v, primaryVideo)));
        bool primaryRemux = primaryVideo is { RemuxUsed: true } or { StreamCopied: true };
        bool remuxUsed = primaryRemux && !anyReencoded;
        bool hwFallback = videos?.Any(v => v.HardwareFallbackOccurred) == true;

        string? selectedEncoder = primaryVideo is { SelectedEncoder.Length: > 0 }
            ? NormalizeEncoder(primaryVideo.SelectedEncoder)
            : null;
        if (string.IsNullOrEmpty(selectedEncoder) ||
            (anyReencoded && string.Equals(selectedEncoder, "ProjectIsoBmffStreamRemux", StringComparison.OrdinalIgnoreCase)))
        {
            string? fallbackEnc = videos?
                .Select(v => NormalizeEncoder(v.SelectedEncoder))
                .FirstOrDefault(e => !string.IsNullOrEmpty(e) &&
                    !string.Equals(e, "ProjectIsoBmffStreamRemux", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(fallbackEnc))
                selectedEncoder = fallbackEnc;
        }
        if (string.IsNullOrEmpty(selectedEncoder)) selectedEncoder = null;

        string? rawFallback = hwFallback
            ? videos?.Where(v => v.HardwareFallbackOccurred)
                .Select(v => v.HardwareFallbackReason)
                .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
            : null;
        string? fallbackReason = hwFallback ? NormalizeFallbackKey(rawFallback) : null;

        return (remuxUsed, anyReencoded, selectedEncoder, hwFallback, fallbackReason);
    }

    internal static string NormalizeEncoder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        int paren = s.IndexOf('(');
        if (paren > 0) s = s[..paren].Trim();
        int slash = s.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < s.Length) s = s[(slash + 1)..].Trim();
        return s.Length <= 48 ? s : s[..48];
    }

    internal static string? NormalizeFallbackKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = Regex.Replace(raw.Trim(), @"\d+", "#");
        s = Regex.Replace(s, @"[^A-Za-z0-9 ._+\-/:()[\],;=<>#]", " ").Trim();
        return s.Length == 0 ? null : s.Length <= 120 ? s : s[..120];
    }

    internal static string NormalizeOperation(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Unknown";
        return raw.Trim().ToLowerInvariant() switch
        {
            "merge" => "Merge",
            "split" => "Split",
            "repair" => "Repair",
            "quickrepair" => "QuickRepair",
            "editsave" => "EditSave",
            "cover" => "Cover",
            "convert" => "Convert",
            "exportframe" => "ExportFrame",
            "exportframes" => "ExportFrames",
            "exportvideo" => "ExportVideo",
            "exportgif" => "ExportGif",
            "update" => "Update",
            "editor" => "Editor",
            "startup" => "Startup",
            "shutdown" => "Shutdown",
            "crash" => "Crash",
            "cli" => "Cli",
            _ => raw.Trim()
        };
    }

    internal static IDisposable Begin(string operation, bool enabled = true, string selection = "Unknown") =>
        new Batch(NormalizeOperation(operation), enabled, selection);

    internal static void Discard()
    {
        Current.Value?.DiscardChain();
    }

    internal static IDisposable CaptureInnerOutcome(out Func<ProductOperationOutcome?> getCaptured)
    {
        var capture = new InnerOutcomeCapture();
        getCaptured = () => Volatile.Read(ref capture.Outcome);
        return new InnerOutcomeCaptureScope(capture);
    }

    internal static Item BuildItemFromCapturedOutcome(
        string operation,
        ProductOperationOutcome? inner,
        string? target,
        string? format,
        int exported,
        int failed,
        int cancelled,
        Fault? fallbackError = null,
        string? source = null,
        string? camera = null,
        string? actualFormat = null,
        string? cameraSource = null,
        long durationMs = 0,
        Dictionary<string, object>? extraMediaProfile = null)
    {
        string normOp = NormalizeOperation(operation);
        var videos = inner?.PreparationExecution?.Videos;
        var primaryVideo = videos is { Count: > 0 } ? videos[^1] : null;
        var primaryImage = inner?.PreparationExecution?.Image;

        bool completed = exported > 0 && failed == 0 && cancelled == 0;
        var (remuxUsed, reencoded, selectedEncoder, hwFallback, fallbackReason) =
            SummarizeVideoExecution(videos, completed);
        bool hdrDegraded = videos?.Any(v => v.Truth.HdrGainMap == ConversionComponentOutcome.Degraded) == true
            || primaryImage?.Truth.HdrGainMap == ConversionComponentOutcome.Degraded;

        long resolvedDurationMs = durationMs > 0
            ? durationMs
            : inner != null && inner.CompletedUtc > inner.StartedUtc
                ? (long)Math.Max(0, (inner.CompletedUtc - inner.StartedUtc).TotalMilliseconds)
                : 0;

        bool innerUnsupported = cancelled == 0 && exported == 0 && inner?.Status == ProductOperationStatus.Unsupported;
        int resolvedFailed = innerUnsupported ? 0 : failed;
        int resolvedUnsupported = innerUnsupported ? 1 : 0;

        Fault? fault = null;
        if (cancelled == 0 && (resolvedFailed > 0 || resolvedUnsupported > 0))
        {
            fault = inner != null && inner.Status is ProductOperationStatus.Failed or ProductOperationStatus.Unsupported
                ? BuildDiagnosticFault(normOp, inner.Diagnostic)
                : fallbackError;
        }

        Dictionary<string, object>? mediaProfile = null;
        if (resolvedFailed > 0 || resolvedUnsupported > 0 || hwFallback)
        {
            if (inner != null)
                mediaProfile = BuildMediaProfile(inner, primaryImage, primaryVideo);
            if (extraMediaProfile is { Count: > 0 })
            {
                mediaProfile ??= new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var kv in extraMediaProfile)
                    mediaProfile[kv.Key] = kv.Value;
            }
        }

        Dictionary<string, object>? mediaSample = completed && inner != null
            ? BuildMediaSample(inner, primaryImage, primaryVideo)
            : null;

        return new Item(
            Operation: normOp,
            Target: target ?? inner?.RequestedSelection.TargetProtocol?.ToString(),
            Format: format ?? inner?.RequestedSelection.OutputFormat?.ToString() ?? inner?.RequestedSelection.SplitFormat?.ToString(),
            Exported: exported,
            Failed: resolvedFailed,
            Cancelled: cancelled,
            Error: fault,
            Source: source ?? inner?.SourceProtocol?.ToString(),
            Camera: camera,
            ActualFormat: actualFormat,
            CameraSource: cameraSource,
            Unsupported: resolvedUnsupported,
            DurationMs: resolvedDurationMs,
            RemuxUsed: remuxUsed,
            Reencoded: reencoded,
            HdrDegraded: hdrDegraded,
            HardwareFallback: hwFallback,
            SelectedEncoder: selectedEncoder,
            FallbackReason: fallbackReason,
            MediaProfile: mediaProfile,
            MediaSample: mediaSample);
    }

    private static Fault BuildDiagnosticFault(string operation, ProductOperationDiagnostic diagnostic)
    {
        var baseFault = diagnostic.InsightsFault;
        string stage = diagnostic.Stage.ToString();
        string? subStage = baseFault?.SubStage
            ?? diagnostic.ConversionStage?.ToString()
            ?? diagnostic.InspectionStage?.ToString()
            ?? diagnostic.CleanerStage?.ToString();
        string category = diagnostic.Category.ToString();
        string code = diagnostic.ConversionCategory?.ToString()
            ?? diagnostic.InspectionCategory?.ToString()
            ?? diagnostic.CleanerCategory?.ToString()
            ?? baseFault?.Code
            ?? category;
        string? exType = diagnostic.ExceptionType ?? baseFault?.ExceptionType;
        string? nativeCode = diagnostic.NativeErrorCode ?? baseFault?.NativeCode;
        string? hresult = diagnostic.HResultHex ?? baseFault?.HResult;
        string? stack = diagnostic.StackSummary ?? baseFault?.StackSummary;
        string fp = ComputeFingerprint(operation, stage, exType, code, nativeCode, stack);
        return new Fault(
            Stage: stage,
            Code: code,
            Evidence: nativeCode ?? exType ?? code,
            Confidence: baseFault?.Confidence ?? "confirmed",
            SubStage: subStage,
            Category: category,
            ExceptionType: exType,
            NativeCode: nativeCode,
            HResult: hresult,
            StackSummary: stack,
            Fingerprint: fp);
    }

    internal static void Record(ProductOperationOutcome result)
    {
        if (ActiveInnerCapture.Value is { } capture)
        {
            Volatile.Write(ref capture.Outcome, result);
            return;
        }
        if (Current.Value is not { Enabled: true } batch) return;

        var videos = result.PreparationExecution?.Videos;
        var primaryVideo = videos is { Count: > 0 } ? videos[^1] : null;
        var primaryImage = result.PreparationExecution?.Image;

        bool completed = result.HasUsableOutputs;
        var (remuxUsed, reencoded, selectedEncoder, hwFallback, fallbackReason) =
            SummarizeVideoExecution(videos, completed);
        bool hdrDegraded = videos?.Any(v => v.Truth.HdrGainMap == ConversionComponentOutcome.Degraded) == true
            || primaryImage?.Truth.HdrGainMap == ConversionComponentOutcome.Degraded;

        long durationMs = result.CompletedUtc > result.StartedUtc
            ? (long)Math.Max(0, (result.CompletedUtc - result.StartedUtc).TotalMilliseconds)
            : 0;

        bool failed = result.Status == ProductOperationStatus.Failed;
        bool unsupported = result.Status == ProductOperationStatus.Unsupported;

        Fault? fault = (failed || unsupported)
            ? BuildDiagnosticFault(NormalizeOperation(result.Operation.ToString()), result.Diagnostic)
            : null;

        Dictionary<string, object>? mediaProfile = (failed || unsupported || hwFallback)
            ? BuildMediaProfile(result, primaryImage, primaryVideo)
            : null;

        Dictionary<string, object>? mediaSample = completed
            ? BuildMediaSample(result, primaryImage, primaryVideo)
            : null;

        bool live = completed && result.CompletionKind == ProductCompletionKind.TargetCompleted &&
            result.RequestedSelection.TargetProtocol.HasValue;

        batch.Record(result.OperationId, new Item(
            Operation: NormalizeOperation(result.Operation.ToString()),
            Target: result.RequestedSelection.TargetProtocol?.ToString(),
            Format: result.RequestedSelection.OutputFormat?.ToString() ?? result.RequestedSelection.SplitFormat?.ToString(),
            Exported: completed && live ? 1 : 0,
            Failed: failed ? 1 : 0,
            Cancelled: result.Status == ProductOperationStatus.Cancelled ? 1 : 0,
            Error: fault,
            Source: result.SourceProtocol?.ToString(),
            Images: completed && !live ? result.CommittedOutputs.Count(item => item.Role == "PrimaryImage") : 0,
            Videos: completed && !live ? result.CommittedOutputs.Count(item => item.Role == "MotionVideo") : 0,
            Camera: result.InsightsCamera,
            ActualFormat: completed ? ActualFormat(result.CommittedOutputs.Select(item => item.Path)) : null,
            CameraSource: result.InsightsCamera != null ? result.Inputs.FirstOrDefault(IsPhoto) : null,
            Unsupported: unsupported ? 1 : 0,
            DurationMs: durationMs,
            RemuxUsed: remuxUsed,
            Reencoded: reencoded,
            HdrDegraded: hdrDegraded,
            HardwareFallback: hwFallback,
            SelectedEncoder: selectedEncoder,
            FallbackReason: fallbackReason,
            MediaProfile: mediaProfile,
            MediaSample: mediaSample));
    }

    private static Dictionary<string, object>? BuildMediaSample(
        ProductOperationOutcome result,
        ImageExecutionRecord? image,
        VideoExecutionRecord? video)
    {
        var sample = new Dictionary<string, object>(StringComparer.Ordinal);
        var sem = result.PreparationSemantics;

        ImageContainer ic = image is { InputContainer: not ImageContainer.Unknown }
            ? image.InputContainer
            : sem?.PrimaryImage.ImageContainer ?? ImageContainer.Unknown;
        if (ic != ImageContainer.Unknown)
            sample["imageContainer"] = ic.ToString();

        VideoCodec vc = video is { InputCodec: not VideoCodec.Unknown }
            ? video.InputCodec
            : sem?.MotionVideo?.VideoCodec ?? VideoCodec.Unknown;
        if (vc != VideoCodec.Unknown)
            sample["videoCodec"] = vc.ToString();

        bool hasGainMap = sem?.GainMap != null
            || sem?.ColorHdr.HdrState == NeutralHdrState.GainMapPresent
            || image?.HdrConversionEvidence != null;

        static bool IsHdrProfile(string? profile) =>
            !string.IsNullOrWhiteSpace(profile) &&
            (profile.Contains("HDR", StringComparison.OrdinalIgnoreCase) ||
             profile.Contains("HLG", StringComparison.OrdinalIgnoreCase) ||
             profile.Contains("PQ", StringComparison.OrdinalIgnoreCase) ||
             profile.Contains("10bit", StringComparison.OrdinalIgnoreCase) ||
             profile.Contains("10-bit", StringComparison.OrdinalIgnoreCase) ||
             profile.Contains("BT2020", StringComparison.OrdinalIgnoreCase));

        bool isHdr = hasGainMap
            || IsHdrProfile(image?.Truth.InputProfile)
            || IsHdrProfile(video?.Truth.InputProfile)
            || image?.Truth.HdrGainMap is ConversionComponentOutcome.Preserved or ConversionComponentOutcome.Reencoded or ConversionComponentOutcome.Degraded
            || video?.Truth.HdrGainMap is ConversionComponentOutcome.Preserved or ConversionComponentOutcome.Reencoded or ConversionComponentOutcome.Degraded;

        if (image != null || video != null || sem != null)
        {
            sample["isHdr"] = isHdr;
            sample["hasGainMap"] = hasGainMap;
        }

        if (video is { Duration.Ticks: > 0 })
            sample["videoDurationBucket"] = BucketDuration(video.Duration.TotalSeconds);

        return sample.Count == 0 ? null : sample;
    }

    private static Dictionary<string, object>? BuildMediaProfile(
        ProductOperationOutcome result,
        ImageExecutionRecord? image,
        VideoExecutionRecord? video)
    {
        var profile = new Dictionary<string, object>(StringComparer.Ordinal);
        var sem = result.PreparationSemantics;

        if (image != null)
        {
            if (image.InputContainer != ImageContainer.Unknown) profile["imageContainer"] = image.InputContainer.ToString();
            if (!string.IsNullOrWhiteSpace(image.Truth.InputProfile) && image.Truth.InputProfile != "Unknown")
                profile["imageProfile"] = image.Truth.InputProfile;
        }
        else if (sem?.PrimaryImage.ImageContainer is { } ic && ic != ImageContainer.Unknown)
        {
            profile["imageContainer"] = ic.ToString();
        }
        else
        {
            var firstPhoto = result.Inputs.FirstOrDefault(IsPhoto);
            if (firstPhoto != null) profile["imageExt"] = Path.GetExtension(firstPhoto).TrimStart('.').ToLowerInvariant();
        }

        if (sem?.GainMap != null || sem?.ColorHdr.HdrState == NeutralHdrState.GainMapPresent)
            profile["hasGainMap"] = true;

        if (video != null)
        {
            if (video.InputContainer != VideoContainer.Unknown) profile["videoContainer"] = video.InputContainer.ToString();
            if (video.InputCodec != VideoCodec.Unknown) profile["videoCodec"] = video.InputCodec.ToString();
            if (video.Backend != VideoBackend.Unknown) profile["videoBackend"] = video.Backend.ToString();
            if (video.HardwareMode != VideoHardwareMode.Unknown) profile["hwMode"] = video.HardwareMode.ToString();
            if (!string.IsNullOrWhiteSpace(video.Truth.InputProfile) && video.Truth.InputProfile != "Unknown")
                profile["videoProfile"] = video.Truth.InputProfile;
            if (video.AudioTranscodedToAac) profile["audioTranscoded"] = true;
            if (video.Duration > TimeSpan.Zero) profile["videoDurationBucket"] = BucketDuration(video.Duration.TotalSeconds);
        }
        else if (sem?.MotionVideo != null)
        {
            if (sem.MotionVideo.VideoContainer != VideoContainer.Unknown) profile["videoContainer"] = sem.MotionVideo.VideoContainer.ToString();
            if (sem.MotionVideo.VideoCodec != VideoCodec.Unknown) profile["videoCodec"] = sem.MotionVideo.VideoCodec.ToString();
        }
        else
        {
            var firstVideo = result.Inputs.FirstOrDefault(p => Path.GetExtension(p).ToLowerInvariant() is ".mp4" or ".mov" or ".m4v");
            if (firstVideo != null) profile["videoExt"] = Path.GetExtension(firstVideo).TrimStart('.').ToLowerInvariant();
        }

        try
        {
            long totalBytes = 0;
            foreach (var p in result.Inputs)
            {
                if (File.Exists(p)) totalBytes += new FileInfo(p).Length;
            }
            if (totalBytes > 0) profile["inputSizeBucket"] = BucketBytes(totalBytes);
        }
        catch { /* ignore stat errors */ }

        return profile.Count == 0 ? null : profile;
    }

    private static string BucketDuration(double seconds) => seconds switch
    {
        < 1.5 => "<1.5s",
        <= 3.5 => "1.5-3.5s",
        <= 6.5 => "3.5-6.5s",
        <= 15.0 => "6.5-15s",
        _ => ">15s"
    };

    private static string BucketBytes(long bytes) => bytes switch
    {
        < 2 * 1024 * 1024 => "<2MB",
        < 8 * 1024 * 1024 => "2-8MB",
        < 20 * 1024 * 1024 => "8-20MB",
        < 50 * 1024 * 1024 => "20-50MB",
        _ => ">50MB"
    };

    internal static void RecordItem(Item item)
    {
        if (Current.Value is { Enabled: true } batch)
            batch.Record(Guid.NewGuid(), item with { Operation = NormalizeOperation(item.Operation) });
    }

    internal static void RecordFailure(Fault fault)
    {
        if (Current.Value is { Enabled: true } batch)
            RecordItem(new Item(batch.Operation, null, null, 0, 1, 0, fault));
    }

    internal static void RecordScanIssues(IEnumerable<ScanDiagnostic>? diagnostics)
    {
        if (diagnostics == null || Current.Value is not { Enabled: true } batch) return;
        batch.RecordScanIssues(diagnostics);
    }

    internal static void RecordScanIssueCodes(IEnumerable<string>? codes)
    {
        if (codes == null || Current.Value is not { Enabled: true } batch) return;
        foreach (var code in codes)
        {
            if (!string.IsNullOrWhiteSpace(code))
                batch.ScanIssues.AddOrUpdate(code.Trim(), 1, (_, existing) => existing + 1);
        }
    }

    internal static void RecordScanOnlyBlocked(string operation, IEnumerable<string>? codes, long durationMs)
    {
        if (codes == null || !InsightsUpload.IsDetailedEnabled) return;
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var code in codes)
        {
            if (string.IsNullOrWhiteSpace(code)) continue;
            string key = code.Trim();
            map[key] = map.GetValueOrDefault(key) + 1;
        }
        if (map.Count == 0) return;
        var task = new TaskResult(
            Id: Guid.NewGuid(),
            Completed: DateTimeOffset.Now,
            Operation: NormalizeOperation(operation),
            Routes: [],
            Status: "ScanBlocked",
            DurationMs: Math.Max(0, durationMs),
            ScanIssues: map);
        InsightsUpload.QueueTask(task, []);
    }

    internal static void SetTaskStatus(string status)
    {
        if (Current.Value is { Enabled: true } batch) batch.SetStatus(status);
    }

    internal static string? ActualFormat(IEnumerable<string> paths)
    {
        var formats = paths.Select(path => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "Jpeg",
            ".heic" or ".heif" => "Heic",
            ".mov" => "Mov",
            ".mp4" => "Mp4",
            ".png" => "Png",
            ".gif" => "Gif",
            _ => "Other"
        }).Distinct().Order(StringComparer.Ordinal).ToArray();
        return formats.Length == 0 ? null : string.Join("-", formats);
    }

    internal static string? CameraCode(string? raw) => NormalizeCameraModel(null, raw);

    internal static string? NormalizeCameraModel(string? make, string? model)
    {
        string m1 = (make ?? string.Empty).Trim();
        string m2 = (model ?? string.Empty).Trim();
        if (PlaceholderCameraTokens.Contains(m1)) m1 = string.Empty;
        if (PlaceholderCameraTokens.Contains(m2)) m2 = string.Empty;
        if (m1.Length == 0 && m2.Length == 0) return null;

        string combined;
        if (m2.Length == 0)
        {
            combined = m1;
        }
        else if (m1.Length == 0 || m2.StartsWith(m1, StringComparison.OrdinalIgnoreCase))
        {
            combined = m2;
        }
        else if (m1.Equals("Apple", StringComparison.OrdinalIgnoreCase) && m2.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase))
        {
            combined = m2;
        }
        else
        {
            combined = $"{m1} {m2}";
        }

        if (combined.Contains('@') || LongDigitRun.IsMatch(combined))
            return null;

        // Remove unsafe chars and collapse whitespace
        combined = UnsafeCameraChars.Replace(combined, " ");
        combined = Regex.Replace(combined, @"\s+", " ").Trim();
        if (combined.Length == 0 || PlaceholderCameraTokens.Contains(combined))
            return null;
        return combined.Length <= 48 ? combined : combined[..48].TrimEnd();
    }

    private static bool IsPhoto(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".heic" or ".heif";

    internal static Task<string?> ReadCameraAsync(string? path, CancellationToken token)
    {
        if (path == null || !IsPhoto(path) || token.IsCancellationRequested ||
            Current.Value is not { Enabled: true } batch ||
            !InsightsUpload.IsDetailedEnabled)
            return Task.FromResult<string?>(null);
        return batch.ReadCameraAsync(Path.GetFullPath(path), token);
    }

    private static async Task<string?> ReadCameraCoreAsync(string path, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(250));
        try
        {
            var metadata = await NativeMediaService.ReadPhotoMetadataAsync(path, budget.Token).ConfigureAwait(false);
            if (metadata == null) return null;
            metadata.Fields.TryGetValue(PhotoField.CameraMake, out var make);
            metadata.Fields.TryGetValue(PhotoField.CameraModel, out var model);
            return NormalizeCameraModel(make, model);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return null;
        }
    }

    internal static string? ExtractSanitizedStack(Exception? error)
    {
        if (error == null) return null;
        try
        {
            var inner = error.GetBaseException();
            var target = inner ?? error;
            var trace = new StackTrace(target, fNeedFileInfo: false);
            var frames = trace.GetFrames();
            if (frames == null || frames.Length == 0) return null;

            var kept = new List<string>(5);
            foreach (var frame in frames)
            {
                var method = frame.GetMethod();
                var decl = method?.DeclaringType;
                if (method == null || decl == null) continue;
                string ns = decl.Namespace ?? string.Empty;
                if (!ns.StartsWith("LivePhotoBox", StringComparison.Ordinal)) continue;
                string typeName = decl.FullName ?? decl.Name;
                int il = frame.GetILOffset();
                kept.Add(il >= 0 ? $"{typeName}.{method.Name}+IL_{il:x}" : $"{typeName}.{method.Name}");
                if (kept.Count >= 5) break;
            }
            if (kept.Count == 0)
            {
                // Fallback to top 2 non-app frames (type + method only, never paths)
                foreach (var frame in frames.Take(2))
                {
                    var method = frame.GetMethod();
                    if (method?.DeclaringType == null) continue;
                    kept.Add($"{method.DeclaringType.Name}.{method.Name}");
                }
            }
            return kept.Count == 0 ? null : string.Join("\n", kept);
        }
        catch
        {
            return null;
        }
    }

    internal static string ComputeFingerprint(
        string? operation,
        string? stage,
        string? exceptionType,
        string? code,
        string? nativeCode,
        string? stackSummary)
    {
        string topFrame = string.Empty;
        if (!string.IsNullOrEmpty(stackSummary))
        {
            int nl = stackSummary.IndexOf('\n');
            topFrame = nl >= 0 ? stackSummary[..nl] : stackSummary;
        }
        string raw = $"{operation}|{stage}|{exceptionType}|{code}|{nativeCode}|{topFrame}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..16].ToLowerInvariant();
    }

    internal static Fault Describe(Exception error, string stage, string? subStage = null, string? operationOverride = null)
    {
        var baseError = error.GetBaseException() ?? error;
        string exType = baseError.GetType().Name;
        int tick = exType.IndexOf('`');
        if (tick > 0) exType = exType[..tick];
        string hresult = $"0x{unchecked((uint)baseError.HResult):x8}";

        bool hasWriterDiag = TargetWriterDiagnostics.TryRead(baseError, out var writerDiag);

        string? resolvedSubStage = subStage ?? baseError switch
        {
            SourceInspectionException sie => sie.Stage.ToString(),
            CleanerException ce => ce.Stage.ToString(),
            ExtractionException ee when ee.ArtifactKind.HasValue => ee.ArtifactKind.Value.ToString(),
            _ => hasWriterDiag ? writerDiag.WriterStage : null
        };

        string code = hasWriterDiag
            ? writerDiag.Result switch
            {
                LivePhotoBox.Interop.NativeResult.InvalidArgument => "InvalidArgument",
                LivePhotoBox.Interop.NativeResult.Unsupported => "Unsupported",
                LivePhotoBox.Interop.NativeResult.SourceChanged => "SourceChanged",
                LivePhotoBox.Interop.NativeResult.AuthorityViolation => "AuthorityViolation",
                LivePhotoBox.Interop.NativeResult.InternalError => "InternalError",
                _ => writerDiag.Result.ToString()
            }
            : baseError switch
        {
            SourceInspectionException sie => sie.Category.ToString(),
            ExtractionException ee => ee.Category.ToString(),
            CleanerException ce => ce.Category.ToString(),
            UnauthorizedAccessException => "AccessDenied",
            FileNotFoundException => "FileNotFound",
            DirectoryNotFoundException => "DirectoryNotFound",
            TargetTransportMismatchException => "TargetTransportMismatch",
            TargetValidationException => "TargetValidationFailed",
            IOException io when (io.HResult & 0xffff) is 39 or 112 => "DiskFull",
            IOException io when (io.HResult & 0xffff) is 32 or 33 => "SharingViolation",
            IOException => "IO",
            NotSupportedException => "Unsupported",
            TimeoutException => "Timeout",
            InvalidDataException => "InvalidData",
            RebuiltPipelineNotReadyException => "NativePipelineNotReady",
            _ => exType
        };

        string? nativeCode = null;
        if (baseError is System.ComponentModel.Win32Exception w32)
        {
            nativeCode = $"Win32-{w32.NativeErrorCode}";
        }
        else if (baseError is SourceInspectionException sie)
        {
            nativeCode = sie.Subcode != SourceInspectionSubcode.None
                ? $"Inspect:{sie.Stage}:{sie.Category}:{(Enum.IsDefined(sie.Subcode) ? sie.Subcode.ToString() : $"Code{(uint)sie.Subcode}")}"
                : $"Inspect:{sie.Stage}:{sie.Category}";
        }
        else if (baseError is ExtractionException ee)
        {
            nativeCode = ee.ArtifactKind.HasValue ? $"Extract:{ee.ArtifactKind.Value}:{ee.Category}" : $"Extract:{ee.Category}";
        }
        else if (baseError is CleanerException ce)
        {
            nativeCode = $"Clean:{ce.Stage}:{ce.Category}";
        }
        else if (hasWriterDiag)
        {
            string? token = null;
            if (!string.IsNullOrEmpty(baseError.Message))
            {
                var match = NativeTokenPattern.Match(baseError.Message);
                if (match.Success) token = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            }
            nativeCode = !string.IsNullOrEmpty(token)
                ? $"Writer:{token}:{writerDiag.Result}"
                : $"Writer:{writerDiag.WriterStage}:{writerDiag.Result}";
        }
        else if (!string.IsNullOrEmpty(baseError.Message))
        {
            var match = NativeTokenPattern.Match(baseError.Message);
            if (match.Success) nativeCode = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        }

        string category = hasWriterDiag
            ? writerDiag.Result switch
            {
                LivePhotoBox.Interop.NativeResult.Unsupported => "Unsupported",
                LivePhotoBox.Interop.NativeResult.InvalidArgument => "Inspection",
                LivePhotoBox.Interop.NativeResult.SourceChanged => "Io",
                _ => "Internal"
            }
            : baseError switch
        {
            SourceInspectionException => "Inspection",
            ExtractionException => "Extraction",
            CleanerException => "Cleanup",
            TargetValidationException or InvalidDataException => "Inspection",
            UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException or IOException => "Io",
            NotSupportedException => "Unsupported",
            RebuiltPipelineNotReadyException or DllNotFoundException or EntryPointNotFoundException => "Environment",
            _ => "Internal"
        };

        string? stack = ExtractSanitizedStack(error);
        string? resolvedOp = !string.IsNullOrWhiteSpace(operationOverride)
            ? NormalizeOperation(operationOverride)
            : ActiveOperation;
        string fp = ComputeFingerprint(resolvedOp, stage, exType, code, nativeCode, stack);

        return new Fault(
            Stage: stage,
            Code: code,
            Evidence: nativeCode ?? exType,
            Confidence: "confirmed",
            SubStage: resolvedSubStage,
            Category: category,
            ExceptionType: exType,
            NativeCode: nativeCode,
            HResult: hresult,
            StackSummary: stack,
            Fingerprint: fp);
    }

    internal static Fault DescribeWin32(int error, string stage)
    {
        var code = error switch
        {
            2 or 3 => "FileNotFound",
            5 => "AccessDenied",
            32 or 33 => "SharingViolation",
            39 or 112 => "DiskFull",
            _ => "Win32Error"
        };
        string native = $"Win32-{error}";
        string fp = ComputeFingerprint(ActiveOperation, stage, "Win32Exception", code, native, null);
        return new Fault(
            Stage: stage,
            Code: code,
            Evidence: native,
            Confidence: "confirmed",
            Category: "Io",
            ExceptionType: "Win32Exception",
            NativeCode: native,
            Fingerprint: fp);
    }

    private sealed class Batch : IDisposable
    {
        internal readonly ConcurrentDictionary<Guid, Item> Items = new();
        internal readonly ConcurrentDictionary<string, int> ScanIssues = new(StringComparer.Ordinal);
        internal readonly bool Enabled;
        private readonly Batch? _parent;
        private readonly string _operation;
        internal string Operation => _operation;
        private readonly string _selection;
        private readonly Guid _id = Guid.NewGuid();
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private string? _status;
        private int? _editFeaturesMask;
        private Dictionary<string, object>? _mediaSample;
        private bool _discarded;
        private readonly Dictionary<string, Task<string?>> _cameras = new(StringComparer.OrdinalIgnoreCase);

        internal bool HasRecordedItems => _parent is { Enabled: true } ? _parent.HasRecordedItems : !Items.IsEmpty;

        internal Batch(string operation, bool enabled, string selection)
        {
            _parent = Current.Value;
            _operation = operation;
            _selection = selection;
            Enabled = enabled && _parent?.Enabled != false;
            if (_parent == null) Volatile.Write(ref _lastBatchRecorded, false);
            Current.Value = this;
        }

        internal void DiscardChain()
        {
            _discarded = true;
            _parent?.DiscardChain();
        }

        internal void SetEditFeaturesMask(int mask)
        {
            if (_parent is { Enabled: true })
            {
                _parent.SetEditFeaturesMask(mask);
                return;
            }
            _editFeaturesMask = mask;
        }

        internal void Record(Guid id, Item item)
        {
            if (_parent is { Enabled: true })
            {
                _parent.Record(id, item);
                return;
            }
            if (_operation == "QuickRepair" && string.Equals(item.Operation, "Repair", StringComparison.OrdinalIgnoreCase))
                item = item with { Operation = "QuickRepair" };
            if (item.MediaSample is { Count: > 0 } sample)
                Interlocked.CompareExchange(ref _mediaSample, sample, null);
            Items[id] = item;
        }

        internal void RecordScanIssues(IEnumerable<ScanDiagnostic> diagnostics)
        {
            if (_parent is { Enabled: true })
            {
                _parent.RecordScanIssues(diagnostics);
                return;
            }
            foreach (var d in diagnostics)
            {
                string key = string.IsNullOrWhiteSpace(d.DiagnosticCode) ? d.Stage.ToString() : d.DiagnosticCode.Trim();
                ScanIssues.AddOrUpdate(key, 1, (_, existing) => existing + 1);
            }
        }

        internal void SetStatus(string status)
        {
            if (_parent is { Enabled: true })
            {
                _parent.SetStatus(status);
                return;
            }
            if (status == "PreparationFailed")
                _status = status;
            else if (Items.IsEmpty && status is "NoWork" or "CancelledBeforeWork")
                _status = status;
        }

        internal Task<string?> ReadCameraAsync(string path, CancellationToken token)
        {
            if (_parent is { Enabled: true }) return _parent.ReadCameraAsync(path, token);
            lock (_cameras)
            {
                if (_cameras.TryGetValue(path, out var pending)) return pending;
                if (_cameras.Count >= 128) return Task.FromResult<string?>(null);
                var read = ReadCameraCoreAsync(path, token);
                _cameras.Add(path, read);
                return read;
            }
        }

        private InsightsUpload.ErrorSummary[] BuildErrorSummaries() => Items.Values
            .Where(item => item.Error != null)
            .GroupBy(item => (
                Fingerprint: item.Error!.Fingerprint ?? ComputeFingerprint(item.Operation, item.Error.Stage, item.Error.ExceptionType, item.Error.Code, item.Error.NativeCode, item.Error.StackSummary),
                item.Source,
                item.Target,
                item.Format,
                item.SelectedEncoder,
                item.Camera))
            .Select(group =>
            {
                var first = group.First();
                return new InsightsUpload.ErrorSummary(
                    Error: first.Error! with { Fingerprint = group.Key.Fingerprint },
                    Count: group.Count(),
                    Source: group.Key.Source,
                    Target: group.Key.Target,
                    Format: group.Key.Format,
                    SelectedEncoder: group.Key.SelectedEncoder,
                    FallbackReason: first.FallbackReason,
                    Camera: group.Key.Camera,
                    MediaProfile: first.MediaProfile);
            })
            .ToArray();

        public void Dispose()
        {
            Current.Value = _parent;
            if (!Enabled || _discarded) return;
            if (_parent is { Enabled: true })
            {
                foreach (var item in Items) _parent.Items[item.Key] = item.Value;
                foreach (var issue in ScanIssues) _parent.ScanIssues.AddOrUpdate(issue.Key, issue.Value, (_, cur) => cur + issue.Value);
                return;
            }

            _stopwatch.Stop();
            var countedCameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var activeItems = Items.Values.Where(item =>
                item.Exported != 0 || item.Failed != 0 || item.Cancelled != 0 ||
                item.Images != 0 || item.Videos != 0 || item.Skipped != 0 ||
                item.Unsupported != 0 || item.NotNeeded != 0 || item.Unstarted != 0).ToArray();

            var routes = activeItems
                .GroupBy(item => (item.Operation, item.Target, item.Format, item.Source, item.Camera, item.ActualFormat, item.SelectedEncoder))
                .Select(group =>
                {
                    var durItems = group.Where(i => i.DurationMs > 0).ToArray();
                    int avgMs = durItems.Length > 0 ? (int)Math.Round(durItems.Average(i => i.DurationMs)) : 0;
                    return new Route(
                        Operation: group.Key.Operation,
                        Target: group.Key.Target,
                        Format: group.Key.Format,
                        Exported: group.Sum(i => i.Exported),
                        Failed: group.Sum(i => i.Failed),
                        Cancelled: group.Sum(i => i.Cancelled),
                        Source: group.Key.Source,
                        Images: group.Sum(i => i.Images),
                        Videos: group.Sum(i => i.Videos),
                        Camera: group.Key.Camera,
                        Selection: _selection,
                        ActualFormat: group.Key.ActualFormat,
                        CameraCount: group.Count(i => i.Camera != null && (i.CameraSource == null || countedCameras.Add(i.CameraSource))),
                        Skipped: group.Sum(i => i.Skipped),
                        Unsupported: group.Sum(i => i.Unsupported),
                        NotNeeded: group.Sum(i => i.NotNeeded),
                        Unstarted: group.Sum(i => i.Unstarted),
                        SelectedEncoder: group.Key.SelectedEncoder,
                        AvgDurationMs: avgMs,
                        SucceededItems: group.Count(i => i.Exported > 0 || i.Images > 0 || i.Videos > 0));
                })
                .ToArray();

            var scanMap = ScanIssues.IsEmpty ? null : new Dictionary<string, int>(ScanIssues);
            int succeeded = routes.Sum(r => r.Exported + r.Images + r.Videos);
            int succeededItems = activeItems.Count(i => i.Exported > 0 || i.Images > 0 || i.Videos > 0);
            int failed = routes.Sum(r => r.Failed);
            string resolvedStatus = _status == "PreparationFailed" && succeeded == 0
                ? "PreparationFailed"
                : routes.Length == 0
                    ? _status ?? "NoWork"
                    : failed > 0 ? (succeeded > 0 ? "PartialFailed" : "Failed")
                    : succeeded > 0 ? "Completed"
                    : routes.Any(r => r.Cancelled > 0) ? "Cancelled"
                    : routes.Any(r => r.Unsupported > 0) ? "Unsupported"
                    : routes.Any(r => r.NotNeeded > 0) ? "NotNeeded" : "Skipped";

            var task = new TaskResult(
                Id: _id,
                Completed: DateTimeOffset.Now,
                Operation: _operation,
                Routes: routes,
                Status: resolvedStatus,
                DurationMs: _stopwatch.ElapsedMilliseconds,
                RemuxCount: activeItems.Count(i => i.RemuxUsed),
                ReencodeCount: activeItems.Count(i => i.Reencoded),
                HdrDegradedCount: activeItems.Count(i => i.HdrDegraded),
                HwFallbackCount: activeItems.Count(i => i.HardwareFallback),
                ScanIssues: scanMap,
                TotalItems: activeItems.Count(i => i.Unstarted == 0),
                SucceededItems: succeededItems,
                Selection: _selection,
                EditFeaturesMask: _editFeaturesMask,
                MediaSample: _mediaSample);

            // Only update local offline Home statistics when the task had actual processed routes
            if (routes.Length > 0)
            {
                WithStore(() =>
                {
                    var data = Read();
                    var date = DateOnly.FromDateTime(task.Completed.LocalDateTime);
                    var previous = data.Days.GetValueOrDefault(date) ?? new Totals(0, 0, 0);
                    data.Days[date] = new(previous.Exported + routes.Sum(r => r.SucceededItems > 0 ? r.SucceededItems : r.Exported),
                        previous.Failed + failed, previous.Tasks + 1);
                    foreach (var expired in data.Days.Keys.Where(key => key < date.AddDays(-89)).ToArray())
                        data.Days.Remove(expired);
                    data.Recent.Insert(0, task);
                    if (data.Recent.Count > 5) data.Recent.RemoveRange(5, data.Recent.Count - 5);
                    Directory.CreateDirectory(Root);
                    WriteAtomic(SummaryPath, data);
                });
            }

            if (routes.Length > 0 && InsightsUpload.IsCliSurface)
                InsightsUpload.QueueCliSessionStartIfNeeded();

            InsightsUpload.QueueTask(task, BuildErrorSummaries());
            Volatile.Write(ref _lastBatchRecorded, true);

            if (routes.Length > 0)
            {
                try { Changed?.Invoke(); }
                catch (Exception error) { LogService.Warn($"Local statistics refresh failed ({error.GetType().Name})."); }
            }
        }
    }

    internal static Summary GetSummary(int days)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var data = new Data(new(), new());
        WithStore(() => data = Read());
        var trend = Enumerable.Range(0, days).Select(index => today.AddDays(index - days + 1))
            .Select(date =>
            {
                var totals = data.Days.GetValueOrDefault(date) ?? new Totals(0, 0, 0);
                return new Day(date, totals.Exported, totals.Failed, totals.Tasks);
            }).ToArray();
        return new(trend, data.Recent.Where(task => DateOnly.FromDateTime(task.Completed.LocalDateTime) >= trend[0].Date).ToArray());
    }

    internal static void WriteAtomic<T>(string path, T content, JsonSerializerOptions? options = null)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(stream, content, options);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private static Data Read()
    {
        if (!File.Exists(SummaryPath)) return new(new(), new());
        try { return JsonSerializer.Deserialize<Data>(File.ReadAllBytes(SummaryPath)) ?? new(new(), new()); }
        catch (JsonException) { return new(new(), new()); }
    }

    internal static void WithStore(Action action)
    {
        bool taken = false;
        try
        {
            try { taken = FileLock.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { taken = true; }
            if (taken) action();
            else LogService.Warn("Local insights mutex timed out after 5s; operation skipped.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            LogService.Warn($"Local statistics storage failed ({error.GetType().Name}).");
        }
        finally { if (taken) FileLock.ReleaseMutex(); }
    }
}
