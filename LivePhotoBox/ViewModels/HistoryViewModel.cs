/*
 * HistoryViewModel.cs
 *
 * HistoryPage（历史记录页面）的视图模型，扫描并展示实况照片及历史操作记录。
 *
 *   - 扫描文件夹中的图片文件，解析 XMP 元数据检测实况照片
 *   - 识别 LivePhotoBox 的历史操作记录（合并/拆分/修复）
 *   - 以列表形式展示检测结果
 */

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Media.Models;

namespace LivePhotoBox.ViewModels
{
    public partial class HistoryViewModel : ViewModelBase
    {
        // Disk-backed terminal outcomes are independent of the XMP inspection below.
        public ObservableCollection<ProductHistoryCard> ProductOperations { get; } = new();

        [ObservableProperty]
        private string _productHistoryStatus = string.Empty;

        [RelayCommand]
        public void RefreshProductHistory()
        {
            ProductOperations.Clear();
            foreach (var outcome in LogService.ReadProductOutcomes())
                ProductOperations.Add(ProductHistoryCard.From(outcome));
            ProductHistoryStatus = ProductOperations.Count == 0
                ? ResourceService.GetString("ProductHistory_Empty")
                : ResourceService.Format("ProductHistory_Count", ProductOperations.Count);
        }

        // ── Protocol XMP namespaces ────────────────────────────────────────
        private static readonly XNamespace RdfNs   = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        private static readonly XNamespace DcNs    = "http://purl.org/dc/elements/1.1/";
        private static readonly XNamespace GCamera = "http://ns.google.com/photos/1.0/camera/";
        private static readonly XNamespace Container = "http://ns.google.com/photos/1.0/container/";
        private static readonly XNamespace OpCamera = "http://ns.oplus.com/photos/1.0/camera/";
        private static readonly XNamespace LivePhotoBoxNs = "https://github.com/LengxiQwQ/live-photo-box";
        private static readonly XNamespace VCamera = "http://ns.vivo.com/photos/1.0/camera/";

        // ── Observable properties ──────────────────────────────────────────

        // 用户选择的待扫描文件夹路径。
        [ObservableProperty]
        private string _selectedFolder = string.Empty;

        // 是否正在扫描中。
        [ObservableProperty]
        private bool _isScanning;

        // 扫描完成后是否有检测结果。
        [ObservableProperty]
        private bool _hasResults;

        // 当前状态文本（扫描中/完成/无结果等）。
        [ObservableProperty]
        private string _statusText = string.Empty;

        // 扫描到的总文件数。
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(SummaryStatsText))]
        private int _totalFiles;

        // 检测到的实况照片数。
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(SummaryStatsText))]
        private int _livePhotoCount;

        // 检测到的 LivePhotoBox 生成文件数。
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(SummaryStatsText))]
        private int _livePhotoBoxCount;

        // 扫描完成后的汇总文本行（如"共 100 个文件  •  实况照片 50  •  已标记 30"）。
        public string SummaryStatsText
        {
            get
            {
                string files = ResourceService.GetString("History_TotalLabel");
                string live = ResourceService.GetString("History_LivePhotoLabel");
                string marked = ResourceService.GetString("History_MarkedLabel");
                return $"{files} {TotalFiles}  •  {live} {LivePhotoCount}  •  {marked} {LivePhotoBoxCount}";
            }
        }

        // 扫描结果的文件历史信息列表。
        public ObservableCollection<FileHistoryInfo> Files { get; } = new();

        // <inheritdoc/>
        public override string? PageStatusTag => null;

        // ── Commands ───────────────────────────────────────────────────────

        // 扫描所选文件夹中所有图片的实况照片历史记录。
        [RelayCommand]
        private async Task ScanFolderAsync()
        {
            if (string.IsNullOrWhiteSpace(SelectedFolder) || !Directory.Exists(SelectedFolder))
                return;

            IsScanning = true;
            HasResults = false;
            Files.Clear();
            StatusText = ResourceService.GetString("History_Scanning");
            TotalFiles = 0;
            LivePhotoCount = 0;
            LivePhotoBoxCount = 0;

            try
            {
                // Find all image files
                var imageFiles = Directory.EnumerateFiles(SelectedFolder, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => IsSupportedImage(f))
                    .OrderBy(f => f)
                    .ToList();

                TotalFiles = imageFiles.Count;

                if (TotalFiles == 0)
                {
                    StatusText = ResourceService.GetString("History_NoImages");
                    return;
                }

                int processed = 0;
                var collected = new List<FileHistoryInfo>();
                int liveCount = 0;
                int lpbCount = 0;

                // Process files with limited parallelism (4 at a time)
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = CancellationToken.None,
                };

                await Parallel.ForEachAsync(imageFiles, parallelOptions, async (file, ct) =>
                {
                    try
                    {
                        var history = await AnalyzeFileAsync(file, ct);
                        if (history != null)
                        {
                            lock (collected)
                            {
                                collected.Add(history);
                                if (history.IsLivePhoto) liveCount++;
                                if (history.IsLivePhotoBoxGenerated) lpbCount++;
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        LogService.History($"Error scanning {Path.GetFileName(file)}: {ex.Message}", Models.LogLevel.Warning);
                    }

                    int done = Interlocked.Increment(ref processed);
                    if (done % 5 == 0 || done == TotalFiles)
                    {
                        // Update status text occasionally
                        App.MainWindow?.DispatcherQueue.TryEnqueue(() =>
                        {
                            StatusText = ResourceService.Format("History_ScanProgress", done, TotalFiles);
                        });
                    }
                });

                // Sort files by file name for consistent display on UI thread
                collected.Sort((a, b) => StringComparer.CurrentCulture.Compare(a.FileName, b.FileName));
                foreach (var f in collected) Files.Add(f);
                LivePhotoCount = liveCount;
                LivePhotoBoxCount = lpbCount;
                HasResults = Files.Count > 0;

                if (Files.Count == 0)
                {
                    StatusText = ResourceService.GetString("History_NoLivePhotos");
                }
                else
                {
                    StatusText = ResourceService.Format("History_ScanComplete",
                        Files.Count, LivePhotoCount, LivePhotoBoxCount);
                }
            }
            finally
            {
                IsScanning = false;
            }
        }

        // ── File analysis ──────────────────────────────────────────────────

        // 扫描文件头部 256 KB 提取 XMP 元数据，解析并返回文件历史信息。
        // 如果文件不包含实况照片或 LivePhotoBox 相关元数据，返回 null。
        private async Task<FileHistoryInfo?> AnalyzeFileAsync(string filePath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string xmpXml = await Task.Run(() => ExtractXmpXml(filePath), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(xmpXml))
            {
                // No XMP at all — not a Live Photo
                return null;
            }

            // 2. Parse XMP
            var info = ParseXmp(xmpXml, filePath);
            return info;
        }

        private static string ExtractXmpXml(string filePath)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                int probeLength = (int)Math.Min(fs.Length, 256 * 1024);
                byte[] buffer = new byte[probeLength];
                int bytesRead = fs.Read(buffer, 0, probeLength);
                string text = Encoding.UTF8.GetString(buffer, 0, bytesRead);

                int start = text.IndexOf("<x:xmpmeta", StringComparison.OrdinalIgnoreCase);
                if (start >= 0)
                {
                    int end = text.IndexOf("</x:xmpmeta>", start, StringComparison.OrdinalIgnoreCase);
                    if (end > start)
                        return text.Substring(start, end + "</x:xmpmeta>".Length - start);
                }

                int rdfStart = text.IndexOf("<rdf:RDF", StringComparison.OrdinalIgnoreCase);
                if (rdfStart >= 0)
                {
                    int rdfEnd = text.IndexOf("</rdf:RDF>", rdfStart, StringComparison.OrdinalIgnoreCase);
                    if (rdfEnd > rdfStart)
                        return text.Substring(rdfStart, rdfEnd + "</rdf:RDF>".Length - rdfStart);
                }
            }
            catch { }
            return string.Empty;
        }

        // 解析 XMP XML，提取实况照片协议信息（Google MicroVideo、MotionPhoto、OPPO）
        // 以及 LivePhotoBox 的历史操作记录（合并/拆分/修复）。
        private FileHistoryInfo? ParseXmp(string xmpXml, string filePath)
        {
            // ── Sanitize exiftool output ──────────────────────────────
            // exiftool -b outputs the raw XMP including the xpacket wrapper and
            // possible trailing padding bytes. Strip everything after the closing
            // xpacket tag so XDocument.Parse doesn't choke on binary garbage.
            // Also strip any invalid XML characters (control chars except \t\r\n).

            // 1. Strip trailing junk after <?xpacket end=...>
            int xpacketEnd = xmpXml.LastIndexOf("<?xpacket end=", StringComparison.Ordinal);
            if (xpacketEnd >= 0)
            {
                int closeTag = xmpXml.IndexOf('>', xpacketEnd);
                if (closeTag >= 0)
                {
                    xmpXml = xmpXml[..(closeTag + 1)];
                }
            }

            // 2. Remove any XML-invalid control characters (except \t \r \n)
            //    that might survive inside the xpacket wrapper.
            var cleaned = new StringBuilder(xmpXml.Length);
            foreach (char c in xmpXml)
            {
                if (c == '\t' || c == '\r' || c == '\n' || c >= ' ')
                    cleaned.Append(c);
            }
            xmpXml = cleaned.ToString();

            XDocument doc;
            try
            {
                doc = XDocument.Parse(xmpXml);
            }
            catch
            {
                // Fallback: try to parse just the <rdf:RDF>…</rdf:RDF> portion
                try
                {
                    int rdfStart = xmpXml.IndexOf("<rdf:RDF", StringComparison.Ordinal);
                    int rdfEnd = xmpXml.LastIndexOf("</rdf:RDF>", StringComparison.Ordinal);
                    if (rdfStart >= 0 && rdfEnd > rdfStart)
                    {
                        doc = XDocument.Parse(xmpXml[rdfStart..(rdfEnd + "</rdf:RDF>".Length)]);
                    }
                    else
                    {
                        return null;
                    }
                }
                catch
                {
                    return null;
                }
            }

            // Find the rdf:Description element
            var desc = doc.Descendants(RdfNs + "Description").FirstOrDefault();
            if (desc == null)
            {
                // XMP but no Description — not a useful live photo
                return null;
            }

            var info = new FileHistoryInfo { FilePath = filePath };

            // ── Detect LivePhotoBox generation ─────────────────────────
            var lpbAction = GetAttributeValue(desc, LivePhotoBoxNs, "Action");
            if (lpbAction != null)
            {
                info.IsLivePhotoBoxGenerated = true;
                info.MergeProtocol = GetAttributeValue(desc, LivePhotoBoxNs, "Protocol") ?? string.Empty;
                info.MergeVersion  = GetAttributeValue(desc, LivePhotoBoxNs, "Version")  ?? string.Empty;
            }

            // Parse dc:subject entries (Split / Repair history)
            var subjectEl = desc.Element(DcNs + "subject");
            if (subjectEl != null)
            {
                foreach (var li in subjectEl.Descendants(RdfNs + "li"))
                {
                    var entry = ParseHistorySubject(li.Value);
                    if (entry != null) info.Entries.Add(entry);
                }
            }

            // ── Detect protocol type from known XMP tags (priority order) ──
            // 优先级：OPPO > vivo > MicroVideo(V1) > MotionPhoto(V2)
            // 小米直接使用 Google V2 协议，MiCamera 字段为相机数据非实况识别字段
            // Fusion 由 LivePhotoBox 命名空间识别（info.IsLivePhotoBoxGenerated）
            bool hasMicroVideo = GetAttributeValue(desc, GCamera, "MicroVideo") == "1" ||
                                 GetAttributeValue(desc, GCamera, "MicroVideoVersion") != null;
            bool hasMotionPhoto = GetAttributeValue(desc, GCamera, "MotionPhoto") == "1" ||
                                  GetAttributeValue(desc, GCamera, "MotionPhotoVersion") != null;
            bool hasOppo = GetAttributeValue(desc, OpCamera, "OLivePhotoVersion") != null ||
                           GetAttributeValue(desc, OpCamera, "MotionPhotoOwner") != null;
            bool hasVivo = GetAttributeValue(desc, VCamera, "VMotionPhotoVersion") != null;

            info.IsLivePhoto = hasMicroVideo || hasMotionPhoto || hasOppo || hasVivo;

            if (hasOppo)
                info.DetectedProtocol = ResourceService.GetString("History_Protocol_OPPO");
            else if (hasVivo)
                info.DetectedProtocol = ResourceService.GetString("History_Protocol_Vivo");
            else if (hasMicroVideo)
                info.DetectedProtocol = ResourceService.GetString("History_Protocol_MicroVideoV1");
            else if (hasMotionPhoto)
                info.DetectedProtocol = ResourceService.GetString("History_Protocol_MotionPhotoV2");

            // ── Add Merge entry if LivePhotoBox generated ──────────────
            if (info.IsLivePhotoBoxGenerated && info.Entries.All(e => e.Action != "Merge"))
            {
                var comboEntry = new HistoryEntry
                {
                    Action = "Merge",
                    Version = info.MergeVersion,
                    Description = ResourceService.Format("History_MergeDesc", info.MergeProtocol),
                };

                // If no Split/Repair entries have timestamps, Merge has none either
                // Insert at beginning since Merge happens first
                info.Entries.Insert(0, comboEntry);
            }

            // ── Sort all entries chronologically ───────────────────────
            var sorted = info.Entries
                .OrderBy(e => e.Timestamp ?? DateTime.MinValue)
                .ThenBy(e => e.Action == "Merge" ? 0 : 1) // Merge first if same timestamp
                .ToList();
            info.Entries.Clear();
            foreach (var e in sorted) info.Entries.Add(e);

            // ── Build summary ──────────────────────────────────────────
            if (!info.IsLivePhoto && !info.IsLivePhotoBoxGenerated)
                return null; // Not a live photo at all — skip

            if (info.IsLivePhotoBoxGenerated)
                info.Summary = info.Entries.Count > 1
                    ? ResourceService.Format("History_Summary_Generated", info.Entries.Count)
                    : ResourceService.GetString("History_Summary_MergeOnly");
            else if (info.IsLivePhoto)
                info.Summary = ResourceService.GetString("History_Summary_LivePhoto");

            return info;
        }

        // Parse a dc:subject entry like "LivePhotoBox:Split@2026-06-25T14:30:22@v1.2.0@Format=JPEG+MP4"
        private static HistoryEntry? ParseHistorySubject(string subject)
        {
            if (string.IsNullOrWhiteSpace(subject))
                return null;

            // Expected format:
            //   LivePhotoBox:Split@{timestamp}@v{version}@{details}
            //   LivePhotoBox:Repair@{timestamp}@v{version}@{details}
            const string prefix = "LivePhotoBox:";
            if (!subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            string body = subject[prefix.Length..]; // e.g. "Split@2026-06-25T14:30:22@v1.2.0@Format=..."

            var parts = body.Split('@');
            if (parts.Length < 2) return null;

            string action = parts[0]; // "Split" or "Repair"

            var entry = new HistoryEntry
            {
                Action = action switch
                {
                    "Split"  => "Split",
                    "Repair" => "Repair",
                    _ => action,
                },
            };

            // Parse timestamp (part[1])
            if (parts.Length > 1 && DateTime.TryParse(parts[1], out var ts))
                entry.Timestamp = ts;

            // Parse version (e.g. "v1.2.0" in parts[2])
            if (parts.Length > 2 && parts[2].StartsWith("v", StringComparison.OrdinalIgnoreCase))
                entry.Version = parts[2][1..]; // strip "v" prefix

            // Parse details (parts[3], e.g. "Format=JPEG+MP4" or "Fix=Rotation+Thumbnail")
            if (parts.Length > 3)
            {
                string details = parts[3];
                int eqIdx = details.IndexOf('=');
                if (eqIdx >= 0)
                {
                    string value = details[(eqIdx + 1)..];
                    // Humanize the value
                    if (details.StartsWith("Format=", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Description = ResourceService.Format(
                            "History_FormatDesc",
                            value.Replace("+", " + "));
                    }
                    else if (details.StartsWith("Fix=", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Description = ResourceService.Format(
                            "History_FixDesc",
                            value.Replace("+", " + "));
                    }
                    else
                    {
                        entry.Description = value.Replace("+", " + ");
                    }
                }
                else
                {
                    entry.Description = details;
                }
            }

            return entry;
        }

        // ── Helpers ───────────────────────────────────────────────────────

        // 获取 XML 元素的指定命名空间属性值。
        private static string? GetAttributeValue(XElement element, XNamespace ns, string localName)
        {
            var attr = element.Attribute(ns + localName);
            return attr?.Value;
        }

        // 判断文件是否为支持的图片格式（jpg/jpeg/heic/heif）。
        private static bool IsSupportedImage(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext is ".jpg" or ".jpeg" or ".heic" or ".heif";
        }
    }
}

// String-only view data keeps the internal operation DTO out of the public UI API.
namespace LivePhotoBox.ViewModels
{
public sealed record ProductHistoryCard(string Title, string Summary, string Outputs, string Evidence)
{
    internal static ProductHistoryCard From(ProductOperationOutcome outcome)
    {
        string status = outcome.Status switch
        {
            ProductOperationStatus.Success => ResourceService.GetString("ProductOutcome_Success"),
            ProductOperationStatus.Warning => ResourceService.GetString("ProductOutcome_Warning"),
            ProductOperationStatus.Unsupported => ResourceService.GetString("ProductOutcome_Unsupported"),
            ProductOperationStatus.Cancelled => ResourceService.GetString("ProductOutcome_Cancelled"),
            _ => ResourceService.GetString("ProductOutcome_Failed")
        };
        string kind = ResourceService.GetString(outcome.Operation == ProductOperationKind.Split ? "ProductHistory_Split" : "ProductHistory_Merge");
        string title = $"{outcome.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {kind} · {status}";
        string selection = ResourceService.Format("ProductHistory_Selection", outcome.RequestedSelection.TargetProtocol?.ToString() ?? "—",
            outcome.RequestedSelection.OutputFormat?.ToString() ?? outcome.RequestedSelection.SplitFormat?.ToString() ?? ResourceService.GetString("ProductHistory_Default"));
        string summary = ResourceService.Format("ProductHistory_Summary", selection, string.Join("; ", outcome.Inputs), outcome.Diagnostic.Stage, outcome.Diagnostic.Category, outcome.Diagnostic.Message);
        if (outcome.SourcePostProcessing is { } after)
            summary += $"\n{ResourceService.GetString("ProductOutcome_SourceAction")}: {after.Action}/{after.Status}; {after.Destination}; {after.Reason}";
        string outputs = outcome.CommittedOutputs.Count == 0 ? ResourceService.GetString("ProductHistory_NoOutput")
            : ResourceService.GetString("ProductHistory_Outputs") + "\n" + string.Join("\n", outcome.CommittedOutputs.Select(x => $"{x.Role}: {x.Path}"));
        var evidence = new StringBuilder(ResourceService.GetString("ProductHistory_HistoricalScope"));
        if (outcome.PreparationExecution?.Image is { } image)
            evidence.Append('\n').Append(ResourceService.Format("ProductHistory_Image", Describe(image.Truth)));
        if (outcome.PreparationExecution is { } preparation)
            foreach (var video in preparation.Videos)
                evidence.Append('\n').Append(ResourceService.Format("ProductHistory_Video", Describe(video.Truth),
                    string.IsNullOrWhiteSpace(video.SelectedEncoder) ? "Unknown" : video.SelectedEncoder));
        if (outcome.PreparationExecution == null)
            evidence.Append('\n').Append(ResourceService.GetString("ProductOutcome_BackendUnknown"));
        return new(title, summary, outputs, evidence.ToString());
    }

    private static string Describe(ConversionExecutionTruth truth) =>
        ResourceService.Format("ProductHistory_Execution", truth.ActualOperationKind, truth.BackendName, truth.BackendVersion, truth.HardwareMode,
            truth.FallbackOccurred, truth.FallbackReason ?? string.Empty, truth.FailureStage, truth.FailureCategory,
            truth.Pixel, truth.Metadata, truth.ColorIcc, truth.HdrGainMap, truth.Auxiliary, truth.Audio, truth.Timing, truth.Orientation);
}
}
