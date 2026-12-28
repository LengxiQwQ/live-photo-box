using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;
using LivePhotoBox.Controls;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Models;

public sealed class BannerPreset
{
    public string NameKey { get; init; } = string.Empty;
    public string Key { get; init; } = string.Empty;
    public string AssetUri { get; init; } = string.Empty;
}

public sealed class FileHistoryInfo
{
    public string FilePath { get; set; } = string.Empty;
    public string FileName => Path.GetFileName(FilePath);
    public string Summary { get; set; } = string.Empty;
    public bool IsLivePhoto { get; set; }
    public string DetectedProtocol { get; set; } = string.Empty;
    public bool IsLivePhotoBoxGenerated { get; set; }
    public string MergeProtocol { get; set; } = string.Empty;
    public string MergeVersion { get; set; } = string.Empty;
    public ObservableCollection<HistoryEntry> Entries { get; } = new();
    public bool HasEntries => Entries.Count > 0;
    public bool HasNoEntries => Entries.Count == 0;
    public string EntryCountText => Entries.Count == 0
        ? string.Empty
        : ResourceService.Format("History_EntryCount", Entries.Count);
}

public sealed class HistoryEntry
{
    public string Action { get; set; } = string.Empty;
    public DateTime? Timestamp { get; set; }
    public string TimestampDisplay => Timestamp?.ToString("yyyy-MM-dd HH:mm:ss") ?? "——";
    public string Version { get; set; } = string.Empty;
    public bool HasVersion => !string.IsNullOrWhiteSpace(Version);
    public string Description { get; set; } = string.Empty;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public string ActionDisplayName => Action switch
    {
        "Merge" => ResourceService.GetString("History_Action_Merge"),
        "Split" => ResourceService.GetString("History_Action_Split"),
        "Repair" => ResourceService.GetString("History_Action_Repair"),
        _ => Action
    };
}

public sealed partial class ProductHistoryCard : ObservableObject
{
    public string Title { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string Outputs { get; init; } = string.Empty;
    public string Evidence { get; init; } = string.Empty;
    public string KindLabel { get; init; } = string.Empty;
    public Symbol KindSymbol { get; init; }
    public string StatusLabel { get; init; } = string.Empty;
    public bool IsSuccess { get; init; }
    public bool IsFailed { get; init; }
    public string TimeDisplay { get; init; } = string.Empty;
    public string FileHeadline { get; init; } = string.Empty;
    public string TargetSpecPill { get; init; } = string.Empty;
    public string? PrimaryOutputPath { get; init; }
    public bool HasResolvableOutput { get; init; }
    public string TechnicalDetails { get; init; } = string.Empty;

    [ObservableProperty]
    private bool _isTechnicalDetailsExpanded;

    public bool IsOtherStatus => !IsSuccess && !IsFailed;

    internal static ProductHistoryCard From(ProductOperationOutcome outcome)
    {
        bool isSuccess = outcome.Status == ProductOperationStatus.Success;
        bool isFailed = outcome.Status is not (ProductOperationStatus.Success or ProductOperationStatus.Cancelled);
        string status = outcome.Status switch
        {
            ProductOperationStatus.Success => ResourceService.GetString("ProductOutcome_Success"),
            ProductOperationStatus.Unsupported => ResourceService.GetString("ProductOutcome_Unsupported"),
            ProductOperationStatus.Cancelled => ResourceService.GetString("ProductOutcome_Cancelled"),
            _ => ResourceService.GetString("ProductOutcome_Failed")
        };
        bool isSplit = outcome.Operation == ProductOperationKind.Split;
        string kind = ResourceService.GetString(isSplit ? "ProductHistory_Split" : "ProductHistory_Merge");
        Symbol kindSymbol = isSplit ? LpbIcons.Split : LpbIcons.Merge;
        string timeDisplay = $"{outcome.CompletedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        string title = $"{timeDisplay} · {kind} · {status}";

        string? proto = outcome.RequestedSelection.TargetProtocol?.ToString();
        string? fmt = outcome.RequestedSelection.OutputFormat?.ToString()
                      ?? outcome.RequestedSelection.SplitFormat?.ToString();
        string targetSpecPill = string.Join(" · ", new[] { proto, fmt }.Where(s => !string.IsNullOrWhiteSpace(s)));

        string tempRoot = Path.GetTempPath();
        var userInputs = outcome.Inputs
            .Where(p => !IsInternalStagingFile(p, tempRoot))
            .ToList();

        string inputNames = FormatFriendlyFileList(userInputs);
        string outputNames = FormatFriendlyFileList(outcome.CommittedOutputs.Select(o => o.Path));
        string fileHeadline = !string.IsNullOrWhiteSpace(inputNames) && !string.IsNullOrWhiteSpace(outputNames)
            ? $"{inputNames} → {outputNames}"
            : (!string.IsNullOrWhiteSpace(outputNames)
                ? outputNames
                : (!string.IsNullOrWhiteSpace(inputNames)
                    ? inputNames
                    : FormatFriendlyFileList(outcome.Inputs) is { Length: > 0 } fallbackIn ? fallbackIn : kind));

        string? primaryOutput = outcome.CommittedOutputs.FirstOrDefault()?.Path;
        bool hasOutputOnDisk = !string.IsNullOrWhiteSpace(primaryOutput) &&
                               (File.Exists(primaryOutput) || Directory.Exists(Path.GetDirectoryName(primaryOutput)));

        string selection = ResourceService.Format(
            "ProductHistory_Selection",
            proto ?? "—",
            fmt ?? ResourceService.GetString("ProductHistory_Default"));
        string summary = ResourceService.Format(
            "ProductHistory_Summary",
            selection,
            string.Join("; ", outcome.Inputs),
            outcome.Diagnostic.Stage,
            outcome.Diagnostic.Category,
            outcome.Diagnostic.Message);
        if (outcome.SourcePostProcessing is { } after)
            summary += $"\n{ResourceService.GetString("ProductOutcome_SourceAction")}: {after.Action}/{after.Status}; {after.Destination}; {after.Reason}";
        string outputs = outcome.CommittedOutputs.Count == 0
            ? ResourceService.GetString("ProductHistory_NoOutput")
            : ResourceService.GetString("ProductHistory_Outputs") + "\n" +
              string.Join("\n", outcome.CommittedOutputs.Select(x => $"{x.Role}: {x.Path}"));
        var evidence = new StringBuilder(ResourceService.GetString("ProductHistory_HistoricalScope"));
        if (outcome.PreparationExecution?.Image is { } image)
            evidence.Append('\n').Append(ResourceService.Format("ProductHistory_Image", Describe(image.Truth)));
        if (outcome.PreparationExecution is { } preparation)
        {
            foreach (var video in preparation.Videos)
            {
                evidence.Append('\n').Append(ResourceService.Format(
                    "ProductHistory_Video",
                    Describe(video.Truth),
                    string.IsNullOrWhiteSpace(video.SelectedEncoder) ? "Unknown" : video.SelectedEncoder));
            }
        }
        if (outcome.PreparationExecution == null)
            evidence.Append('\n').Append(ResourceService.GetString("ProductOutcome_BackendUnknown"));

        string techDetails = string.Join("\n", new[] { summary, outputs, evidence.ToString() }.Where(s => !string.IsNullOrWhiteSpace(s)));

        return new ProductHistoryCard
        {
            Title = title,
            Summary = summary,
            Outputs = outputs,
            Evidence = evidence.ToString(),
            KindLabel = kind,
            KindSymbol = kindSymbol,
            StatusLabel = status,
            IsSuccess = isSuccess,
            IsFailed = isFailed,
            TimeDisplay = timeDisplay,
            FileHeadline = fileHeadline,
            TargetSpecPill = targetSpecPill,
            PrimaryOutputPath = primaryOutput,
            HasResolvableOutput = hasOutputOnDisk,
            TechnicalDetails = techDetails
        };
    }

    private static string FormatFriendlyFileList(IEnumerable<string> paths)
    {
        var names = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => Path.GetFileName(p.Trim()))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (names.Count == 0) return string.Empty;
        if (names.Count <= 2) return string.Join(" + ", names);
        return $"{names[0]} + {names[1]} (+{names.Count - 2})";
    }

    private static bool IsInternalStagingFile(string? path, string tempRoot)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        string name = Path.GetFileName(path.Trim());
        if (name.StartsWith("clean-img-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("vid-conv-", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("lpb-tmp-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return !string.IsNullOrWhiteSpace(tempRoot) &&
               path.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string Describe(ConversionExecutionTruth truth) =>
        ResourceService.Format(
            "ProductHistory_Execution",
            truth.ActualOperationKind,
            truth.BackendName,
            truth.BackendVersion,
            truth.HardwareMode,
            truth.FallbackOccurred,
            truth.FallbackReason ?? string.Empty,
            truth.FailureStage,
            truth.FailureCategory,
            truth.Pixel,
            truth.Metadata,
            truth.ColorIcc,
            truth.HdrGainMap,
            truth.Auxiliary,
            truth.Audio,
            truth.Timing,
            truth.Orientation);
}

public sealed class GitHubReleaseResponse
{
    [JsonPropertyName("tag_name")]
    public string TagName { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("html_url")]
    public string HtmlUrl { get; init; } = string.Empty;

    [JsonPropertyName("body")]
    public string Body { get; init; } = string.Empty;

    [JsonPropertyName("draft")]
    public bool Draft { get; init; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; init; }

    [JsonPropertyName("assets")]
    public List<GitHubAsset> Assets { get; init; } = new();
}

public sealed class GitHubAsset
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("browser_download_url")]
    public string BrowserDownloadUrl { get; init; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("content_type")]
    public string ContentType { get; init; } = string.Empty;

    [JsonPropertyName("digest")]
    public string? Digest { get; init; }
}
