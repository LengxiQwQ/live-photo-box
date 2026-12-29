using System;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 后台静默兼容性诊断、快速导出修复副本与同目录同名伴生文件建议横幅子 ViewModel。
/// 严格执行 Owned-CTS 生命周期（任务自行在 finally 释放 CTS，永不从外部同步 Dispose 在途令牌）。
/// </summary>
public sealed partial class EditDiagnosticsViewModel : ObservableObject, IDisposable
{
    private readonly EditViewModel _host;
    private readonly EditDraftStore _draftStore;
    private CancellationTokenSource? _diagnosticCts;
    private RepairAnalysisResult? _latestDiagnosticAnalysis;
    private volatile bool _disposed;

    public EditDiagnosticsViewModel(EditViewModel host, EditDraftStore? draftStore = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _draftStore = draftStore ?? host.DraftStore ?? throw new ArgumentNullException(nameof(draftStore));
        _draftStore.DraftChanged += OnDraftChanged;
        _draftStore.DirtyStateChanged += OnDraftDirtyStateChanged;
        _draftStore.PropertyChanged += OnDraftStorePropertyChanged;
    }

    [ObservableProperty] private string? _suggestedCompanionPath;
    [ObservableProperty] private bool _isDiagnosticInfoBarVisible;
    [ObservableProperty] private string _diagnosticNoticeTitle = string.Empty;
    [ObservableProperty] private string _diagnosticNoticeMessage = string.Empty;
    [ObservableProperty] private EditDiagnosticSeverity _diagnosticSeverity = EditDiagnosticSeverity.None;
    [ObservableProperty] private bool _canQuickDiagnosticRepair;
    [ObservableProperty] private bool _isQuickDiagnosticRepairRunning;

    partial void OnSuggestedCompanionPathChanged(string? value) => NotifyCompanionChanged();

    partial void OnIsDiagnosticInfoBarVisibleChanged(bool value) => NotifyDiagnosticBadgeChanged();

    partial void OnDiagnosticSeverityChanged(EditDiagnosticSeverity value) => NotifyDiagnosticBadgeChanged();

    public bool HasDiagnosticNotice => _host.HasDocument && IsDiagnosticInfoBarVisible;
    public bool IsDiagnosticWarning => HasDiagnosticNotice && DiagnosticSeverity == EditDiagnosticSeverity.Warning;
    public bool IsDiagnosticSuccess => HasDiagnosticNotice && DiagnosticSeverity == EditDiagnosticSeverity.Success;
    public bool IsDiagnosticError => HasDiagnosticNotice && DiagnosticSeverity == EditDiagnosticSeverity.Error;

    public string DiagnosticBadgeShortLabel => DiagnosticSeverity switch
    {
        EditDiagnosticSeverity.Success => ResourceService.GetString("EditPage_DiagnosticBadgeRepaired"),
        EditDiagnosticSeverity.Error => ResourceService.GetString("EditPage_DiagnosticBadgeFailed"),
        _ => ResourceService.GetString("EditPage_DiagnosticBadgeNotice")
    };

    public string QuickRepairNoteText => ResourceService.GetString(
        _draftStore.HasActiveEdits
            ? "EditPage_DiagnosticQuickRepairDirtyNote"
            : "EditPage_DiagnosticQuickRepairCopyNote");

    public bool HasSuggestedVideoCompanion =>
        _host.HasDocument &&
        !_host.HasEffectiveMotionVideo &&
        !string.IsNullOrWhiteSpace(SuggestedCompanionPath) &&
        File.Exists(SuggestedCompanionPath);

    public bool HasSuggestedPhotoCompanion =>
        _host.HasDocument &&
        !_host.HasEffectiveCoverPhoto &&
        !string.IsNullOrWhiteSpace(SuggestedCompanionPath) &&
        File.Exists(SuggestedCompanionPath);

    public string SuggestedCompanionBannerText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SuggestedCompanionPath))
                return string.Empty;
            string name = Path.GetFileName(SuggestedCompanionPath);
            return HasSuggestedVideoCompanion
                ? ResourceService.Format("EditPage_SuggestedCompanionVideoFmt", name)
                : ResourceService.Format("EditPage_SuggestedCompanionPhotoFmt", name);
        }
    }

    public void StartForDocument(EditDocument? doc)
    {
        CancelDiagnostic();
        if (_disposed)
            return;

        _latestDiagnosticAnalysis = null;
        IsDiagnosticInfoBarVisible = false;
        CanQuickDiagnosticRepair = false;
        DiagnosticNoticeTitle = string.Empty;
        DiagnosticNoticeMessage = string.Empty;
        DiagnosticSeverity = EditDiagnosticSeverity.None;
        NotifyDiagnosticBadgeChanged();
        NotifyCompanionChanged();

        if (doc == null || string.IsNullOrWhiteSpace(doc.PrimaryPath) || !File.Exists(doc.PrimaryPath))
            return;

        var ownedCts = new CancellationTokenSource();
        _diagnosticCts = ownedCts;
        _ = RunDocumentDiagnosticAsync(doc.PrimaryPath, ownedCts);
    }

    public void NotifyCompanionChanged()
    {
        OnPropertyChanged(nameof(HasSuggestedVideoCompanion));
        OnPropertyChanged(nameof(HasSuggestedPhotoCompanion));
        OnPropertyChanged(nameof(SuggestedCompanionBannerText));
    }

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(DiagnosticBadgeShortLabel));
        OnPropertyChanged(nameof(QuickRepairNoteText));
        OnPropertyChanged(nameof(SuggestedCompanionBannerText));
    }

    public void NotifyDocumentStateChanged()
    {
        NotifyDiagnosticBadgeChanged();
        OnPropertyChanged(nameof(QuickRepairNoteText));
        NotifyCompanionChanged();
    }

    [RelayCommand]
    public void DismissDiagnosticInfoBar() => IsDiagnosticInfoBarVisible = false;

    [RelayCommand]
    public async Task RunQuickDiagnosticRepairAsync()
    {
        var doc = _host.CurrentDocument;
        var analysis = _latestDiagnosticAnalysis;
        if (doc == null || analysis is not { NeedsRepair: true } || IsQuickDiagnosticRepairRunning)
            return;

        string? folder = await FilePickerService.Instance.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder))
            return;

        using var insights = LocalInsights.Begin("QuickRepair", selection: "Default");
        IsQuickDiagnosticRepairRunning = true;
        try
        {
            string destPath = Path.Combine(folder, Path.GetFileName(doc.PrimaryPath));
            if (string.Equals(Path.GetFullPath(doc.PrimaryPath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            {
                string repairedDir = Path.Combine(folder, "Repaired");
                Directory.CreateDirectory(repairedDir);
                destPath = Path.Combine(repairedDir, Path.GetFileName(doc.PrimaryPath));
            }

            var (success, message) = await LivePhotoRepairService.RepairAsync(doc.PrimaryPath, destPath, analysis, CancellationToken.None);
            if (success)
            {
                DiagnosticSeverity = EditDiagnosticSeverity.Success;
                DiagnosticNoticeTitle = ResourceService.GetString("EditPage_DiagnosticRepairedTitle");
                DiagnosticNoticeMessage = ResourceService.Format("EditPage_DiagnosticRepairedMessage", Path.GetDirectoryName(destPath) ?? folder);
                CanQuickDiagnosticRepair = false;
            }
            else
            {
                DiagnosticSeverity = EditDiagnosticSeverity.Error;
                DiagnosticNoticeTitle = ResourceService.GetString("EditPage_DiagnosticRepairFailedTitle");
                DiagnosticNoticeMessage = message;
            }
        }
        catch (Exception ex)
        {
            LocalInsights.RecordFailure(LocalInsights.Describe(ex, "Repair"));
            DiagnosticSeverity = EditDiagnosticSeverity.Error;
            DiagnosticNoticeTitle = ResourceService.GetString("EditPage_DiagnosticRepairFailedTitle");
            DiagnosticNoticeMessage = ex.Message;
        }
        finally
        {
            IsQuickDiagnosticRepairRunning = false;
        }
    }

    [RelayCommand]
    public async Task AttachSuggestedCompanionAsync()
    {
        string? companion = SuggestedCompanionPath;
        if (string.IsNullOrWhiteSpace(companion) || !File.Exists(companion))
        {
            SuggestedCompanionPath = null;
            return;
        }

        if (HasSuggestedVideoCompanion)
            await _host.Cover.SetMotionVideoFromSlotAsync(companion);
        else if (HasSuggestedPhotoCompanion)
            await _host.Cover.SetCoverPhotoFromSlotAsync(companion);
    }

    [RelayCommand]
    public void DismissSuggestedCompanion() => SuggestedCompanionPath = null;

    private async Task RunDocumentDiagnosticAsync(string primaryPath, CancellationTokenSource ownedCts)
    {
        try
        {
            CancellationToken token = ownedCts.Token;
            // T2 low-priority background diagnostic: yield until initial T0 stage cover and T1 filmstrip skeleton render.
            await Task.Delay(450, token).ConfigureAwait(false);
            var analysis = await LivePhotoRepairService.AnalyzeFileAsync(primaryPath, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
                return;

            _host.RunOnUi(() =>
            {
                if (_disposed || token.IsCancellationRequested ||
                    !string.Equals(_host.CurrentDocument?.PrimaryPath, primaryPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _latestDiagnosticAnalysis = analysis;
                if (!HasImpactfulDiagnosticIssue(analysis))
                {
                    IsDiagnosticInfoBarVisible = false;
                    CanQuickDiagnosticRepair = false;
                    return;
                }

                DiagnosticSeverity = analysis.IssueType == RepairIssueType.Error
                    ? EditDiagnosticSeverity.Error
                    : EditDiagnosticSeverity.Warning;
                DiagnosticNoticeTitle = ResourceService.GetString("EditPage_DiagnosticTitle");
                DiagnosticNoticeMessage = !string.IsNullOrWhiteSpace(analysis.IssueDescription)
                    ? analysis.IssueDescription
                    : ResourceService.GetString("EditPage_DiagnosticDefaultMessage");
                CanQuickDiagnosticRepair = analysis.NeedsRepair;
                IsDiagnosticInfoBarVisible = true;
            });
        }
        catch
        {
            // Background diagnostic failures are non-fatal.
        }
        finally
        {
            Interlocked.CompareExchange(ref _diagnosticCts, null, ownedCts);
            try { ownedCts.Dispose(); }
            catch { }
        }
    }

    internal static bool HasImpactfulDiagnosticIssue(RepairAnalysisResult analysis) =>
        analysis.HasHeicOrientationConflict ||
        analysis.NeedsImageOrientationRepair ||
        analysis.NeedsEmbeddedVideoTransform ||
        analysis.VideoRotationAngle != 0 ||
        analysis.IssueType == RepairIssueType.Error;

    private void OnDraftChanged(EditDraftState previous, EditDraftState current, EditDraftChangeArea areas)
    {
        if (!_disposed)
            OnPropertyChanged(nameof(QuickRepairNoteText));
    }

    private void OnDraftDirtyStateChanged()
    {
        if (!_disposed)
            OnPropertyChanged(nameof(QuickRepairNoteText));
    }

    private void OnDraftStorePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_disposed &&
            e.PropertyName is nameof(EditDraftStore.HasActiveEdits) or nameof(EditDraftStore.IsDirty))
            OnPropertyChanged(nameof(QuickRepairNoteText));
    }

    private void CancelDiagnostic()
    {
        CancellationTokenSource? previous = Interlocked.Exchange(ref _diagnosticCts, null);
        if (previous != null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void NotifyDiagnosticBadgeChanged()
    {
        OnPropertyChanged(nameof(HasDiagnosticNotice));
        OnPropertyChanged(nameof(IsDiagnosticWarning));
        OnPropertyChanged(nameof(IsDiagnosticSuccess));
        OnPropertyChanged(nameof(IsDiagnosticError));
        OnPropertyChanged(nameof(DiagnosticBadgeShortLabel));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _draftStore.DraftChanged -= OnDraftChanged;
        _draftStore.DirtyStateChanged -= OnDraftDirtyStateChanged;
        _draftStore.PropertyChanged -= OnDraftStorePropertyChanged;
        CancelDiagnostic();
    }
}
