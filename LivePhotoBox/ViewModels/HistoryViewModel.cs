using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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

namespace LivePhotoBox.ViewModels;

public sealed partial class HistoryViewModel : ObservableObject
{
    private static readonly XNamespace RdfNs = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace GCamera = "http://ns.google.com/photos/1.0/camera/";
    private static readonly XNamespace OpCamera = "http://ns.oplus.com/photos/1.0/camera/";
    private static readonly XNamespace LivePhotoBoxNs = "https://github.com/LengxiQwQ/live-photo-box";
    private static readonly XNamespace VCamera = "http://ns.vivo.com/photos/1.0/camera/";

    private CancellationTokenSource? _scanCts;
    private long _refreshGeneration;

    [ObservableProperty]
    private ObservableCollection<ProductHistoryCard> _productOperations = new();

    [ObservableProperty]
    private ObservableCollection<FileHistoryInfo> _files = new();

    [ObservableProperty]
    private string _productHistoryStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedFolder))]
    [NotifyPropertyChangedFor(nameof(SelectedFolderDisplay))]
    private string _selectedFolder = string.Empty;

    public bool HasSelectedFolder => !string.IsNullOrWhiteSpace(SelectedFolder);

    public string SelectedFolderDisplay =>
        string.IsNullOrWhiteSpace(SelectedFolder)
            ? ResourceService.GetString("History_NoFolderSelected.Text")
            : SelectedFolder;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanScan))]
    private bool _isScanning;

    public bool CanScan => !IsScanning && !string.IsNullOrWhiteSpace(SelectedFolder);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyStatusDetail))]
    private bool _hasResults;

    public bool ShowEmptyState => !HasResults && !IsScanning;
    public bool ShowEmptyStatusDetail => ShowEmptyState && !string.IsNullOrWhiteSpace(StatusText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyStatusDetail))]
    private string _statusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryStatsText))]
    private int _totalFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryStatsText))]
    private int _livePhotoCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SummaryStatsText))]
    private int _livePhotoBoxCount;

    public string SummaryStatsText
    {
        get
        {
            string files = ResourceService.GetString("History_TotalLabel");
            string live = ResourceService.GetString("History_LivePhotoLabel");
            string marked = ResourceService.GetString("History_MarkedLabel");
            return $"{files} {TotalFiles}  |  {live} {LivePhotoCount}  |  {marked} {LivePhotoBoxCount}";
        }
    }

    public HistoryViewModel()
    {
        RefreshProductHistory();
        LocalizationService.Instance.LanguageChanged += (_, _) =>
        {
            RefreshProductHistory();
            OnPropertyChanged(nameof(SelectedFolderDisplay));
            OnPropertyChanged(nameof(SummaryStatsText));
        };
    }

    partial void OnSelectedFolderChanged(string value)
    {
        OnPropertyChanged(nameof(CanScan));
        ScanFolderCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsScanningChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowEmptyStatusDetail));
        ScanFolderCommand.NotifyCanExecuteChanged();
        CancelScanCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public void RefreshProductHistory()
    {
        long gen = Interlocked.Increment(ref _refreshGeneration);
        _ = RefreshProductHistoryCoreAsync(gen);
    }

    private async Task RefreshProductHistoryCoreAsync(long gen)
    {
        List<ProductHistoryCard> cards;
        try
        {
            cards = await Task.Run(() =>
                LogService.ReadProductOutcomes()
                    .Select(ProductHistoryCard.From)
                    .ToList()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogService.History($"Error refreshing product history: {ex.Message}", LogLevel.Warning);
            return;
        }

        if (gen != Volatile.Read(ref _refreshGeneration))
            return;

        UiDispatcher.Instance.Post(() =>
        {
            if (gen != Volatile.Read(ref _refreshGeneration))
                return;

            ProductOperations = new ObservableCollection<ProductHistoryCard>(cards);
            ProductHistoryStatus = cards.Count == 0
                ? ResourceService.GetString("ProductHistory_Empty")
                : ResourceService.Format("ProductHistory_Count", cards.Count);
        });
    }

    [RelayCommand(CanExecute = nameof(IsScanning))]
    public void CancelScan()
    {
        CancellationTokenSource? old = Volatile.Read(ref _scanCts);
        if (old != null)
        {
            try { old.Cancel(); } catch { }
        }
        StatusText = string.Empty;
        IsScanning = false;
    }

    [RelayCommand]
    private async Task SelectFolderAsync()
    {
        string? folder = await FilePickerService.Instance.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;
        SelectedFolder = folder;
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    public async Task ScanFolderAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedFolder) || !Directory.Exists(SelectedFolder))
            return;

        CancelScan();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        CancellationToken ct = cts.Token;

        IsScanning = true;
        HasResults = false;
        Files = new ObservableCollection<FileHistoryInfo>();
        StatusText = ResourceService.GetString("History_Scanning");
        TotalFiles = 0;
        LivePhotoCount = 0;
        LivePhotoBoxCount = 0;

        try
        {
            List<string> imageFiles = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var list = new List<string>();
                foreach (string file in Directory.EnumerateFiles(SelectedFolder, "*.*", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsSupportedImage(file))
                        list.Add(file);
                }
                list.Sort(StringComparer.OrdinalIgnoreCase);
                return list;
            }, ct);

            ct.ThrowIfCancellationRequested();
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

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = ct
            };
            await Parallel.ForEachAsync(imageFiles, parallelOptions, async (file, token) =>
            {
                try
                {
                    FileHistoryInfo? history = await AnalyzeFileAsync(file, token).ConfigureAwait(false);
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
                    LogService.History($"Error scanning {Path.GetFileName(file)}: {ex.Message}", LogLevel.Warning);
                }

                int done = Interlocked.Increment(ref processed);
                if (!token.IsCancellationRequested && (done % 5 == 0 || done == TotalFiles))
                {
                    UiDispatcher.Instance.Post(() =>
                    {
                        if (!token.IsCancellationRequested && ReferenceEquals(_scanCts, cts))
                            StatusText = ResourceService.Format("History_ScanProgress", done, TotalFiles);
                    });
                }
            });

            ct.ThrowIfCancellationRequested();

            collected.Sort((a, b) => StringComparer.CurrentCulture.Compare(a.FileName, b.FileName));
            Files = new ObservableCollection<FileHistoryInfo>(collected);
            LivePhotoCount = liveCount;
            LivePhotoBoxCount = lpbCount;
            HasResults = Files.Count > 0;

            StatusText = Files.Count == 0
                ? ResourceService.GetString("History_NoLivePhotos")
                : ResourceService.Format("History_ScanComplete", Files.Count, LivePhotoCount, LivePhotoBoxCount);
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly on re-entry or page detach.
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            LogService.History($"Folder enumeration failed for '{SelectedFolder}': {ex.Message}", LogLevel.Warning);
            StatusText = ex.Message;
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _scanCts, null, cts) == cts)
                IsScanning = false;
            cts.Dispose();
        }
    }

    private static Task<FileHistoryInfo?> AnalyzeFileAsync(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string xmpXml = ExtractXmpXml(filePath);
        return Task.FromResult(string.IsNullOrWhiteSpace(xmpXml) ? null : ParseXmp(xmpXml, filePath));
    }

    private static string ExtractXmpXml(string filePath)
    {
        byte[]? rented = null;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int probeLength = (int)Math.Min(fs.Length, 256 * 1024);
            if (probeLength <= 0) return string.Empty;
            rented = ArrayPool<byte>.Shared.Rent(probeLength);
            int bytesRead = fs.Read(rented, 0, probeLength);
            string text = Encoding.UTF8.GetString(rented, 0, bytesRead);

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
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        return string.Empty;
    }

    private static FileHistoryInfo? ParseXmp(string xmpXml, string filePath)
    {
        int xpacketEnd = xmpXml.LastIndexOf("<?xpacket end=", StringComparison.Ordinal);
        if (xpacketEnd >= 0)
        {
            int closeTag = xmpXml.IndexOf('>', xpacketEnd);
            if (closeTag >= 0) xmpXml = xmpXml[..(closeTag + 1)];
        }

        var cleaned = new StringBuilder(xmpXml.Length);
        foreach (char c in xmpXml)
        {
            if (c is '\t' or '\r' or '\n' || c >= ' ')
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
            try
            {
                int rdfStart = xmpXml.IndexOf("<rdf:RDF", StringComparison.Ordinal);
                int rdfEnd = xmpXml.LastIndexOf("</rdf:RDF>", StringComparison.Ordinal);
                if (rdfStart >= 0 && rdfEnd > rdfStart)
                    doc = XDocument.Parse(xmpXml[rdfStart..(rdfEnd + "</rdf:RDF>".Length)]);
                else
                    return null;
            }
            catch { return null; }
        }

        XElement? desc = doc.Descendants(RdfNs + "Description").FirstOrDefault();
        if (desc == null) return null;

        var info = new FileHistoryInfo { FilePath = filePath };

        string? lpbAction = desc.Attribute(LivePhotoBoxNs + "Action")?.Value;
        if (lpbAction != null)
        {
            info.IsLivePhotoBoxGenerated = true;
            info.MergeProtocol = desc.Attribute(LivePhotoBoxNs + "Protocol")?.Value ?? string.Empty;
            info.MergeVersion = desc.Attribute(LivePhotoBoxNs + "Version")?.Value ?? string.Empty;
        }

        XElement? subjectEl = desc.Element(DcNs + "subject");
        if (subjectEl != null)
        {
            foreach (XElement li in subjectEl.Descendants(RdfNs + "li"))
            {
                HistoryEntry? entry = ParseHistorySubject(li.Value);
                if (entry != null) info.Entries.Add(entry);
            }
        }

        bool hasMicroVideo = desc.Attribute(GCamera + "MicroVideo")?.Value == "1" ||
                             desc.Attribute(GCamera + "MicroVideoVersion") != null;
        bool hasMotionPhoto = desc.Attribute(GCamera + "MotionPhoto")?.Value == "1" ||
                              desc.Attribute(GCamera + "MotionPhotoVersion") != null;
        bool hasOppo = desc.Attribute(OpCamera + "OLivePhotoVersion") != null ||
                       desc.Attribute(OpCamera + "MotionPhotoOwner") != null;
        bool hasVivo = desc.Attribute(VCamera + "VMotionPhotoVersion") != null;

        info.IsLivePhoto = hasMicroVideo || hasMotionPhoto || hasOppo || hasVivo;

        if (hasOppo) info.DetectedProtocol = ResourceService.GetString("History_Protocol_OPPO");
        else if (hasVivo) info.DetectedProtocol = ResourceService.GetString("History_Protocol_Vivo");
        else if (hasMicroVideo) info.DetectedProtocol = ResourceService.GetString("History_Protocol_MicroVideoV1");
        else if (hasMotionPhoto) info.DetectedProtocol = ResourceService.GetString("History_Protocol_MotionPhotoV2");

        if (info.IsLivePhotoBoxGenerated && info.Entries.All(e => e.Action != "Merge"))
        {
            info.Entries.Insert(0, new HistoryEntry
            {
                Action = "Merge",
                Version = info.MergeVersion,
                Description = ResourceService.Format("History_MergeDesc", info.MergeProtocol)
            });
        }

        var sorted = info.Entries
            .OrderBy(e => e.Timestamp ?? DateTime.MinValue)
            .ThenBy(e => e.Action == "Merge" ? 0 : 1)
            .ToList();
        info.Entries.Clear();
        foreach (var e in sorted) info.Entries.Add(e);

        if (!info.IsLivePhoto && !info.IsLivePhotoBoxGenerated)
            return null;

        info.Summary = info.IsLivePhotoBoxGenerated
            ? (info.Entries.Count > 1
                ? ResourceService.Format("History_Summary_Generated", info.Entries.Count)
                : ResourceService.GetString("History_Summary_MergeOnly"))
            : ResourceService.GetString("History_Summary_LivePhoto");

        return info;
    }

    private static HistoryEntry? ParseHistorySubject(string subject)
    {
        const string prefix = "LivePhotoBox:";
        if (string.IsNullOrWhiteSpace(subject) || !subject.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        string[] parts = subject[prefix.Length..].Split('@');
        if (parts.Length < 2) return null;

        var entry = new HistoryEntry { Action = parts[0] };
        if (DateTime.TryParse(parts[1], out DateTime ts)) entry.Timestamp = ts;
        if (parts.Length > 2 && parts[2].StartsWith("v", StringComparison.OrdinalIgnoreCase))
            entry.Version = parts[2][1..];

        if (parts.Length > 3)
        {
            string details = parts[3];
            int eqIdx = details.IndexOf('=');
            if (eqIdx >= 0)
            {
                string val = details[(eqIdx + 1)..].Replace("+", " + ");
                if (details.StartsWith("Format=", StringComparison.OrdinalIgnoreCase))
                    entry.Description = ResourceService.Format("History_FormatDesc", val);
                else if (details.StartsWith("Fix=", StringComparison.OrdinalIgnoreCase))
                    entry.Description = ResourceService.Format("History_FixDesc", val);
                else
                    entry.Description = val;
            }
            else
            {
                entry.Description = details;
            }
        }

        return entry;
    }

    private static bool IsSupportedImage(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".heic" or ".heif";
    }
}
