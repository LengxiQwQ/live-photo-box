using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;
using LivePhotoBox.Services.Editor;

namespace LivePhotoBox.ViewModels.Editor;

/// <summary>
/// 目标协议/封装格式解析（单一权威源 <see cref="OutputProfileResolver"/>）、输出方案摘要、
/// 待保存更改标签以及保存副本/导出帧/导出视频/GIF/素材提取全流程子 ViewModel。
/// </summary>
public sealed partial class EditOutputAndExportViewModel : ObservableObject, IEditSingleFileExportProgressNotifier, IDisposable
{
    private readonly EditViewModel _host;
    private readonly EditDraftStore _draftStore;
    private readonly EditExportService _exportService = new();
    private readonly List<OutputMediaFormat> _availableTargetFormats = new();

    private bool _isSyncingSelectors;
    private bool _isPickerBusy;
    private volatile bool _disposed;

    public EditOutputAndExportViewModel(
        EditViewModel host,
        EditDraftStore draftStore)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _draftStore = draftStore ?? throw new ArgumentNullException(nameof(draftStore));
        _progressPrefixText = ResourceService.GetString("EditPage_ExportProgressPrefixLabel");
        _draftStore.DirtyStateChanged += OnDraftDirtyStateChanged;
        RebuildLocalizedTargetSelectors();
    }

    private EditDraftState CurrentDraft => _draftStore.CurrentDraft;
    private EditDocument? CurrentDocument => _host.CurrentDocument;

    /// <summary>
    /// 导出或文件对话框忙碌状态变化事件：用于联动刷新全部子 ViewModel 的 Can* 门控属性。
    /// </summary>
    public event Action? ExportBusyChanged;

    // ══════════════════════════════════════════════════════════════
    //  目标协议与格式选择器
    // ══════════════════════════════════════════════════════════════

    public ObservableCollection<string> TargetProtocolDisplayNames { get; } = new();
    public ObservableCollection<BatchSelectOption> TargetProtocolOptions { get; } = new();
    public ObservableCollection<string> TargetFormatDisplayNames { get; } = new();
    public ObservableCollection<string> DraftChangePills { get; } = new();

    public bool HasDraftChangePills => _draftStore.HasActiveEdits && DraftChangePills.Count > 0;

    [ObservableProperty] private int _selectedTargetProtocolIndex;
    [ObservableProperty] private int _selectedTargetFormatIndex;

    partial void OnSelectedTargetProtocolIndexChanged(int value)
    {
        if (_isSyncingSelectors)
            return;

        TargetProtocol? selectedProto = value > 0 && value <= OutputProfileResolver.SupportedTargetProtocols.Count
            ? OutputProfileResolver.SupportedTargetProtocols[value - 1]
            : null;
        RefreshAvailableTargetFormats(selectedProto, CurrentDraft.TargetMediaFormat);
        CommitTargetOutputFromSelectors();
    }

    partial void OnSelectedTargetFormatIndexChanged(int value)
    {
        if (_isSyncingSelectors)
            return;
        CommitTargetOutputFromSelectors();
    }

    public void RebuildLocalizedTargetSelectors()
    {
        bool prev = _isSyncingSelectors;
        _isSyncingSelectors = true;
        try
        {
            int oldProtoIdx = SelectedTargetProtocolIndex;
            TargetProtocolDisplayNames.Clear();
            TargetProtocolOptions.Clear();

            string defaultLabel = CurrentDocument?.IsLivePhoto == false
                ? ResourceService.GetString("EditPage_TargetProtocolDefaultCreate")
                : ResourceService.GetString("EditPage_TargetProtocolKeep");
            TargetProtocolDisplayNames.Add(defaultLabel);
            TargetProtocolOptions.Add(new BatchSelectOption { Id = 0, DisplayName = defaultLabel });

            int idx = 1;
            foreach (TargetProtocol proto in OutputProfileResolver.SupportedTargetProtocols)
            {
                string displayName = GetTargetProtocolDisplayName(proto);
                TargetProtocolDisplayNames.Add(displayName);
                TargetProtocolOptions.Add(new BatchSelectOption
                {
                    Id = idx++,
                    DisplayName = displayName,
                    Hint = GetTargetProtocolHint(proto)
                });
            }

            SelectedTargetProtocolIndex = Math.Clamp(oldProtoIdx, 0, Math.Max(0, TargetProtocolDisplayNames.Count - 1));
            RefreshAvailableTargetFormats(CurrentDraft.TargetProtocol, CurrentDraft.TargetMediaFormat);
        }
        finally
        {
            _isSyncingSelectors = prev;
        }
    }

    public void SyncSelectorsFromDraft()
    {
        bool prev = _isSyncingSelectors;
        _isSyncingSelectors = true;
        try
        {
            int protoIdx = 0;
            if (CurrentDraft.TargetProtocol is { } targetProto)
            {
                for (int i = 0; i < OutputProfileResolver.SupportedTargetProtocols.Count; i++)
                {
                    if (OutputProfileResolver.SupportedTargetProtocols[i] == targetProto)
                    {
                        protoIdx = i + 1;
                        break;
                    }
                }
            }
            SelectedTargetProtocolIndex = protoIdx;
            RefreshAvailableTargetFormats(CurrentDraft.TargetProtocol, CurrentDraft.TargetMediaFormat);
        }
        finally
        {
            _isSyncingSelectors = prev;
        }
    }

    private void RefreshAvailableTargetFormats(TargetProtocol? requestedProtocol, OutputMediaFormat? currentFormat)
    {
        bool prev = _isSyncingSelectors;
        _isSyncingSelectors = true;
        try
        {
            TargetFormatDisplayNames.Clear();
            _availableTargetFormats.Clear();
            TargetFormatDisplayNames.Add(ResourceService.GetString("EditPage_TargetFormatKeep"));

            TargetProtocol effectiveProto = requestedProtocol ?? ResolveFallbackTargetProtocol();
            foreach (OutputMediaFormat fmt in OutputProfileResolver.GetSupportedFormatsForProtocol(effectiveProto))
            {
                _availableTargetFormats.Add(fmt);
                TargetFormatDisplayNames.Add(GetOutputFormatDisplayName(fmt));
            }

            int formatIdx = 0;
            if (currentFormat.HasValue)
            {
                int found = _availableTargetFormats.IndexOf(currentFormat.Value);
                if (found >= 0)
                    formatIdx = found + 1;
            }
            SelectedTargetFormatIndex = formatIdx;
        }
        finally
        {
            _isSyncingSelectors = prev;
        }
    }

    private TargetProtocol ResolveFallbackTargetProtocol()
    {
        if (CurrentDocument == null)
            return TargetProtocol.GoogleMotionPhotoV2;
        return OutputProfileResolver.ResolveEffective(
            CurrentDocument,
            CurrentDraft with { TargetProtocol = null, TargetMediaFormat = null }).TargetProtocol;
    }

    private void CommitTargetOutputFromSelectors()
    {
        TargetProtocol? proto = SelectedTargetProtocolIndex > 0 &&
                                SelectedTargetProtocolIndex <= OutputProfileResolver.SupportedTargetProtocols.Count
            ? OutputProfileResolver.SupportedTargetProtocols[SelectedTargetProtocolIndex - 1]
            : null;
        OutputMediaFormat? fmt = SelectedTargetFormatIndex > 0 &&
                                 SelectedTargetFormatIndex <= _availableTargetFormats.Count
            ? _availableTargetFormats[SelectedTargetFormatIndex - 1]
            : null;
        _draftStore.Commit(CurrentDraft.WithTargetOutput(proto, fmt));
    }

    // ══════════════════════════════════════════════════════════════
    //  输出方案摘要与门控属性
    // ══════════════════════════════════════════════════════════════

    public bool IsVideoReencodeRequired => _draftStore.Evaluation.RequiresVideoReencode;
    public bool ShowHdrSdrCoverWarning => _draftStore.Evaluation.WillDegradeHdrCoverToSdr;

    public string HeaderDraftBadgeText =>
        _draftStore.IsDirty ? ResourceService.Format("EditPage_DraftPendingCount", _draftStore.PendingChangeCount) : string.Empty;

    public string SaveLiveLabel => ResourceService.GetString(
        _host.IsSelectedLivePhoto ? "EditPage_SaveLiveCopy" : "EditPage_CreateLivePhotoBtn");

    public string ExtractOriginalLabel => ResourceService.GetString("EditPage_ExtractOriginalLabel");
    public string ExportAssetsLabel => ResourceService.GetString("EditPage_ExportAssetsLabel");
    public string ReplaceNumberedLabel => ResourceService.GetString("EditPage_ReplaceNumberedLabel");
    public string ExportCoverSlotLabel => ResourceService.GetString("EditPage_SlotExportCover");
    public string ReplaceSlotLabel => ResourceService.GetString("EditPage_SlotReplace");
    public string ExtractVideoSlotLabel => ResourceService.GetString("EditPage_SlotExportVideo");

    public bool HasOriginalMotion =>
        _host.IsSelectedFileVideo || (_host.IsSelectedLivePhoto && !_host.IsSelectedPairIncomplete);

    public bool IsExportMenuEnabled =>
        _host.HasDocument &&
        (_host.HasEffectiveLivePhoto || _host.Timeline.HasTimelineFrames || _host.HasEffectiveCoverPhoto);

    public bool CanSaveCopy => _host.HasEffectiveLivePhoto && !IsPickerOrExportBusy;

    public bool CanExportCurrentFrame =>
        !IsPickerOrExportBusy &&
        _host.HasDocument &&
        (_host.HasEffectiveLivePhoto || _host.Timeline.HasTimelineFrames || _host.HasEffectiveCoverPhoto);

    public bool CanExportMultiFrame =>
        !IsPickerOrExportBusy &&
        _host.HasEffectiveMotionVideo &&
        _host.Timeline.HasTimelineFrames;

    public bool CanExportCoverPhotoSlot =>
        _host.HasDocument &&
        _host.HasEffectiveCoverPhoto &&
        !_host.IsSelectedPairIncomplete &&
        !IsPickerOrExportBusy;

    public bool CanExtractMotionVideoSlot =>
        _host.HasDocument &&
        !_host.IsSelectedPairIncomplete &&
        _host.HasEffectiveMotionVideo &&
        !IsPickerOrExportBusy;

    public string EncodingStrategyText
    {
        get
        {
            if (CurrentDocument == null)
                return string.Empty;
            var eval = _draftStore.Evaluation;
            if (!eval.RequiresVideoReencode)
                return ResourceService.GetString("EditPage_EncodingRemuxCopyShort");

            var reasons = new List<string>();
            if (eval.HasTrimChange) reasons.Add(ResourceService.GetString("EditPage_ReencodeReasonTrim"));
            if (eval.HasTransformChange) reasons.Add(ResourceService.GetString("EditPage_ReencodeReasonTransform"));
            if (eval.HasAudioChange) reasons.Add(ResourceService.GetString("EditPage_ReencodeReasonAudio"));
            if (eval.HasFrameEdits) reasons.Add(ResourceService.GetString("EditPage_ReencodeReasonFrames"));
            if (eval.RequiresFormatTranscode) reasons.Add(ResourceService.GetString("EditPage_ReencodeReasonFormat"));

            string baseText = ResourceService.GetString("EditPage_EncodingReencodeShort");
            if (reasons.Count == 0)
                return baseText;
            string sep = ResourceService.GetString("EditPage_ReencodeReasonSep");
            return ResourceService.Format("EditPage_EncodingReencodeWithReasonsFmt", baseText, string.Join(sep, reasons));
        }
    }

    public string OutputFormSummaryText
    {
        get
        {
            if (CurrentDocument == null)
                return string.Empty;
            OutputProfile profile = OutputProfileResolver.ResolveEffective(CurrentDocument, CurrentDraft);
            string imgExt = OutputProfileResolver.GetRecommendedOutputExtension(profile).ToUpperInvariant();
            string vidExt = profile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".MOV" : ".MP4";
            bool isDual = profile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile;
            string formLabel = ResourceService.GetString(isDual ? "EditPage_BadgeDualFile" : "EditPage_BadgeSingleFile");
            return $"{formLabel} ({imgExt} + {vidExt})";
        }
    }

    public string OutputFileNamePreviewText
    {
        get
        {
            if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath))
                return string.Empty;
            OutputProfile profile = OutputProfileResolver.ResolveEffective(CurrentDocument, CurrentDraft);
            string stem = Path.GetFileNameWithoutExtension(CurrentDocument.PrimaryPath);
            string suffix = _host.IsComposingLivePhoto
                ? "_live"
                : (_draftStore.Evaluation.HasCoverChange ? "_cover" : "_edited");
            string imgExt = OutputProfileResolver.GetRecommendedOutputExtension(profile);
            string vidExt = profile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
            bool isDual = profile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile;
            return isDual ? $"{stem}{suffix}{imgExt} + {vidExt}" : $"{stem}{suffix}{imgExt}";
        }
    }

    public void RefreshOutputSummary()
    {
        RebuildDraftChangePills();
        OnPropertyChanged(nameof(HeaderDraftBadgeText));
        OnPropertyChanged(nameof(HasDraftChangePills));
        OnPropertyChanged(nameof(IsVideoReencodeRequired));
        OnPropertyChanged(nameof(ShowHdrSdrCoverWarning));
        OnPropertyChanged(nameof(EncodingStrategyText));
        OnPropertyChanged(nameof(OutputFormSummaryText));
        OnPropertyChanged(nameof(OutputFileNamePreviewText));
        OnPropertyChanged(nameof(SaveLiveLabel));
        OnPropertyChanged(nameof(HasOriginalMotion));
        OnPropertyChanged(nameof(IsExportMenuEnabled));
        OnPropertyChanged(nameof(CanSaveCopy));
        OnPropertyChanged(nameof(CanExportCurrentFrame));
        OnPropertyChanged(nameof(CanExportMultiFrame));
        OnPropertyChanged(nameof(CanExportCoverPhotoSlot));
        OnPropertyChanged(nameof(CanExtractMotionVideoSlot));
    }

    public void NotifyLanguageChanged()
    {
        RebuildLocalizedTargetSelectors();
        OnPropertyChanged(nameof(ExtractOriginalLabel));
        OnPropertyChanged(nameof(ExportAssetsLabel));
        OnPropertyChanged(nameof(ReplaceNumberedLabel));
        OnPropertyChanged(nameof(ExportCoverSlotLabel));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(ExtractVideoSlotLabel));
        if (IsShowingSaveComplete && !string.IsNullOrWhiteSpace(LastExportOutputFilePath))
            ExportProgressText = ResourceService.Format("EditPage_SavedFileFmt", Path.GetFileName(LastExportOutputFilePath));
        RefreshOutputSummary();
    }

    private void RebuildDraftChangePills()
    {
        DraftChangePills.Clear();
        var eval = _draftStore.Evaluation;
        bool gpsStripped = _host.PhotoInfo.IsGpsPrivacyStripped;
        bool cameraStripped = _host.PhotoInfo.IsCameraPrivacyStripped;
        bool privacyPillEmitted = false;

        foreach (EditDraftChangeKind kind in eval.ChangeKinds)
        {
            if (kind is EditDraftChangeKind.StripGps or EditDraftChangeKind.StripCameraModel)
            {
                if (!privacyPillEmitted)
                {
                    EmitPrivacyPill(gpsStripped, cameraStripped);
                    privacyPillEmitted = true;
                }
                continue;
            }

            if (kind == EditDraftChangeKind.PhotoMetadata)
            {
                if ((gpsStripped || cameraStripped) && !privacyPillEmitted)
                {
                    EmitPrivacyPill(gpsStripped, cameraStripped);
                    privacyPillEmitted = true;
                }

                if (HasNonPrivacyPhotoMetadataChanges(gpsStripped, cameraStripped))
                    DraftChangePills.Add(ResourceService.GetString("EditPage_InfoMetadataChanged"));
                continue;
            }

            string text = FormatDraftChangePill(kind);
            if (!string.IsNullOrWhiteSpace(text))
                DraftChangePills.Add(text);
        }
    }

    private void EmitPrivacyPill(bool gpsStripped, bool cameraStripped)
    {
        if (gpsStripped && cameraStripped)
            DraftChangePills.Add(ResourceService.GetString("EditPage_DraftPillPrivacyStripAll"));
        else if (gpsStripped)
            DraftChangePills.Add(ResourceService.GetString("EditPage_DraftPillStripGps"));
        else if (cameraStripped)
            DraftChangePills.Add(ResourceService.GetString("EditPage_DraftPillStripCamera"));
    }

    private bool HasNonPrivacyPhotoMetadataChanges(bool gpsStripped, bool cameraStripped)
    {
        var changes = PhotoMetadata.ReadChanges(CurrentDraft.PhotoMetadataChanges);
        foreach (var (field, value) in changes)
        {
            if (gpsStripped && value is null && PhotoMetadata.GpsFields.Contains(field))
                continue;
            if (cameraStripped && value is null && PhotoMetadata.CameraFields.Contains(field))
                continue;
            return true;
        }
        return false;
    }

    private string FormatDraftChangePill(EditDraftChangeKind kind) => kind switch
    {
        EditDraftChangeKind.CoverFrame => _host.Cover.CoverFollowsFrame ? _host.Cover.CurrentCoverStatusText : _host.Cover.CoverLocationLabel,
        EditDraftChangeKind.ReplacedCover => ResourceService.GetString("EditPage_DraftPillReplacedCover"),
        EditDraftChangeKind.ReplacedVideo => ResourceService.GetString("EditPage_DraftPillReplacedVideo"),
        EditDraftChangeKind.TargetProtocol => ResourceService.GetString("EditPage_DraftPillProtocol"),
        EditDraftChangeKind.TargetFormat => ResourceService.GetString("EditPage_DraftPillFormat"),
        EditDraftChangeKind.Rotation => ResourceService.Format("EditPage_DraftPillRotation", CurrentDraft.RotationDegrees),
        EditDraftChangeKind.FlipHorizontal => ResourceService.GetString("EditPage_DraftPillFlipH"),
        EditDraftChangeKind.RemoveAudio => ResourceService.GetString("EditPage_DraftPillMuteAudio"),
        EditDraftChangeKind.AudioVolume => ResourceService.Format("EditPage_DraftPillVolume", CurrentDraft.VolumePercent),
        EditDraftChangeKind.ClipAudio => ResourceService.GetString("EditPage_DraftPillClipAudio"),
        EditDraftChangeKind.CaptureDateTime => ResourceService.GetString("EditPage_DraftPillDateTime"),
        EditDraftChangeKind.Trim => ResourceService.GetString("EditPage_DraftPillTrim"),
        EditDraftChangeKind.TimelineClips => ResourceService.Format("EditPage_DraftPillTimelineClipsFmt", CurrentDraft.VideoClips.Count),
        EditDraftChangeKind.CanvasFitMode => ResourceService.GetString("EditPage_DraftPillCanvasFit"),
        _ => kind.ToString()
    };

    // ══════════════════════════════════════════════════════════════
    //  保存副本 / 另存为 / 导出命令（含防重入对话框守卫）
    // ══════════════════════════════════════════════════════════════

    private bool TryEnterPickerGuard()
    {
        if (IsPickerOrExportBusy)
            return false;
        SetPickerBusy(true);
        return true;
    }

    private void SetPickerBusy(bool busy)
    {
        if (_isPickerBusy == busy)
            return;
        _isPickerBusy = busy;
        NotifyExportStateChanged();
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        var doc = CurrentDocument;
        if (doc == null || !CanSaveCopy || !TryEnterPickerGuard())
            return;

        string? outputPath;
        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;
            if (doc.MediaKind != EditMediaKind.ImageSequence && !File.Exists(doc.PrimaryPath))
            {
                EditTimelineViewModel.ShowFrameImageUnavailable(doc.PrimaryPath);
                return;
            }

            string sourceDir = Path.GetDirectoryName(doc.PrimaryPath)!;
            string stem = Path.GetFileNameWithoutExtension(doc.PrimaryPath);
            OutputProfile targetProfile = OutputProfileResolver.ResolveEffective(doc, CurrentDraft);
            string ext = OutputProfileResolver.GetRecommendedOutputExtension(targetProfile);
            string suffix = _host.IsComposingLivePhoto
                ? "_live"
                : (_draftStore.Evaluation.HasCoverChange ? "_cover" : "_edited");
            string? companionVideoExt = targetProfile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile
                ? (targetProfile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4")
                : null;
            outputPath = PathHelper.FindAvailableFilePath(sourceDir, $"{stem}{suffix}{ext}", companionExtension: companionVideoExt);
        }
        finally
        {
            SetPickerBusy(false);
        }

        if (!string.IsNullOrWhiteSpace(outputPath))
            await SaveCopyToPathAsync(outputPath, overwriteExisting: false);
    }

    [RelayCommand]
    public async Task SaveAsAsync()
    {
        var doc = CurrentDocument;
        if (doc == null || !CanSaveCopy || !TryEnterPickerGuard())
            return;

        string? targetPath;
        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;
            if (doc.MediaKind != EditMediaKind.ImageSequence && !File.Exists(doc.PrimaryPath))
            {
                EditTimelineViewModel.ShowFrameImageUnavailable(doc.PrimaryPath);
                return;
            }

            OutputProfile targetProfile = OutputProfileResolver.ResolveEffective(doc, CurrentDraft);
            string ext = OutputProfileResolver.GetRecommendedOutputExtension(targetProfile);
            string stem = Path.GetFileNameWithoutExtension(doc.PrimaryPath);
            string suffix = _host.IsComposingLivePhoto
                ? "_live"
                : (_draftStore.Evaluation.HasCoverChange ? "_cover" : "_edited");

            targetPath = await FilePickerService.Instance.SaveFileAsync(
                $"{stem}{suffix}{ext}",
                ResourceService.GetString("EditPage_SaveAs.Label"),
                [new FilePickerFileType($"Live Photo ({ext.ToUpperInvariant()})") { Patterns = [$"*{ext}"] }]);
        }
        finally
        {
            SetPickerBusy(false);
        }

        if (!string.IsNullOrWhiteSpace(targetPath))
            await SaveCopyToPathAsync(targetPath, overwriteExisting: true);
    }

    /// <summary>
    /// 直接将当前草稿安全保存为指定路径副本（绝不覆写源文件），供 UI 与自动化验证调用。
    /// </summary>
    public async Task<EditSaveResult?> SaveCopyToPathAsync(
        string outputPath,
        bool overwriteExisting = false,
        CancellationToken ct = default)
    {
        var doc = CurrentDocument;
        if (doc == null || !_host.HasEffectiveLivePhoto || IsExportInProgress)
            return null;

        var work = BatchWorkCoordinator.Instance.Work;
        using var lease = work.TryBegin("EditSave");
        if (lease == null)
            return null;

        using var stopping = ct.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, work.Token)
            : null;
        ct = stopping?.Token ?? work.Token;

        var saving = CurrentDraft;
        string saveSelection = (saving.TargetProtocol.HasValue || saving.TargetMediaFormat.HasValue)
            ? "Explicit"
            : "Default";
        using var insights = LocalInsights.Begin("EditSave", selection: saveSelection);
        var saveStopwatch = Stopwatch.StartNew();
        string? camera = EditInsightsReporter.ResolveTelemetryCamera(doc, saving);
        string? outputDir = Path.GetDirectoryName(outputPath);

        EditDraftEvaluation draftEval = saving.Evaluate(doc);
        LocalInsights.SetEditFeaturesMask(
            EditInsightsReporter.ComputeEditFeaturesMask(doc, draftEval, _host.IsComposingLivePhoto));

        BeginExportProgress(ResourceService.GetString("EditPage_SaveCopyInProgress"));
        Func<ProductOperationOutcome?>? getCaptured = null;
        try
        {
            EditSaveResult result;
            using (LocalInsights.CaptureInnerOutcome(out getCaptured))
            {
                result = await EditSavePipeline.SaveCopyAsync(new EditSaveRequest
                {
                    Document = doc,
                    Draft = saving,
                    OutputImagePath = outputPath,
                    OverwriteExisting = overwriteExisting,
                    KeepVideoStabilizationEdges = AppSettingsService.GetValue("KeepVideoStabilizationEdges", false)
                }, ct).ConfigureAwait(false);
            }

            saveStopwatch.Stop();
            EditInsightsReporter.RecordSaveSuccess(doc, result, getCaptured?.Invoke(), camera, saveStopwatch.ElapsedMilliseconds);

            _host.RunOnUi(() =>
            {
                if (ReferenceEquals(doc, CurrentDocument))
                    _draftStore.MarkSaved(saving);
            });

            EditInsightsReporter.NotifyShellFilesCreated(result.OutputImagePath, result.OutputVideoPath);
            LogService.FileOp($"SaveCopy -> '{result.OutputImagePath}'", LogLevel.Info);

            _host.RunOnUi(() => CompleteExportProgress(
                ResourceService.GetString("EditPage_SaveCopyComplete"),
                Path.GetDirectoryName(result.OutputImagePath),
                result.OutputImagePath));
            return result;
        }
        catch (Exception ex)
        {
            saveStopwatch.Stop();
            EditInsightsReporter.RecordSaveFailure(doc, saving, ex, getCaptured?.Invoke(), camera, saveStopwatch.ElapsedMilliseconds);
            LogService.FileOp($"SaveCopy failed: {ex.Message}", LogLevel.Error, ex);
            _host.RunOnUi(() => FailExportProgress(
                ResourceService.GetString("EditPage_SaveCopyFailed"),
                ex.Message,
                outputDir));
            return null;
        }
        finally
        {
            _host.RunOnUi(FinalizeExportProgress);
        }
    }

    [RelayCommand]
    public async Task ExportCoverPhotoAsync()
    {
        if (!_host.HasEffectiveCoverPhoto || !TryEnterPickerGuard())
            return;

        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;
            if (CurrentDocument is not { } doc)
            {
                NotifyGuardError(ResourceService.GetString("EditPage_GuardNotLivePhoto"));
                return;
            }

            string? videoPath = _host.Timeline.ActivePlayableVideoPath ?? await _host.GetPlayableMotionVideoAsync();
            if (_host.Cover.ResolveSelectedCoverClipImagePath() is { } image && CurrentDraft.ReplacedCoverPath == null)
            {
                string? targetPath = await PickFrameExportTargetPathAsync(doc, frame: null);
                if (string.IsNullOrWhiteSpace(targetPath) || !ReferenceEquals(doc, CurrentDocument))
                    return;

                await _exportService.ExportCurrentFrameAsync(
                    doc,
                    CurrentDraft.WithReplacedCover(image),
                    null,
                    videoPath,
                    new SingleFileExportProgressAdapter(this, targetPath),
                    explicitTargetPath: targetPath);
                return;
            }

            TimelineFrame? coverFrame = _host.Cover.ResolveCoverExportFrame();
            string? coverTargetPath = await PickFrameExportTargetPathAsync(doc, coverFrame);
            if (string.IsNullOrWhiteSpace(coverTargetPath) || !ReferenceEquals(doc, CurrentDocument))
                return;

            await _exportService.ExportCurrentFrameAsync(
                doc,
                CurrentDraft,
                coverFrame,
                videoPath,
                new SingleFileExportProgressAdapter(this, coverTargetPath),
                explicitTargetPath: coverTargetPath,
                positionMapping: null);
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    [RelayCommand]
    public async Task ExportCurrentFrameAsync()
    {
        if (!CanExportCurrentFrame || !TryEnterPickerGuard())
            return;

        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;
            if (CurrentDocument is not { } doc)
            {
                NotifyGuardError(ResourceService.GetString("EditPage_GuardNotLivePhoto"));
                return;
            }

            TimelineFrame? frame = _host.Timeline.SelectedTimelineFrame;
            string? targetPath = await PickFrameExportTargetPathAsync(doc, frame);
            if (string.IsNullOrWhiteSpace(targetPath) || !ReferenceEquals(doc, CurrentDocument))
                return;

            string? videoPath = _host.Timeline.ActivePlayableVideoPath ?? await _host.GetPlayableMotionVideoAsync();
            var mapped = _host.Timeline.CurrentTimelineProjection.MapTimelineToSource(
                _host.Timeline.PlayheadEffectiveUs,
                _host.Timeline.GetCachedTimelineFrameStartUs(),
                _host.Timeline.TotalDurationUs);
            await _exportService.ExportCurrentFrameAsync(
                doc,
                CurrentDraft,
                frame,
                videoPath,
                new SingleFileExportProgressAdapter(this, targetPath),
                explicitTargetPath: targetPath,
                positionMapping: mapped);
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    public async Task ExportCurrentFrameToPathAsync(string targetPath, CancellationToken ct = default)
    {
        string? videoPath = _host.Timeline.ActivePlayableVideoPath ?? await _host.GetPlayableMotionVideoAsync(ct: ct);
        var mapped = _host.Timeline.CurrentTimelineProjection.MapTimelineToSource(
            _host.Timeline.PlayheadEffectiveUs,
            _host.Timeline.GetCachedTimelineFrameStartUs(),
            _host.Timeline.TotalDurationUs);
        await _exportService.ExportCurrentFrameAsync(
            CurrentDocument,
            CurrentDraft,
            _host.Timeline.SelectedTimelineFrame,
            videoPath,
            new SingleFileExportProgressAdapter(this, targetPath),
            targetPath,
            ct,
            positionMapping: mapped);
    }

    [RelayCommand]
    public async Task ExportAllFramesAsync()
    {
        if (!CanExportMultiFrame || !TryEnterPickerGuard())
            return;

        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;
            string? videoPath = _host.Timeline.ActivePlayableVideoPath ?? await _host.GetPlayableMotionVideoAsync();
            var sliceSelection = _host.Timeline.SelectedFrameSliceIndices.Count > 1
                ? new EditExportService.FrameSliceSelection(
                    _host.Timeline.CurrentTimelineProjection,
                    _host.Timeline.GetCurrentEffectiveSlices(),
                    _host.Timeline.SelectedFrameSliceIndices.Order().ToArray())
                : null;
            await _exportService.ExportBatchFramesAsync(
                CurrentDocument,
                CurrentDraft,
                _host.Timeline.TimelineFrames.ToList(),
                videoPath,
                this,
                selectedFrameIndices: null,
                selection: sliceSelection);
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    [RelayCommand]
    public async Task ExportVideoAsync()
    {
        if (!CanExtractMotionVideoSlot || !TryEnterPickerGuard())
            return;

        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;
            if (CurrentDocument is not { } doc)
            {
                NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
                return;
            }

            string? videoPath = _host.Timeline.ActivePlayableVideoPath ?? await _host.GetPlayableMotionVideoAsync();
            var draft = CurrentDraft;
            bool isPureImageSeq = draft.UsesImageSequence(doc);
            string? resolvedVideoPath = ResolveExportVideoSourcePath(draft, videoPath);
            if (!isPureImageSeq && (string.IsNullOrWhiteSpace(resolvedVideoPath) || !File.Exists(resolvedVideoPath)))
            {
                NotifyGuardError(ResourceService.GetString("EditPage_GuardNoVideoSource"));
                return;
            }

            string? targetPath = await PickVideoExportTargetPathAsync(doc);
            if (string.IsNullOrWhiteSpace(targetPath) || !ReferenceEquals(doc, CurrentDocument))
                return;

            await _exportService.ExportVideoAsync(
                doc,
                draft,
                videoPath,
                new SingleFileExportProgressAdapter(this, targetPath),
                explicitTargetPath: targetPath);
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    public async Task ExportVideoToPathAsync(string targetPath, CancellationToken ct = default)
    {
        string? videoPath = _host.Timeline.ActivePlayableVideoPath ?? await _host.GetPlayableMotionVideoAsync(ct: ct);
        await _exportService.ExportVideoAsync(
            CurrentDocument,
            CurrentDraft,
            videoPath,
            new SingleFileExportProgressAdapter(this, targetPath),
            targetPath,
            ct);
    }

    [RelayCommand]
    public async Task ExportGifAsync()
    {
        if (!CanExportMultiFrame || !TryEnterPickerGuard())
            return;

        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;
            await _exportService.ExportGifAsync(
                CurrentDocument,
                CurrentDraft,
                _host.Timeline.TimelineFrames,
                _host.Timeline.ActivePlayableVideoPath,
                this);
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    [RelayCommand]
    public async Task ExportAssetsAsync()
    {
        if (!CanSaveCopy || CurrentDocument is not { } doc || !TryEnterPickerGuard())
            return;

        try
        {
            if (!await EnsureAssetsAvailableInternalAsync())
                return;

            string? parent = await FilePickerService.Instance.PickFolderAsync(ExportAssetsLabel);
            if (parent == null || !ReferenceEquals(doc, CurrentDocument))
                return;

            var draft = CurrentDraft;
            BeginExportProgress(ResourceService.GetString("EditPage_ExportAssetsInProgress"));
            try
            {
                var frame = _host.Cover.ResolveCoverExportFrame();
                string? image = _host.Cover.ResolveSelectedCoverClipImagePath();
                string? source = await _host.GetPlayableMotionVideoAsync(doc);
                string output = await _exportService.ExportAssetsAsync(
                    doc,
                    draft,
                    frame,
                    image,
                    source,
                    parent);
                CompleteExportProgress(ResourceService.GetString("EditPage_ExportAssetsComplete"), output, outputFilePath: null);
            }
            catch (Exception ex)
            {
                FailExportProgress(ResourceService.GetString("EditPage_ExportAssetsFailed"), ex.Message);
            }
            finally
            {
                FinalizeExportProgress();
            }
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    /// <summary>
    /// 提取原始动态视频（绝不在弹出保存对话框前显示进度旋转器，同时全程持有防重入守卫）。
    /// </summary>
    [RelayCommand]
    public async Task ExtractOriginalMotionAsync()
    {
        if (!HasOriginalMotion || CurrentDocument is not { } doc || !TryEnterPickerGuard())
            return;

        try
        {
            string? path = await _host.GetOriginalMotionAsync(doc, CancellationToken.None);
            if (path == null || !ReferenceEquals(doc, CurrentDocument))
            {
                if (path == null)
                    FailExportProgress(
                        ResourceService.GetString("EditPage_ExtractOriginalFailed"),
                        ResourceService.GetString("EditPage_ExtractOriginalUnavailable"));
                return;
            }

            string ext = Path.GetExtension(path);
            string? dest = await FilePickerService.Instance.SaveFileAsync(
                Path.GetFileNameWithoutExtension(doc.PrimaryPath) + "_original" + ext,
                ExtractOriginalLabel,
                [new FilePickerFileType(ext) { Patterns = ["*" + ext] }]);
            if (dest == null || !ReferenceEquals(doc, CurrentDocument))
                return;

            BeginExportProgress(ResourceService.GetString("EditPage_ExtractOriginalInProgress"));
            try
            {
                SourceFileOverwriteGuard.EnsureNotSourceOverwrite(dest, doc, CurrentDraft);
                await EditExportService.CopyOriginalAsync(path, dest, CancellationToken.None);
                CompleteExportProgress(
                    ResourceService.GetString("EditPage_ExtractOriginalComplete"),
                    Path.GetDirectoryName(dest),
                    dest);
            }
            catch (Exception ex)
            {
                FailExportProgress(ResourceService.GetString("EditPage_ExtractOriginalFailed"), ex.Message);
            }
            finally
            {
                FinalizeExportProgress();
            }
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    [RelayCommand]
    public async Task ReplaceNumberedFramesAsync()
    {
        if (!_host.Timing.CanSortFrameSequence || !TryEnterPickerGuard())
            return;

        try
        {
            var original = CurrentDraft;
            var files = await FilePickerService.Instance.PickFilesAsync(
                ResourceService.GetString("EditPage_ReplaceNumberedPickerTitle"),
                [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"]
                }]);
            if (ReferenceEquals(original, CurrentDraft))
                await ApplyNumberedFramesInternalAsync(files);
        }
        finally
        {
            SetPickerBusy(false);
        }
    }

    public Task ApplyNumberedFramesAsync(IReadOnlyList<string> files)
    {
        if (IsExportInProgress)
            return Task.CompletedTask;
        return ApplyNumberedFramesInternalAsync(files);
    }

    private async Task ApplyNumberedFramesInternalAsync(IReadOnlyList<string> files)
    {
        if (!_host.Timing.CanSortFrameSequence || IsExportInProgress || files.Count == 0)
            return;

        var before = _host.Timeline.EffectiveVideoClips;
        var matched = new Dictionary<int, string>();
        foreach (string path in files)
        {
            string stem = Path.GetFileNameWithoutExtension(path);
            int pos = stem.Length;
            while (pos > 0 && char.IsAsciiDigit(stem[pos - 1]))
                pos--;
            if (!int.TryParse(stem.AsSpan(pos), out int n) || n < 1 || n > before.Count || !matched.TryAdd(n, path))
            {
                NotifyGuardError(ResourceService.Format(
                    "EditPage_ReplaceNumberedInvalidFmt",
                    Path.GetFileName(path),
                    before.Count));
                return;
            }
        }

        if (!await _host.ValidateIncomingImagesAsync(files) || !ReferenceEquals(_host.Timeline.EffectiveVideoClips, before))
            return;

        var next = before.ToBuilder();
        foreach (var (n, file) in matched)
            next[n - 1] = next[n - 1] with { FrameImagePath = file };

        _host.Timeline.CommitImageSequence(next.ToImmutable(), _host.Timeline.EffectiveAudioClips);
        NotificationService.Instance.ShowInAppBanner(
            ResourceService.GetString("EditPage_ReplaceNumberedBannerTitle"),
            ResourceService.Format("EditPage_ReplaceNumberedBannerBodyFmt", matched.Count, before.Count - matched.Count),
            InAppBannerSeverity.Informational);
    }

    // Resolve missing inputs as one undoable change. Cancelling never commits a partial relink.
    internal async Task<bool> EnsureAssetsAvailableAsync()
    {
        if (IsExportInProgress)
            return false;
        return await EnsureAssetsAvailableInternalAsync();
    }

    private async Task<bool> EnsureAssetsAvailableInternalAsync()
    {
        if (CurrentDocument is not { } doc || IsExportInProgress)
            return false;

        var before = CurrentDraft;
        var next = before;
        while (true)
        {
            try
            {
                next.ValidateAssets(doc);
                break;
            }
            catch (FileNotFoundException missing) when (!string.IsNullOrEmpty(missing.FileName))
            {
                string old = missing.FileName;
                bool video = EditViewModel.IsSupportedVideoExtension(Path.GetExtension(old));
                string name = Path.GetFileName(old);
                string? path = await FilePickerService.Instance.PickFileAsync(
                    ResourceService.Format("EditPage_RelinkMissingFilePickerTitleFmt", name),
                    video
                        ? [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterVideos")) { Patterns = ["*.mov", "*.mp4"] }]
                        : [new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterImages"))
                        {
                            Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif", "*.png", "*.webp", "*.bmp"]
                        }]);

                if (path == null || !ReferenceEquals(before, CurrentDraft) || !ReferenceEquals(doc, CurrentDocument))
                    return false;

                if (video)
                {
                    var probe = await NativeMediaService.TryProbeVideoAsync(path);
                    if (!probe.Succeeded || probe.Facts is not { DurationSeconds: > 0 })
                    {
                        NotifyGuardError(ResourceService.GetString("EditPage_GuardCannotReadVideoEditsKept"));
                        return false;
                    }
                }
                else if (!await _host.ValidateIncomingImagesAsync([path]))
                {
                    return false;
                }

                if (!ReferenceEquals(before, CurrentDraft) || !ReferenceEquals(doc, CurrentDocument))
                    return false;

                if (next.VideoClips.Count == 0 && next.UsesImageSequence(doc))
                {
                    next = next.WithTimelineClips(
                        _host.Timeline.EffectiveVideoClips,
                        _host.Timeline.EffectiveAudioClips,
                        audioTrackExplicitlyCleared: false);
                }

                next = next.RelinkAsset(old, path);
            }
        }

        if (!ReferenceEquals(next, before))
        {
            _draftStore.Commit(next);
            _host.Timeline.NotifyClipBindingsChanged();
            _host.RefreshCurrentCanvasPreview();
        }
        return true;
    }

    internal Task ExportCoverSnapshotAsync(
        EditDocument doc,
        EditDraftState draft,
        TimelineFrame? frame,
        string? video,
        string path) =>
        _exportService.ExportCoverSnapshotAsync(doc, draft, frame, video, path);

    [RelayCommand]
    public void OpenExportOutputFolder()
    {
        if (!string.IsNullOrWhiteSpace(LastExportOutputFilePath) && File.Exists(LastExportOutputFilePath))
        {
            FilePickerService.Instance.RevealFileInExplorer(LastExportOutputFilePath);
            return;
        }
        if (!string.IsNullOrEmpty(LastExportOutputDir))
            FilePickerService.Instance.OpenFolderInExplorer(LastExportOutputDir);
    }

    [RelayCommand]
    public void LocateCurrentFileInExplorer()
    {
        string? path = CurrentDocument?.PrimaryPath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            FilePickerService.Instance.RevealFileInExplorer(path);
    }

    [RelayCommand]
    public void LocateVideoInExplorer()
    {
        if (CurrentDocument == null)
            return;
        string? path = !string.IsNullOrEmpty(CurrentDocument.MotionPath) && File.Exists(CurrentDocument.MotionPath)
            ? CurrentDocument.MotionPath
            : CurrentDocument.PrimaryPath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            FilePickerService.Instance.RevealFileInExplorer(path);
    }

    // ══════════════════════════════════════════════════════════════
    //  导出进度状态机 & IEditExportProgressNotifier
    // ══════════════════════════════════════════════════════════════

    [ObservableProperty] private bool _isShowingSaveComplete;
    [ObservableProperty] private bool _isExporting;
    [ObservableProperty] private string _exportProgressText = string.Empty;
    [ObservableProperty] private string _progressPrefixText = string.Empty;
    [ObservableProperty] private double _exportProgressPercent;
    [ObservableProperty] private string? _lastExportOutputDir;
    [ObservableProperty] private string? _lastExportError;
    [ObservableProperty] private bool _isShowingSaveError;
    [ObservableProperty] private bool _isShowingSaveWarning;

    private string? _lastExportOutputFilePath;
    public string? LastExportOutputFilePath
    {
        get => _lastExportOutputFilePath;
        private set
        {
            if (SetProperty(ref _lastExportOutputFilePath, value))
            {
                OnPropertyChanged(nameof(ExportProgressTooltip));
                OnPropertyChanged(nameof(IsCompletionWithOutputDir));
            }
        }
    }

    public string ExportProgressTooltip =>
        !string.IsNullOrWhiteSpace(LastExportOutputFilePath)
            ? LastExportOutputFilePath
            : ExportProgressText;

    public bool IsSpinnerVisible => IsExporting && !IsShowingSaveComplete && !IsShowingSaveError && !IsShowingSaveWarning;
    public bool IsExportInProgress => IsSpinnerVisible;
    public bool IsPickerOrExportBusy => _isPickerBusy || IsExportInProgress;
    public bool IsCompletionWithOutputDir =>
        (IsShowingSaveComplete || IsShowingSaveError || IsShowingSaveWarning) &&
        (!string.IsNullOrEmpty(LastExportOutputDir) || !string.IsNullOrWhiteSpace(LastExportOutputFilePath));
    public bool IsCompletionWithError => (IsShowingSaveError || IsShowingSaveWarning) && !string.IsNullOrEmpty(LastExportError);

    partial void OnIsExportingChanged(bool value) => NotifyExportStateChanged();
    partial void OnIsShowingSaveCompleteChanged(bool value) => NotifyExportStateChanged();
    partial void OnIsShowingSaveErrorChanged(bool value) => NotifyExportStateChanged();
    partial void OnIsShowingSaveWarningChanged(bool value) => NotifyExportStateChanged();
    partial void OnExportProgressTextChanged(string value) => OnPropertyChanged(nameof(ExportProgressTooltip));
    partial void OnLastExportOutputDirChanged(string? value) => OnPropertyChanged(nameof(IsCompletionWithOutputDir));
    partial void OnLastExportErrorChanged(string? value) => OnPropertyChanged(nameof(IsCompletionWithError));

    public void ClearCompletionBannerIfIdle()
    {
        if (!IsExportInProgress)
            LastExportOutputFilePath = null;
        if (IsExporting && !IsExportInProgress)
        {
            IsExporting = false;
            IsShowingSaveComplete = IsShowingSaveError = IsShowingSaveWarning = false;
            LastExportOutputDir = LastExportError = null;
            ExportProgressText = string.Empty;
        }
    }

    private void NotifyExportStateChanged()
    {
        OnPropertyChanged(nameof(IsSpinnerVisible));
        OnPropertyChanged(nameof(IsExportInProgress));
        OnPropertyChanged(nameof(IsPickerOrExportBusy));
        OnPropertyChanged(nameof(IsCompletionWithOutputDir));
        OnPropertyChanged(nameof(IsCompletionWithError));
        OnPropertyChanged(nameof(CanSaveCopy));
        OnPropertyChanged(nameof(CanExportCurrentFrame));
        OnPropertyChanged(nameof(CanExportMultiFrame));
        OnPropertyChanged(nameof(CanExportCoverPhotoSlot));
        OnPropertyChanged(nameof(CanExtractMotionVideoSlot));
        ExportBusyChanged?.Invoke();
    }

    public void BeginExportProgress(string progressText, string? progressPrefix = null)
    {
        IsShowingSaveComplete = false;
        IsShowingSaveError = false;
        IsShowingSaveWarning = false;
        LastExportOutputDir = null;
        LastExportOutputFilePath = null;
        LastExportError = null;
        ExportProgressPercent = 0.0;
        ProgressPrefixText = progressPrefix ?? string.Empty;
        ExportProgressText = progressText;
        IsExporting = true;
    }

    public void CompleteExportProgress(string completionText, string? outputDir, string? outputFilePath = null)
    {
        IsShowingSaveComplete = true;
        IsShowingSaveError = false;
        IsShowingSaveWarning = false;
        string? normalizedFilePath = string.IsNullOrWhiteSpace(outputFilePath) ? null : outputFilePath;
        LastExportOutputFilePath = normalizedFilePath;
        ExportProgressText = normalizedFilePath != null
            ? ResourceService.Format("EditPage_SavedFileFmt", Path.GetFileName(normalizedFilePath))
            : completionText;
        ProgressPrefixText = string.Empty;
        LastExportOutputDir = !string.IsNullOrWhiteSpace(outputDir)
            ? outputDir
            : (normalizedFilePath != null ? Path.GetDirectoryName(normalizedFilePath) : null);
    }

    public void FailExportProgress(string failureText, string errorMessage, string? outputDir = null)
    {
        IsShowingSaveError = true;
        IsShowingSaveWarning = false;
        IsShowingSaveComplete = false;
        IsExporting = true;
        LastExportOutputFilePath = null;
        ExportProgressText = failureText;
        ProgressPrefixText = string.Empty;
        LastExportError = errorMessage;
        LastExportOutputDir = outputDir;
    }

    public void ShowExportGuardError(string errorText)
    {
        IsShowingSaveError = true;
        IsShowingSaveWarning = false;
        IsShowingSaveComplete = false;
        IsExporting = true;
        LastExportOutputFilePath = null;
        ExportProgressText = errorText;
        ProgressPrefixText = string.Empty;
        LastExportError = null;
        LastExportOutputDir = null;
    }

    public void FinalizeExportProgress()
    {
        if (!IsShowingSaveComplete && !IsShowingSaveError && !IsShowingSaveWarning)
        {
            IsExporting = false;
            ExportProgressText = string.Empty;
            ProgressPrefixText = ResourceService.GetString("EditPage_ExportProgressPrefixLabel");
        }
        ExportProgressPercent = 0.0;
    }

    public void NotifyBegin(string progressText, string? progressPrefix = null) =>
        _host.RunOnUi(() => BeginExportProgress(progressText, progressPrefix));

    public void NotifyProgress(int completed, int total) =>
        _host.RunOnUi(() =>
        {
            if (!IsShowingSaveComplete)
            {
                ExportProgressText = $"{completed}/{total}";
                ExportProgressPercent = total > 0 ? (double)completed / total * 100.0 : 0.0;
            }
        });

    public void NotifyComplete(string completionText, string? outputDir) =>
        _host.RunOnUi(() => CompleteExportProgress(completionText, outputDir, outputFilePath: null));

    public void NotifyComplete(string completionText, string? outputDir, string? outputFilePath) =>
        _host.RunOnUi(() => CompleteExportProgress(completionText, outputDir, outputFilePath));

    public void NotifyFailure(string failureText, string errorMessage, string? outputDir = null) =>
        _host.RunOnUi(() => FailExportProgress(failureText, errorMessage, outputDir));

    public void NotifyWarning(string message, string? outputDir) =>
        _host.RunOnUi(() =>
        {
            IsShowingSaveComplete = false;
            IsShowingSaveError = false;
            IsShowingSaveWarning = true;
            IsExporting = true;
            LastExportOutputFilePath = null;
            ExportProgressText = ResourceService.GetString("EditPage_ExportCleanupWarning");
            ProgressPrefixText = string.Empty;
            LastExportError = message;
            LastExportOutputDir = outputDir;
        });

    private static Task<string?> PickFrameExportTargetPathAsync(EditDocument doc, TimelineFrame? frame)
    {
        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "photo");
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "photo";

        string suggestedName;
        if (frame == null)
            suggestedName = $"{baseName}_cover";
        else if (frame.IsStillPhoto)
            suggestedName = frame.FrameIndex >= 0 ? $"{baseName}_frame{frame.FrameIndex + 1}" : $"{baseName}_still";
        else if (frame.IsOriginalPhoto)
            suggestedName = $"{baseName}_original";
        else
            suggestedName = frame.FrameIndex >= 0 ? $"{baseName}_frame{frame.FrameIndex + 1}" : $"{baseName}_frame";

        return FilePickerService.Instance.SaveFileAsync(
            suggestedName + ".jpg",
            ResourceService.GetString("EditPage_ExportFrame.Text"),
            [
                new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterJpeg")) { Patterns = ["*.jpg", "*.jpeg"] },
                new FilePickerFileType(ResourceService.GetString("EditPage_PickerFilterHeic")) { Patterns = ["*.heic"] }
            ]);
    }

    private static Task<string?> PickVideoExportTargetPathAsync(EditDocument doc)
    {
        string baseName = Path.GetFileNameWithoutExtension(doc.PrimaryPath ?? "video");
        return FilePickerService.Instance.SaveFileAsync(
            baseName + ".mp4",
            ResourceService.GetString("EditPage_ExportVideo.Text"),
            [
                new FilePickerFileType(ResourceService.GetString("EditPage_ExportVideoMp4.Text")) { Patterns = ["*.mp4"] },
                new FilePickerFileType(ResourceService.GetString("EditPage_ExportVideoMov.Text")) { Patterns = ["*.mov"] }
            ]);
    }

    private static string? ResolveExportVideoSourcePath(EditDraftState draft, string? playableVideoPath)
    {
        if (!string.IsNullOrWhiteSpace(draft.ReplacedVideoPath))
            return draft.ReplacedVideoPath;
        if (!string.IsNullOrWhiteSpace(playableVideoPath))
            return playableVideoPath;
        if (!string.IsNullOrWhiteSpace(draft.ExternalVideoSource))
            return draft.ExternalVideoSource;

        return draft.AudioClips
            .FirstOrDefault(a => !a.IsSilenceSpacer && !a.IsMuted && !string.IsNullOrWhiteSpace(a.AssetPath) && File.Exists(a.AssetPath))
            ?.AssetPath;
    }

    private sealed class SingleFileExportProgressAdapter : IEditExportProgressNotifier
    {
        private readonly EditOutputAndExportViewModel _owner;
        private readonly string _outputFilePath;

        public SingleFileExportProgressAdapter(EditOutputAndExportViewModel owner, string outputFilePath)
        {
            _owner = owner;
            _outputFilePath = outputFilePath;
        }

        public void NotifyBegin(string progressText, string? progressPrefix = null) =>
            _owner.NotifyBegin(progressText, progressPrefix);

        public void NotifyProgress(int completed, int total) =>
            _owner.NotifyProgress(completed, total);

        public void NotifyComplete(string completionText, string? outputDir) =>
            _owner.NotifyComplete(completionText, outputDir, _outputFilePath);

        public void NotifyFailure(string failureText, string errorMessage, string? outputDir = null) =>
            _owner.NotifyFailure(failureText, errorMessage, outputDir);

        public void NotifyWarning(string message, string? outputDir) =>
            _owner.NotifyWarning(message, outputDir);

        public void NotifyGuardError(string errorText) =>
            _owner.NotifyGuardError(errorText);

        public void NotifyFinalize() =>
            _owner.NotifyFinalize();
    }

    public void NotifyGuardError(string errorText) =>
        _host.RunOnUi(() => ShowExportGuardError(errorText));

    public void NotifyFinalize() =>
        _host.RunOnUi(FinalizeExportProgress);

    // ══════════════════════════════════════════════════════════════
    //  协议与格式展示名称辅助
    // ══════════════════════════════════════════════════════════════

    private static string GetTargetProtocolHint(TargetProtocol protocol) => protocol switch
    {
        TargetProtocol.GoogleMotionPhotoV2 => ResolveProtocolHint("MergePage_Protocol_V2_Hint"),
        TargetProtocol.OppoLivePhoto => ResolveProtocolHint("MergePage_Protocol_Oppo_Hint"),
        TargetProtocol.SamsungMotionPhoto => ResolveProtocolHint("MergePage_Protocol_Samsung_Hint"),
        TargetProtocol.HuaweiMovingPhoto => ResolveProtocolHint("MergePage_Protocol_Huawei_Hint"),
        TargetProtocol.VivoLivePhoto => ResolveProtocolHint("MergePage_Protocol_Vivo_Hint"),
        TargetProtocol.AppleLivePhoto => ResolveProtocolHint("MergePage_Protocol_Apple_Hint"),
        TargetProtocol.VivoLegacyDualFile => ResolveProtocolHint("MergePage_Protocol_VivoLegacy_Hint"),
        TargetProtocol.GoogleMicroVideoV1 => ResolveProtocolHint("MergePage_Protocol_V1_Hint"),
        _ => string.Empty
    };

    private static string ResolveProtocolHint(string key)
    {
        string value = ResourceService.GetString(key);
        return string.IsNullOrWhiteSpace(value) || value == key ? string.Empty : value;
    }

    private static string GetTargetProtocolDisplayName(TargetProtocol protocol) => protocol switch
    {
        TargetProtocol.GoogleMotionPhotoV2 => "Google - Motion Photo (V2)",
        TargetProtocol.OppoLivePhoto => "OPPO - O-Live Photo",
        TargetProtocol.SamsungMotionPhoto => "Samsung - Motion Photo",
        TargetProtocol.HuaweiMovingPhoto => "HUAWEI - Moving Photo",
        TargetProtocol.VivoLivePhoto => "vivo - Live Photo (X300+)",
        TargetProtocol.AppleLivePhoto => "Apple - Live Photo",
        TargetProtocol.VivoLegacyDualFile => "vivo - Live Photo (≤X200)",
        TargetProtocol.GoogleMicroVideoV1 => "Google - Micro Video (V1)",
        _ => protocol.ToString()
    };

    private static string GetOutputFormatDisplayName(OutputMediaFormat format) => format switch
    {
        OutputMediaFormat.JpegMp4 => "JPEG + MP4",
        OutputMediaFormat.JpegMov => "JPEG + MOV",
        OutputMediaFormat.HeicMp4 => "HEIC + MP4",
        OutputMediaFormat.HeicMov => "HEIC + MOV",
        OutputMediaFormat.HeicMp4Hevc => "HEIC + MP4 (H.265)",
        _ => format.ToString()
    };

    private void OnDraftDirtyStateChanged()
    {
        if (_disposed)
            return;
        OnPropertyChanged(nameof(HasDraftChangePills));
        OnPropertyChanged(nameof(HeaderDraftBadgeText));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _draftStore.DirtyStateChanged -= OnDraftDirtyStateChanged;
        _exportService.Dispose();
    }
}
