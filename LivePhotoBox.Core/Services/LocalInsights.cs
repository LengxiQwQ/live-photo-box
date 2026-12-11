using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;

namespace LivePhotoBox.Services;

internal static class LocalInsights
{
    internal sealed record Route(string Operation, string? Target, string? Format,
        int Exported, int Failed, int Cancelled, string? Source = null, int Images = 0, int Videos = 0,
        string? Camera = null, string? Selection = null, string? ActualFormat = null, int CameraCount = 0,
        int Skipped = 0, int Unsupported = 0, int NotNeeded = 0, int Unstarted = 0);
    internal sealed record TaskResult(Guid Id, DateTimeOffset Completed, string Operation, Route[] Routes,
        string? Status = null);
    internal sealed record Item(string Operation, string? Target, string? Format, int Exported,
        int Failed, int Cancelled, Fault? Error = null, string? Source = null, int Images = 0, int Videos = 0,
        string? Camera = null, string? ActualFormat = null, bool? ExportCompleted = null, string? CameraSource = null,
        int Skipped = 0, int Unsupported = 0, int NotNeeded = 0, int Unstarted = 0);
    internal sealed record Fault(string Stage, string Code, string Evidence, string Confidence,
        string? SourceState = null, string? CleanupState = null);
    internal sealed record Day(DateOnly Date, int Exported, int Failed, int Tasks);
    internal sealed record Summary(Day[] Days, TaskResult[] Recent);
    private sealed record Totals(int Exported, int Failed, int Tasks);
    private sealed record Data(Dictionary<DateOnly, Totals> Days, List<TaskResult> Recent);

    private static readonly AsyncLocal<Batch?> Current = new();
    internal static readonly string Root = Environment.GetEnvironmentVariable("LPB_INSIGHTS_DIRECTORY") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LivePhotoBox", "Insights");
    private static readonly string SummaryPath = Path.Combine(Root, "summary.json");
    private static readonly Mutex FileLock = new(false, @"Local\LivePhotoBox.Insights." +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Root)))[..24]);
    internal static event Action? Changed;

    internal static IDisposable Begin(string operation, bool enabled = true, string selection = "Unknown") =>
        new Batch(operation, enabled, selection);

    internal static void Record(ProductOperationOutcome result)
    {
        if (Current.Value is not { Enabled: true } batch) return;
        bool recovered = result.PreparationExecution?.Videos.Any(video => video.HardwareFallbackOccurred) == true;
        var diagnostic = result.Diagnostic;
        bool failed = result.Status == ProductOperationStatus.Failed;
        bool unsupported = result.Status == ProductOperationStatus.Unsupported;
        Fault? fault = failed || unsupported
            ? diagnostic.InsightsFault is { Confidence: "confirmed" } known ? known :
              new(diagnostic.Stage.ToString(), diagnostic.Category.ToString(),
                (diagnostic.ConversionCategory?.ToString() ?? diagnostic.InspectionCategory?.ToString()
                    ?? diagnostic.CleanerCategory?.ToString() ?? diagnostic.Category.ToString()),
                "unknown")
            : recovered ? new("VideoConversion", "HardwareFallback", "HardwareFallbackOccurred", "confirmed") : null;
        bool completed = result.HasUsableOutputs;
        bool live = completed && result.CompletionKind == ProductCompletionKind.TargetCompleted &&
            result.RequestedSelection.TargetProtocol.HasValue;
        batch.Record(result.OperationId, new(result.Operation.ToString(), result.RequestedSelection.TargetProtocol?.ToString(),
            result.RequestedSelection.OutputFormat?.ToString() ?? result.RequestedSelection.SplitFormat?.ToString(),
            completed && live ? 1 : 0, failed ? 1 : 0,
            result.Status == ProductOperationStatus.Cancelled ? 1 : 0, fault, result.SourceProtocol?.ToString(),
            completed && !live ? result.CommittedOutputs.Count(item => item.Role == "PrimaryImage") : 0,
            completed && !live ? result.CommittedOutputs.Count(item => item.Role == "MotionVideo") : 0,
            Camera: result.InsightsCamera,
            ActualFormat: completed ? ActualFormat(result.CommittedOutputs.Select(item => item.Path)) : null,
            CameraSource: result.InsightsCamera != null ? result.Inputs.FirstOrDefault(IsPhoto) : null,
            Unsupported: unsupported ? 1 : 0));
    }

    internal static void RecordItem(Item item)
    {
        if (Current.Value is { Enabled: true } batch) batch.Record(Guid.NewGuid(), item);
    }

    internal static void RecordFailure(Fault fault)
    {
        if (Current.Value is { Enabled: true } batch)
            RecordItem(new(batch.Operation, null, null, 0, 1, 0, fault));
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
            _ => "Other"
        }).Distinct().Order(StringComparer.Ordinal).ToArray();
        return formats.Length == 0 ? null : string.Join("-", formats);
    }

    internal static string? CameraCode(string? raw) => raw?.Trim() switch
    {
        "iPhone 13" => "iPhone13",
        "iPhone 14" => "iPhone14",
        "iPhone 15" => "iPhone15",
        "iPhone 15 Pro" => "iPhone15Pro",
        "iPhone 16" => "iPhone16",
        "iPhone 16 Pro" => "iPhone16Pro",
        "iPhone 17" => "iPhone17",
        "iPhone 17 Pro" => "iPhone17Pro",
        "vivo X300" => "VivoX300",
        "vivo X300 Pro" => "VivoX300Pro",
        null or "" => null,
        _ => "Unknown"
    };

    private static bool IsPhoto(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".heic" or ".heif";

    internal static Task<string?> ReadCameraAsync(string? path, CancellationToken token)
    {
        if (path == null || !IsPhoto(path) || token.IsCancellationRequested ||
            Current.Value is not { Enabled: true } batch ||
            InsightsUpload.ReadPreferences() is not { Usage: true, Camera: true })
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
            return CameraCode(metadata?.Fields.GetValueOrDefault(PhotoField.CameraModel));
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            LogService.Warn($"Camera code could not be read ({error.GetType().Name}).");
            return null;
        }
    }

    internal static Fault Describe(Exception error, string stage)
    {
        var category = error switch
        {
            UnauthorizedAccessException => "AccessDenied",
            FileNotFoundException => "FileNotFound",
            IOException io when (io.HResult & 0xffff) is 39 or 112 => "DiskFull",
            IOException => "IO",
            NotSupportedException => "Unsupported",
            _ => "Internal"
        };
        return new(stage, category, category,
            category is "AccessDenied" or "FileNotFound" or "DiskFull" ? "confirmed" : "unknown");
    }

    internal static Fault DescribeWin32(int error, string stage)
    {
        var code = error switch
        {
            2 or 3 => "FileNotFound",
            5 => "AccessDenied",
            39 or 112 => "DiskFull",
            _ => "SourceReadFailed"
        };
        return new(stage, code, $"Win32-{error}", code == "SourceReadFailed" ? "unknown" : "confirmed");
    }

    private sealed class Batch : IDisposable
    {
        internal readonly ConcurrentDictionary<Guid, Item> Items = new();
        internal readonly bool Enabled;
        private readonly Batch? _parent;
        private readonly string _operation;
        internal string Operation => _operation;
        private readonly string _selection;
        private readonly Guid _id = Guid.NewGuid();
        private string? _status;
        private readonly Dictionary<string, Task<string?>> _cameras = new(StringComparer.OrdinalIgnoreCase);

        internal Batch(string operation, bool enabled, string selection)
        {
            _parent = Current.Value;
            _operation = operation;
            _selection = selection;
            Enabled = enabled && _parent?.Enabled != false;
            Current.Value = this;
        }

        internal void Record(Guid id, Item item)
        {
            if (_parent is { Enabled: true })
            {
                _parent.Record(id, item);
                return;
            }
            Items[id] = item;
            if (item.Error != null)
                InsightsUpload.StageDiagnostics(_id, _operation, ErrorCounts);
        }

        internal void SetStatus(string status)
        {
            if (Items.IsEmpty && status is "NoWork" or "PreparationFailed" or "CancelledBeforeWork")
                _status = status;
        }

        internal Task<string?> ReadCameraAsync(string path, CancellationToken token)
        {
            if (_parent is { Enabled: true }) return _parent.ReadCameraAsync(path, token);
            lock (_cameras)
            {
                if (_cameras.TryGetValue(path, out var pending)) return pending;
                if (_cameras.Count >= 16) return Task.FromResult<string?>(null);
                var read = ReadCameraCoreAsync(path, token);
                _cameras.Add(path, read);
                return read;
            }
        }

        private InsightsUpload.ErrorCount[] ErrorCounts() => Items.Values.Where(item => item.Error != null)
            .GroupBy(item => (Error: item.Error!, item.Source, item.Target,
                ExportCompleted: item.ExportCompleted ?? (item.Exported != 0 || item.Images != 0 || item.Videos != 0)))
            .Select(group => new InsightsUpload.ErrorCount(group.Key.Error, group.Count(), group.Key.Source,
                group.Key.Target, group.Key.ExportCompleted)).ToArray();

        public void Dispose()
        {
            Current.Value = _parent;
            if (!Enabled) return;
            if (_parent is { Enabled: true })
            {
                foreach (var item in Items) _parent.Items[item.Key] = item.Value;
                return;
            }

            var countedCameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var routes = Items.Values.Where(item => item.Exported != 0 || item.Failed != 0 ||
                    item.Cancelled != 0 || item.Images != 0 || item.Videos != 0 || item.Skipped != 0 ||
                    item.Unsupported != 0 || item.NotNeeded != 0 || item.Unstarted != 0)
                .GroupBy(item => (item.Operation, item.Target, item.Format, item.Source, item.Camera, item.ActualFormat))
                .Select(group => new Route(group.Key.Operation, group.Key.Target, group.Key.Format,
                    group.Sum(item => item.Exported), group.Sum(item => item.Failed), group.Sum(item => item.Cancelled),
                    group.Key.Source, group.Sum(item => item.Images), group.Sum(item => item.Videos), group.Key.Camera,
                    _selection, group.Key.ActualFormat, group.Count(item => item.Camera != null &&
                        (item.CameraSource == null || countedCameras.Add(item.CameraSource))),
                    group.Sum(item => item.Skipped), group.Sum(item => item.Unsupported),
                    group.Sum(item => item.NotNeeded), group.Sum(item => item.Unstarted)))
                .ToArray();
            var task = new TaskResult(_id, DateTimeOffset.Now, _operation, routes,
                routes.Length == 0 ? _status ?? "NoWork" : null);
            WithStore(() =>
            {
                var data = Read();
                var date = DateOnly.FromDateTime(task.Completed.LocalDateTime);
                var previous = data.Days.GetValueOrDefault(date) ?? new Totals(0, 0, 0);
                data.Days[date] = new(previous.Exported + routes.Sum(route => route.Exported),
                    previous.Failed + routes.Sum(route => route.Failed), previous.Tasks + 1);
                foreach (var expired in data.Days.Keys.Where(key => key < date.AddDays(-89)).ToArray())
                    data.Days.Remove(expired);
                data.Recent.Insert(0, task);
                if (data.Recent.Count > 5) data.Recent.RemoveRange(5, data.Recent.Count - 5);
                Directory.CreateDirectory(Root);
                WriteAtomic(SummaryPath, data);
            });
            InsightsUpload.Queue(task, ErrorCounts());
            try { Changed?.Invoke(); }
            catch (Exception error) { LogService.Warn($"Local statistics refresh failed ({error.GetType().Name})."); }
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

    internal static void WriteAtomic<T>(string path, T content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(stream, content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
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
            try { taken = FileLock.WaitOne(TimeSpan.FromSeconds(1)); }
            catch (AbandonedMutexException) { taken = true; }
            if (taken) action();
            else LogService.Warn("Local statistics file was busy.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            LogService.Warn($"Local statistics storage failed ({error.GetType().Name}).");
        }
        finally { if (taken) FileLock.ReleaseMutex(); }
    }
}
