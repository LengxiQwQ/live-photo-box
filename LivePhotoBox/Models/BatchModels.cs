using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FluentIcons.Common;
using LivePhotoBox.Helpers;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Models;

/// <summary>
/// Theme-aware, WCAG-AA compliant semantic brush helpers for batch processing statuses and progress bars.
/// Mutable SolidColorBrush instances are kept synchronized in-place by LpbSystemAccent on theme/accent changes.
/// </summary>
public static class BatchVisualSemantics
{
    private static readonly SolidColorBrush _pendingBrush = new(Color.Parse("#7A4B00"));
    private static readonly SolidColorBrush _processingBrush = new(Color.Parse("#005FB8"));
    private static readonly SolidColorBrush _successBrush = new(Color.Parse("#067647"));
    private static readonly SolidColorBrush _failedBrush = new(Color.Parse("#B42318"));
    private static readonly SolidColorBrush _warningBrush = new(Color.Parse("#7A4B00"));
    private static readonly SolidColorBrush _cancelledBrush = new(Color.Parse("#5C5C5C"));
    private static readonly SolidColorBrush _idleBrush = new(Color.Parse("#005FB8"));
    private static readonly SolidColorBrush _progressAccentBrush = new(Color.Parse("#005FB8"));

    public static IBrush PendingBrush => _pendingBrush;
    public static IBrush ProcessingBrush => _processingBrush;
    public static IBrush SuccessBrush => _successBrush;
    public static IBrush FailedBrush => _failedBrush;
    public static IBrush WarningBrush => _warningBrush;
    public static IBrush CancelledBrush => _cancelledBrush;
    public static IBrush IdleBrush => _idleBrush;

    internal static void SyncThemeBrushes(Avalonia.Application? app)
    {
        if (app == null) return;
        var variant = app.ActualThemeVariant;
        bool isDark = variant == Avalonia.Styling.ThemeVariant.Dark;

        _pendingBrush.Color = ResolveColor(app, "LpbWarnTextColor", variant, isDark ? Color.Parse("#FCE19C") : Color.Parse("#7A4B00"));
        _warningBrush.Color = _pendingBrush.Color;
        _processingBrush.Color = ResolveColor(app, "LpbAccentTextColor", variant, isDark ? Color.Parse("#68D0FF") : Color.Parse("#0056A6"));
        _successBrush.Color = ResolveColor(app, "LpbOkTextColor", variant, isDark ? Color.Parse("#8CE9B5") : Color.Parse("#067647"));
        _failedBrush.Color = ResolveColor(app, "LpbErrTextColor", variant, isDark ? Color.Parse("#FCA5A5") : Color.Parse("#B42318"));
        _cancelledBrush.Color = ResolveColor(app, "LpbText3Color", variant, isDark ? Color.Parse("#A6A6A6") : Color.Parse("#5C5C5C"));
        Color accent = ResolveColor(app, "LpbAccentColor", variant, isDark ? Color.Parse("#60CDFF") : Color.Parse("#005FB8"));
        _progressAccentBrush.Color = accent;
        _idleBrush.Color = accent;
    }

    private static Color ResolveColor(Avalonia.Application app, string key, Avalonia.Styling.ThemeVariant variant, Color fallback)
    {
        if (app.TryGetResource(key, variant, out object? res))
        {
            if (res is Color c) return c;
            if (res is ISolidColorBrush sb) return sb.Color;
        }
        return fallback;
    }

    public static IBrush StatusBrush(ProcessStatus status) => status switch
    {
        ProcessStatus.Pending => PendingBrush,
        ProcessStatus.Processing => ProcessingBrush,
        ProcessStatus.Success => SuccessBrush,
        ProcessStatus.Failed => FailedBrush,
        ProcessStatus.Warning => WarningBrush,
        ProcessStatus.Cancelled => CancelledBrush,
        _ => PendingBrush
    };

    public static IBrush ProgressBrush(ProgressBarState state) => state switch
    {
        ProgressBarState.Scanning => _progressAccentBrush,
        ProgressBarState.Processing => _progressAccentBrush,
        ProgressBarState.Pausing => WarningBrush,
        ProgressBarState.Paused => WarningBrush,
        ProgressBarState.Cancelled => FailedBrush,
        ProgressBarState.Success => SuccessBrush,
        _ => IdleBrush
    };
}

/// <summary>
/// Zero-WinUI option model for ComboBox dropdowns with optional secondary description hints.
/// </summary>
public sealed partial class BatchSelectOption : ObservableObject
{
    public int Id { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string Hint { get; init; } = string.Empty;
    public bool HasWarning { get; init; }

    [ObservableProperty]
    private bool _isDropdownExpanded;

    public bool HasHint => !string.IsNullOrWhiteSpace(Hint);

    public override string ToString() => DisplayName;
}

/// <summary>
/// Zero-WinUI scan diagnostic row model shared by Split / Merge / Repair batch queues.
/// Thumbnail rendering is delegated to Phase 2 LiveMediaPreview (BitmapLease) instead of holding ImageSource references.
/// </summary>
public sealed partial class ScanDiagnosticItem : ObservableObject
{
    [ObservableProperty]
    private int _index;

    public required string DiagnosticCode { get; init; }
    public required string PrimaryPath { get; init; }
    public IReadOnlyList<string> RelatedPaths { get; init; } = Array.Empty<string>();
    public required string DisplayFileName { get; init; }
    public required string DisplayStatusText { get; init; }
    public required ProcessStatus Status { get; init; }
    public required ScanDiagnosticSeverity Severity { get; init; }
    public required ScanDiagnosticStage Stage { get; init; }
    public required string OutcomeSummary { get; init; }
    public required string Details { get; init; }
    public string? GroupKey { get; init; }
    public string DisplayFileSize { get; init; } = string.Empty;
    public bool IsImage { get; init; }
    public bool IsVideo { get; init; }
    public bool IsDirectory { get; init; }

    public bool CanPreviewThumbnail => !IsDirectory && (IsImage || IsVideo);
    public Symbol FallbackSymbol => IsDirectory ? Symbol.Folder : IsVideo ? Symbol.VideoClip : IsImage ? Symbol.Image : Symbol.Document;
    public IBrush StatusBrush => BatchVisualSemantics.StatusBrush(Status);

    public bool HasSameContent(ScanDiagnosticItem other) =>
        DiagnosticCode == other.DiagnosticCode && PrimaryPath == other.PrimaryPath && GroupKey == other.GroupKey &&
        DisplayFileName == other.DisplayFileName && DisplayStatusText == other.DisplayStatusText &&
        DisplayFileSize == other.DisplayFileSize && Status == other.Status && Severity == other.Severity &&
        Stage == other.Stage && OutcomeSummary == other.OutcomeSummary && Details == other.Details &&
        IsImage == other.IsImage && IsVideo == other.IsVideo && IsDirectory == other.IsDirectory &&
        RelatedPaths.SequenceEqual(other.RelatedPaths, StringComparer.OrdinalIgnoreCase);

    public static ScanDiagnosticItem FromDiagnostic(ScanDiagnostic d)
    {
        string fileName = Path.GetFileName(d.PrimaryPath);
        if (string.IsNullOrWhiteSpace(fileName)) fileName = d.PrimaryPath;

        bool isDir = d.Stage == ScanDiagnosticStage.Enumeration && Directory.Exists(d.PrimaryPath);
        bool isImg = d.PrimaryPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                     d.PrimaryPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                     d.PrimaryPath.EndsWith(".heic", StringComparison.OrdinalIgnoreCase) ||
                     d.PrimaryPath.EndsWith(".heif", StringComparison.OrdinalIgnoreCase);
        bool isVid = d.PrimaryPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
                     d.PrimaryPath.EndsWith(".mov", StringComparison.OrdinalIgnoreCase);

        string fileSize = string.Empty;
        if (!isDir && File.Exists(d.PrimaryPath))
        {
            try
            {
                fileSize = FileSizeFormatter.Format(new FileInfo(d.PrimaryPath).Length);
            }
            catch
            {
                // Ignore transient IO failures during size inspection.
            }
        }

        ProcessStatus status = d.Severity == ScanDiagnosticSeverity.Error
            ? ProcessStatus.Failed
            : d.Severity == ScanDiagnosticSeverity.Warning ? ProcessStatus.Warning : ProcessStatus.Pending;

        string statusText = d.DiagnosticCode switch
        {
            "ConflictAlreadyQueued" or "LivePhotoCannotBeCompanion" => ResolveOrDefault("ScanStatus_Conflict", "冲突"),
            "NotSelected" or "ProtocolFiltered" or "ReparsePointSkipped" => ResolveOrDefault("ScanStatus_NotSelected", "未选用"),
            "ConflictMultipleMedia" => ResolveOrDefault("ScanStatus_Conflict", "同名冲突"),
            "ConflictDuplicateIdentity" => ResolveOrDefault("ScanStatus_IdentityConflict", "身份冲突"),
            "UnmatchedImage" or "UnmatchedVideo" => ResolveOrDefault("ScanStatus_Unmatched", "未配对"),
            "DirectoryAccessDenied" or "AccessDenied" => ResolveOrDefault("ScanStatus_AccessDenied", "无权访问"),
            "DirectoryNotFound" or "FileNotFound" => ResolveOrDefault("ScanStatus_NotFound", "不存在"),
            "UnsupportedExtension" => ResolveOrDefault("ScanStatus_Unsupported", "不支持"),
            "InvalidCompanionVideo" or "VideoProbeFailed" => ResolveOrDefault("ScanStatus_VideoError", "视频错误"),
            "ImageInspectionFailed" or "SingleFileInspectionFailed" => ResolveOrDefault("ScanStatus_InspectionFailed", "解析失败"),
            _ => d.Severity == ScanDiagnosticSeverity.Error
                ? ResolveOrDefault("ScanStatus_Failed", "失败")
                : ResolveOrDefault("ScanStatus_Unpaired", "未配对")
        };

        string localized = ResourceService.GetString(d.MessageKey);
        string reason = localized == d.MessageKey ? d.Summary : localized;
        string summary = reason + Environment.NewLine + d.PrimaryPath;
        if (d.Severity == ScanDiagnosticSeverity.Error && !string.IsNullOrWhiteSpace(d.Summary) && d.Summary != reason)
            summary += Environment.NewLine + d.Summary;
        if (d.RawCategory != null)
            summary += $"{Environment.NewLine}{d.RawCategory} / {d.RawStage}";
        if (d.RelatedPaths.Count > 0)
        {
            string related = string.Join(
                Environment.NewLine,
                d.RelatedPaths.Where(p => !string.Equals(p, d.PrimaryPath, StringComparison.OrdinalIgnoreCase)));
            if (!string.IsNullOrWhiteSpace(related))
                summary += Environment.NewLine + ResourceService.GetString("ScanDiagnostic_RelatedFiles") + Environment.NewLine + related;
        }

        return new ScanDiagnosticItem
        {
            DiagnosticCode = d.DiagnosticCode,
            PrimaryPath = d.PrimaryPath,
            RelatedPaths = d.RelatedPaths,
            DisplayFileName = fileName,
            DisplayStatusText = statusText,
            Status = status,
            Severity = d.Severity,
            Stage = d.Stage,
            OutcomeSummary = summary,
            Details = summary,
            GroupKey = d.GroupKey,
            DisplayFileSize = fileSize,
            IsImage = isImg,
            IsVideo = isVid,
            IsDirectory = isDir
        };
    }

    private static string ResolveOrDefault(string key, string fallback)
    {
        string value = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(value) || value == key ? fallback : value;
    }
}

/// <summary>
/// Zero-WinUI split task row model. Uses Phase 2 LiveMediaPreview + BitmapLease in the view layer
/// so no unbounded thumbnail cache or ImageSource leak exists in the model.
/// </summary>
public sealed partial class SplitTaskItem : ObservableObject
{
    [ObservableProperty] private int _index;
    [ObservableProperty] private string _sourceFileName = string.Empty;
    [ObservableProperty] private string _sourcePath = string.Empty;
    [ObservableProperty] private string? _secondaryPath;
    [ObservableProperty] private string _fileSize = string.Empty;
    [ObservableProperty] private string _progressText = "0%";
    [ObservableProperty] private string _outputImagePath = string.Empty;
    [ObservableProperty] private string _outputVideoPath = string.Empty;
    [ObservableProperty] private ProcessStatus _status = ProcessStatus.Pending;
    [ObservableProperty] private string _details = string.Empty;
    [ObservableProperty] private string _outcomeSummary = string.Empty;
    [ObservableProperty] private bool _isCancelled;

    internal ProductOperationOutcome? LastOutcome { get; set; }

    public long FileSizeBytes { get; set; }
    public DateTime DateTaken { get; set; }
    public string BaseName { get; set; } = string.Empty;
    public long AppendedVideoLength { get; set; }
    public SourceProtocol DetectedProtocol { get; set; } = SourceProtocol.Unknown;

    public bool IsSuccess => Status == ProcessStatus.Success;
    public bool HasOutput => Status == ProcessStatus.Success;
    public bool HasErrorDetails => Status == ProcessStatus.Failed && !string.IsNullOrWhiteSpace(Details);
    public bool HasInspectableDetail =>
        !string.IsNullOrWhiteSpace(OutcomeSummary) ||
        (Status == ProcessStatus.Failed && !string.IsNullOrWhiteSpace(Details));

    public string DisplaySourceFileName => FileNameFormatter.Truncate(SourceFileName);

    public string DisplayStatusText => Status == ProcessStatus.Failed
        ? ResourceService.GetString("SplitPage_Task_Failed")
        : !string.IsNullOrWhiteSpace(Details)
            ? Details
            : Status switch
            {
                ProcessStatus.Pending => ResourceService.GetString("SplitPage_Task_Pending"),
                ProcessStatus.Processing => ResourceService.GetString("SplitPage_Task_Processing"),
                ProcessStatus.Success => ResourceService.GetString("SplitPage_Task_Success"),
                ProcessStatus.Cancelled => ResourceService.GetString("Task_Cancelled"),
                _ => Status.ToString()
            };

    public IBrush StatusBrush => BatchVisualSemantics.StatusBrush(Status);

    partial void OnStatusChanged(ProcessStatus value)
    {
        OnPropertyChanged(nameof(IsSuccess));
        OnPropertyChanged(nameof(HasOutput));
        OnPropertyChanged(nameof(HasErrorDetails));
        OnPropertyChanged(nameof(HasInspectableDetail));
        OnPropertyChanged(nameof(DisplayStatusText));
        OnPropertyChanged(nameof(StatusBrush));
    }

    partial void OnDetailsChanged(string value)
    {
        OnPropertyChanged(nameof(HasErrorDetails));
        OnPropertyChanged(nameof(HasInspectableDetail));
        OnPropertyChanged(nameof(DisplayStatusText));
    }

    partial void OnOutcomeSummaryChanged(string value)
    {
        OnPropertyChanged(nameof(HasInspectableDetail));
    }

    partial void OnSourceFileNameChanged(string value)
    {
        OnPropertyChanged(nameof(DisplaySourceFileName));
    }
}
