using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LivePhotoBox.Avalonia.Models;
using LivePhotoBox.Avalonia.Services;
using LivePhotoBox.Interop;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.Avalonia.ViewModels;

public sealed partial class EditViewModel
{
    private readonly EditHistoryStack _historyStack = new(maxCapacity: 50);
    private readonly List<OutputMediaFormat> _availableTargetFormats = new();
    private readonly ExternalEditSessionService _externalEditService = new();
    private bool _isSyncingDraftSelectors;
    private string? _lastDraftDocumentPath;
    private CancellationTokenSource? _videoTimelineReloadCts;
    private string? _loadedTimelineVideoPath;
    private long? _replacedVideoDurationUs;
    private VideoFacts? _replacedVideoFacts;

    [ObservableProperty] private string? _suggestedCompanionPath;
    [ObservableProperty] private bool _isTimelinePlaying;
    [ObservableProperty] private bool _isComparingOriginalCover;
    [ObservableProperty] private double _playbackCurrentSeconds;
    [ObservableProperty] private double _playbackDurationSeconds;

    private bool _isLoopPlaybackEnabled = AppSettingsService.GetValue("IsLivePhotoLoopPlayback", true);

    public IReadOnlyList<float> AudioWaveformPeaks => _frameCache.AudioWaveformPeaks;
    public event Action? AudioWaveformUpdated;

    public bool IsLoopPlaybackEnabled
    {
        get => _isLoopPlaybackEnabled;
        set
        {
            if (SetProperty(ref _isLoopPlaybackEnabled, value))
                AppSettingsService.SetValue("IsLivePhotoLoopPlayback", value);
        }
    }

    partial void OnSuggestedCompanionPathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSuggestedVideoCompanion));
        OnPropertyChanged(nameof(HasSuggestedPhotoCompanion));
        OnPropertyChanged(nameof(SuggestedCompanionBannerText));
    }

    partial void OnIsTimelinePlayingChanged(bool value) => RefreshTimelineAndCanvasBindings();
    partial void OnIsComparingOriginalCoverChanged(bool value) => RefreshTimelineAndCanvasBindings();

    public bool CanCompareOriginalCover =>
        HasDocument && !IsSelectedFileVideo && HasEffectiveLivePhoto && !IsSelectedPairIncomplete;

    public bool ShowCanvasPreviewBadge
    {
        get
        {
            if (!HasDocument) return false;
            if (IsComparingOriginalCover) return true;
            var previewFrame = PlayheadTimelineFrame;
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
                (IsSelectedFileVideo || previewFrame == null || previewFrame.IsStillPhoto))
            {
                return true;
            }
            if (!IsTimelinePlaying && previewFrame != null && CurrentDraft.DeletedFrameIndices.Contains(previewFrame.FrameIndex))
                return true;
            return false;
        }
    }

    public string CanvasPreviewBadgeText
    {
        get
        {
            if (!HasDocument || CurrentDocument == null)
                return string.Empty;

            var previewFrame = PlayheadTimelineFrame;
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) &&
                (IsSelectedFileVideo || previewFrame == null || previewFrame.IsStillPhoto))
            {
                return ResourceService.Format("EditPage_CanvasBadgeReplacedCover", Path.GetFileName(CurrentDraft.ReplacedCoverPath));
            }

            if (IsComparingOriginalCover)
            {
                return ResourceService.Format(
                    "EditPage_CanvasBadgeComparingOriginal",
                    FormatResolutionWithHdr(CurrentDocument.Width, CurrentDocument.Height, CurrentDocument.HasGainMap));
            }

            if (IsTimelinePlaying)
            {
                double totalSec = PlaybackDurationSeconds > 0
                    ? PlaybackDurationSeconds
                    : Math.Max(0, TotalDurationUs / 1_000_000.0);
                return ResourceService.Format("EditPage_CanvasBadgePlaying", $"{PlaybackCurrentSeconds:F2}s", $"{totalSec:F2}s");
            }

            if (previewFrame != null && CurrentDraft.DeletedFrameIndices.Contains(previewFrame.FrameIndex))
            {
                return string.Format(
                    GetLocalizedOrFallback(
                        "EditPage_CanvasBadgeDeletedFrameFmt",
                        "当前帧 #{0} 已标记删除 · 播放与导出将自动跳过"),
                    previewFrame.FrameIndex + 1);
            }

            return string.Empty;
        }
    }

    public int CurrentCoverFrameIndex => _cachedCurrentCoverFrameIndex;

    public int OriginalCoverFrameIndex => _cachedOriginalCoverFrameIndex;

    public bool ShowCurrentCoverMarker => HasTimelineFrames && CurrentCoverFrameIndex >= 0;
    public bool ShowOriginalCoverMarker => HasTimelineFrames && OriginalCoverFrameIndex >= 0 && OriginalCoverFrameIndex != CurrentCoverFrameIndex;

    public string OriginalCoverMarkerLabel =>
        OriginalCoverFrameIndex >= 0 ? ResourceService.Format("EditPage_TimelineMarkerOriginalFmt", OriginalCoverFrameIndex + 1) : string.Empty;

    public string CurrentCoverMarkerLabel =>
        CurrentCoverFrameIndex >= 0 ? ResourceService.Format("EditPage_TimelineMarkerCurrentFmt", CurrentCoverFrameIndex + 1) : string.Empty;

    private static string FormatResolutionWithHdr(uint width, uint height, bool hasGainMap)
    {
        if (width == 0 || height == 0) return hasGainMap ? "HDR" : string.Empty;
        return hasGainMap ? $"{width}×{height} · HDR" : $"{width}×{height}";
    }

    public void UpdatePlaybackClock(TimeSpan position, TimeSpan duration)
    {
        PlaybackCurrentSeconds = Math.Max(0, position.TotalSeconds);
        PlaybackDurationSeconds = Math.Max(0, duration.TotalSeconds);
        long posUs = Math.Max(0L, position.Ticks / 10L);
        _playheadTimestampUs = posUs;
        int prevFrame = _playheadFrameIndex;
        int nearest = FindNearestTimelineFrameIndex(position);
        if (nearest >= 0)
            _playheadFrameIndex = nearest;

        if (IsTimelinePlaying)
        {
            if (nearest >= 0 && nearest != prevFrame)
                UpdateFramePositionSummaryText();
            OnPropertyChanged(nameof(PlayheadFrameIndex));
            OnPropertyChanged(nameof(PlayheadTimestampUs));
            OnPropertyChanged(nameof(CanvasPreviewBadgeText));
            OnPropertyChanged(nameof(FormattedCurrentTimecode));
            NotifyTimelineVisualChanged();
        }
    }

    public int FindNearestTimelineFrameIndex(TimeSpan position)
    {
        if (TimelineFrames.Count == 0) return -1;
        long targetUs = Math.Max(0L, position.Ticks / 10L);
        long[] pts = CollectTimelineFrameStartUs();
        return EditTimelineMetrics.FindNearestFrameIndex(pts, targetUs);
    }

    /// <summary>
    /// 播放暂停/自然结束时原位同步播放头状态（D3D11VideoControl 已原位保留 4K GPU 帧，无需重触发画布切换）。
    /// </summary>
    public void SyncPlayheadStateOnInPlacePause(TimeSpan position)
    {
        if (TimelineFrames.Count == 0) return;
        int idx = FindNearestTimelineFrameIndex(position);
        if (idx < 0 || idx >= TimelineFrames.Count) return;

        _playheadFrameIndex = idx;
        _playheadTimestampUs = TimelineFrames[idx].TimestampUs;
        if (!HasExplicitFrameSelection)
            _selectionAnchorFrameIndex = idx;
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: false, requestScrollToTarget: false);
    }

    public void UpdatePlayheadFromPlaybackPause(TimeSpan position)
    {
        if (TimelineFrames.Count == 0) return;
        int idx = FindNearestTimelineFrameIndex(position);
        if (idx < 0 || idx >= TimelineFrames.Count) return;

        _playheadFrameIndex = idx;
        _playheadTimestampUs = TimelineFrames[idx].TimestampUs;
        if (!HasExplicitFrameSelection)
            _selectionAnchorFrameIndex = idx;
        SyncStateAfterPlayheadOrSelectionChange(emitPlayheadPreview: true, requestScrollToTarget: false);
    }

    public void SelectTimelineFrameFromPlaybackPause(TimeSpan position) =>
        UpdatePlayheadFromPlaybackPause(position);

    public void BeginCompareOriginalCover()
    {
        if (!CanCompareOriginalCover || CurrentDocument == null) return;
        IsComparingOriginalCover = true;
        if (!string.IsNullOrEmpty(CurrentDocument.PrimaryPath) && File.Exists(CurrentDocument.PrimaryPath))
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDocument.PrimaryPath, ResetTransform: false));
    }

    public void EndCompareOriginalCover()
    {
        if (!IsComparingOriginalCover) return;
        IsComparingOriginalCover = false;
        if (PlayheadTimelineFrame is { } previewFrame)
            EmitCanvasPreviewForFrame(previewFrame);
        else if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath))
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDraft.ReplacedCoverPath, ResetTransform: false));
        else if (!string.IsNullOrEmpty(CurrentDocument?.PrimaryPath) && File.Exists(CurrentDocument.PrimaryPath))
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDocument.PrimaryPath, ResetTransform: false));
    }

    private void ResetPlaybackAndCompareStateOnClose()
    {
        IsTimelinePlaying = false;
        IsComparingOriginalCover = false;
        PlaybackCurrentSeconds = 0;
        PlaybackDurationSeconds = 0;
        ResetClipSelectionForNewDocument();
        RefreshTimelineAndCanvasBindings();
    }

    // ══════════════════════════════════════════════════════════════
    //  草稿状态、Undo/Redo 与派生摘要
    // ══════════════════════════════════════════════════════════════

    public EditDraftState CurrentDraft => _historyStack.Current;
    public EditDraftEvaluation DraftEvaluation => _historyStack.Current.Evaluate(CurrentDocument);

    public bool CanUndo => HasDocument && _historyStack.CanUndo && !IsExportInProgress;
    public bool CanRedo => HasDocument && _historyStack.CanRedo && !IsExportInProgress;
    public bool IsDraftDirty => HasDocument && DraftEvaluation.IsDirty;
    public bool IsDraftClean => !IsDraftDirty;
    public bool CanSaveCopy => HasEffectiveLivePhoto && !IsExportInProgress;

    public bool CanMarkSelectedFrameAsCover
    {
        get
        {
            if (!HasDocument || !HasEffectiveMotionVideo || IsMultiFrameSelection || IsExportInProgress)
                return false;

            if (!HasExplicitFrameSelection)
            {
                var mapped = CurrentTimelineProjection.MapTimelineToSource(
                    _playheadEffectiveUs, GetCachedTimelineFrameStartUs(), TotalDurationUs);
                if (mapped.HasValue && mapped.Value.Clip.Kind is TimelineClipKind.ExternalImage or TimelineClipKind.ExternalVideo)
                    return true;
            }

            var targetFrame = PrimarySelectedTimelineFrame ?? PlayheadTimelineFrame ?? SelectedTimelineFrame;
            if (targetFrame == null)
                return false;

            return !targetFrame.IsStillPhoto ||
                   !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) ||
                   (IsSelectedFileVideo && !CurrentDraft.SelectedCoverFrameIndex.HasValue && !CurrentDraft.SelectedCoverTimestampUs.HasValue);
        }
    }

    public string HeaderDraftBadgeText =>
        IsDraftDirty ? ResourceService.Format("EditPage_DraftPendingCount", DraftEvaluation.ChangeKinds.Count) : string.Empty;

    public ObservableCollection<string> DraftChangePills { get; } = new();
    public bool HasDraftChangePills => DraftChangePills.Count > 0;
    public bool IsVideoReencodeRequired => DraftEvaluation.RequiresVideoReencode;
    public bool ShowHdrSdrCoverWarning => DraftEvaluation.WillDegradeHdrCoverToSdr;

    public string EncodingStrategyText
    {
        get
        {
            if (CurrentDocument == null) return string.Empty;
            var eval = DraftEvaluation;
            if (!eval.RequiresVideoReencode)
                return GetLocalizedOrFallback("EditPage_EncodingRemuxCopyShort", "无损直通");

            var reasons = new List<string>();
            if (eval.HasTrimChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonTrim", "裁剪"));
            if (eval.HasTransformChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonTransform", "方向"));
            if (eval.HasAudioChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonAudio", "音频"));
            if (eval.HasFrameEdits) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonFrames", "帧编辑"));
            if (eval.HasProtocolOrFormatChange) reasons.Add(GetLocalizedOrFallback("EditPage_ReencodeReasonFormat", "格式"));

            string baseText = GetLocalizedOrFallback("EditPage_EncodingReencodeShort", "重新编码");
            if (reasons.Count == 0) return baseText;
            string sep = GetLocalizedOrFallback("EditPage_ReencodeReasonSep", "、");
            string fmt = GetLocalizedOrFallback("EditPage_EncodingReencodeWithReasonsFmt", "{0}（{1}）");
            return string.Format(fmt, baseText, string.Join(sep, reasons));
        }
    }

    public string CurrentCoverStatusText
    {
        get
        {
            if (!HasEffectiveCoverPhoto) return string.Empty;
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath))
            {
                return ResourceService.Format(
                    IsSelectedFileVideo ? "EditPage_CoverAddedStatus" : "EditPage_CoverReplacedStatus",
                    Path.GetFileName(CurrentDraft.ReplacedCoverPath));
            }
            if ((DraftEvaluation.HasCoverChange || IsUsingVideoFrameAsCover) && CurrentDraft.SelectedCoverFrameIndex is int idx)
                return ResourceService.Format("EditPage_CoverDraftFrameStatus", idx + 1);

            string baseStatus = ResourceService.GetString("EditPage_CoverOriginalStillStatus");
            if (CurrentDocument != null && CurrentDocument.Width > 0 && CurrentDocument.Height > 0)
                return $"{baseStatus} · {CurrentDocument.Width}×{CurrentDocument.Height}";
            return baseStatus;
        }
    }

    public string CurrentVideoStatusText
    {
        get
        {
            if (!HasEffectiveMotionVideo) return string.Empty;
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath))
            {
                string vidName = Path.GetFileName(CurrentDraft.ReplacedVideoPath);
                if (_replacedVideoFacts is { DurationSeconds: > 0 } rf)
                    return $"{vidName} · {rf.DurationSeconds:F2}s";
                return ResourceService.Format("EditPage_VideoReplacedStatus", vidName);
            }
            return !string.IsNullOrEmpty(VideoInfoLine) ? VideoInfoLine : ResourceService.GetString("EditPage_VideoUnchangedStatus");
        }
    }

    public bool ShowCoverSlotResetButton => HasDocument && (DraftEvaluation.HasCoverChange || (!HasEffectiveMotionVideo && HasExplicitCoverImage));
    public bool ShowVideoSlotResetButton => HasDocument && (DraftEvaluation.HasVideoAssetChange || (!HasEffectiveCoverPhoto && IsSelectedFileVideo));

    public string CoverSlotResetLabel => DraftEvaluation.HasCoverChange
        ? GetLocalizedOrFallback("EditPage_InspectorRestoreAction", "还原")
        : GetLocalizedOrFallback("EditPage_InspectorRemoveAction", "移除");

    public string VideoSlotResetLabel => DraftEvaluation.HasVideoAssetChange
        ? GetLocalizedOrFallback("EditPage_InspectorRestoreAction", "还原")
        : GetLocalizedOrFallback("EditPage_InspectorRemoveAction", "移除");

    public bool HasSuggestedVideoCompanion =>
        HasDocument && !HasEffectiveMotionVideo && !string.IsNullOrWhiteSpace(SuggestedCompanionPath) && File.Exists(SuggestedCompanionPath);

    public bool HasSuggestedPhotoCompanion =>
        HasDocument && !HasEffectiveCoverPhoto && !string.IsNullOrWhiteSpace(SuggestedCompanionPath) && File.Exists(SuggestedCompanionPath);

    public string SuggestedCompanionBannerText
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SuggestedCompanionPath)) return string.Empty;
            string name = Path.GetFileName(SuggestedCompanionPath);
            return HasSuggestedVideoCompanion
                ? string.Format(GetLocalizedOrFallback("EditPage_SuggestedCompanionVideoFmt", "同目录发现同名视频：{0}"), name)
                : string.Format(GetLocalizedOrFallback("EditPage_SuggestedCompanionPhotoFmt", "同目录发现同名照片：{0}"), name);
        }
    }

    public bool IsDualFileDocument =>
        CurrentDocument?.LivePhotoType == LivePhotoType.DualFile && !string.IsNullOrEmpty(CurrentDocument.MotionPath);

    // ══════════════════════════════════════════════════════════════
    //  目标协议与格式选择
    // ══════════════════════════════════════════════════════════════

    public ObservableCollection<string> TargetProtocolDisplayNames { get; } = new();
    public ObservableCollection<BatchSelectOption> TargetProtocolOptions { get; } = new();
    public ObservableCollection<string> TargetFormatDisplayNames { get; } = new();

    [ObservableProperty] private int _selectedTargetProtocolIndex;
    [ObservableProperty] private int _selectedTargetFormatIndex;

    partial void OnSelectedTargetProtocolIndexChanged(int value)
    {
        if (_isSyncingDraftSelectors) return;
        TargetProtocol? selectedProto = value > 0 && value <= EditSavePipeline.SupportedTargetProtocols.Count
            ? EditSavePipeline.SupportedTargetProtocols[value - 1]
            : null;
        RefreshAvailableTargetFormats(selectedProto, CurrentDraft.TargetMediaFormat);
        CommitTargetOutputFromSelectors();
    }

    partial void OnSelectedTargetFormatIndexChanged(int value)
    {
        if (_isSyncingDraftSelectors) return;
        CommitTargetOutputFromSelectors();
    }

    private void InitializeDraftSupport()
    {
        RebuildLocalizedTargetSelectors();
        _historyStack.StateChanged += (_, _) => OnDraftStateChanged();
        _externalEditService.SessionRevisionCommitted += OnExternalEditRevisionCommitted;
        ExternalEditSessionService.CleanupStaleSessions(TimeSpan.FromHours(12));
    }

    private void RebuildLocalizedTargetSelectors()
    {
        bool prev = _isSyncingDraftSelectors;
        _isSyncingDraftSelectors = true;
        try
        {
            int oldProtoIdx = SelectedTargetProtocolIndex;
            TargetProtocolDisplayNames.Clear();
            TargetProtocolOptions.Clear();

            string defaultLabel = CurrentDocument?.IsLivePhoto == false
                ? GetLocalizedOrFallback("EditPage_TargetProtocolDefaultCreate", "默认 (Google Motion Photo v2)")
                : ResourceService.GetString("EditPage_TargetProtocolKeep");
            TargetProtocolDisplayNames.Add(defaultLabel);
            TargetProtocolOptions.Add(new BatchSelectOption { Id = 0, DisplayName = defaultLabel });

            int idx = 1;
            foreach (TargetProtocol proto in EditSavePipeline.SupportedTargetProtocols)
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
        finally { _isSyncingDraftSelectors = prev; }
    }

    private void SyncDraftForDocument(EditDocument? doc)
    {
        if (doc == null)
        {
            ResetDraftOnClose();
            return;
        }

        bool samePrimary = !string.IsNullOrEmpty(_lastDraftDocumentPath) &&
                           string.Equals(_lastDraftDocumentPath, doc.PrimaryPath, StringComparison.OrdinalIgnoreCase);

        if (!samePrimary)
        {
            CleanupExternalEditSessions();
            _videoTimelineReloadCts?.Cancel();
            _videoTimelineReloadCts?.Dispose();
            _videoTimelineReloadCts = null;
            _loadedTimelineVideoPath = null;
            _replacedVideoDurationUs = null;
            _replacedVideoFacts = null;
            _lastDraftDocumentPath = doc.PrimaryPath;
            _historyStack.Reset(EditDraftState.CreateInitial(doc));
        }

        RebuildLocalizedTargetSelectors();
        SyncSelectorsFromDraft();
        RefreshAllDraftBindings();
    }

    private void ResetDraftOnClose()
    {
        CleanupExternalEditSessions();
        _videoTimelineReloadCts?.Cancel();
        _videoTimelineReloadCts?.Dispose();
        _videoTimelineReloadCts = null;
        _loadedTimelineVideoPath = null;
        _replacedVideoDurationUs = null;
        _replacedVideoFacts = null;
        _lastDraftDocumentPath = null;
        _historyStack.Reset(EditDraftState.CreateInitial());
        RebuildLocalizedTargetSelectors();
        SyncSelectorsFromDraft();
        RefreshAllDraftBindings();
    }

    private void OnDraftStateChanged()
    {
        SyncSelectorsFromDraft();
        SyncTimelineCoverMarkersFromDraft();
        RefreshAllDraftBindings();
        RefreshSlotThumbnails();
        ScheduleTimelineSyncForDraftVideo();
    }

    private void SyncSelectorsFromDraft()
    {
        _isSyncingDraftSelectors = true;
        try
        {
            int protoIdx = 0;
            if (CurrentDraft.TargetProtocol is { } targetProto)
            {
                for (int i = 0; i < EditSavePipeline.SupportedTargetProtocols.Count; i++)
                {
                    if (EditSavePipeline.SupportedTargetProtocols[i] == targetProto)
                    {
                        protoIdx = i + 1;
                        break;
                    }
                }
            }
            SelectedTargetProtocolIndex = protoIdx;
            RefreshAvailableTargetFormats(CurrentDraft.TargetProtocol, CurrentDraft.TargetMediaFormat);

            _previewVolumePercent = null;
            _isTrimPreviewing = false;
            DraftRemoveAudio = CurrentDraft.RemoveAudioTrack;
            StripGpsLocation = CurrentDraft.StripGpsLocation;
            StripCameraModel = CurrentDraft.StripCameraModel;


        }
        finally { _isSyncingDraftSelectors = false; }
    }

    private void RefreshAvailableTargetFormats(TargetProtocol? requestedProtocol, OutputMediaFormat? currentFormat)
    {
        bool prev = _isSyncingDraftSelectors;
        _isSyncingDraftSelectors = true;
        try
        {
            TargetFormatDisplayNames.Clear();
            _availableTargetFormats.Clear();
            TargetFormatDisplayNames.Add(ResourceService.GetString("EditPage_TargetFormatKeep"));

            TargetProtocol effectiveProto = requestedProtocol ?? ResolveFallbackTargetProtocol();
            foreach (OutputMediaFormat fmt in EditSavePipeline.GetSupportedFormatsForProtocol(effectiveProto))
            {
                _availableTargetFormats.Add(fmt);
                TargetFormatDisplayNames.Add(GetOutputFormatDisplayName(fmt));
            }

            int formatIdx = 0;
            if (currentFormat.HasValue)
            {
                int found = _availableTargetFormats.IndexOf(currentFormat.Value);
                if (found >= 0) formatIdx = found + 1;
            }
            SelectedTargetFormatIndex = formatIdx;
        }
        finally { _isSyncingDraftSelectors = prev; }
    }

    private TargetProtocol ResolveFallbackTargetProtocol()
    {
        if (CurrentDocument == null) return TargetProtocol.GoogleMotionPhotoV2;
        return EditSavePipeline.ResolveEffectiveOutputProfile(
            CurrentDocument,
            CurrentDraft with { TargetProtocol = null, TargetMediaFormat = null }).TargetProtocol;
    }

    private void CommitTargetOutputFromSelectors()
    {
        TargetProtocol? proto = SelectedTargetProtocolIndex > 0 &&
                                SelectedTargetProtocolIndex <= EditSavePipeline.SupportedTargetProtocols.Count
            ? EditSavePipeline.SupportedTargetProtocols[SelectedTargetProtocolIndex - 1]
            : null;
        OutputMediaFormat? fmt = SelectedTargetFormatIndex > 0 &&
                                 SelectedTargetFormatIndex <= _availableTargetFormats.Count
            ? _availableTargetFormats[SelectedTargetFormatIndex - 1]
            : null;
        _historyStack.Commit(CurrentDraft.WithTargetOutput(proto, fmt));
    }

    // ══════════════════════════════════════════════════════════════
    //  拍摄时间与隐私元数据编辑
    // ══════════════════════════════════════════════════════════════

    [ObservableProperty] private bool _stripGpsLocation;
    [ObservableProperty] private bool _stripCameraModel;

    partial void OnStripGpsLocationChanged(bool value)
    {
        if (_isSyncingDraftSelectors || CurrentDocument == null || value == CurrentDraft.StripGpsLocation) return;
        _historyStack.Commit(CurrentDraft.WithMetadataChanges(CurrentDraft.CaptureDateTimeOverride, value, CurrentDraft.StripCameraModel));
    }

    partial void OnStripCameraModelChanged(bool value)
    {
        if (_isSyncingDraftSelectors || CurrentDocument == null || value == CurrentDraft.StripCameraModel) return;
        _historyStack.Commit(CurrentDraft.WithMetadataChanges(CurrentDraft.CaptureDateTimeOverride, CurrentDraft.StripGpsLocation, value));
    }

    public bool HasCaptureDateTimeDraft => CurrentDraft.CaptureDateTimeOverride.HasValue;

    public DateTime? EffectiveCaptureDateTime => CurrentDraft.CaptureDateTimeOverride ??
        (_infoCoverPath == null ? CurrentDocument?.Metadata.DateTaken : EffectivePhotoMetadata?.CaptureTime);

    public DateTime? EffectiveCaptureDisplayTime =>
        TryGetCaptureInstant(out var instant) ? instant.LocalDateTime : EffectiveCaptureDateTime;

    private bool TryGetCaptureInstant(out DateTimeOffset instant)
    {
        instant = default;
        if (EffectiveCaptureDateTime is not { } time ||
            !EditPhotoMetadataService.TryCaptureOffset(EffectivePhotoMetadata, out var offset))
            return false;
        long utcTicks = time.Ticks - offset.Ticks;
        if (utcTicks < 0 || utcTicks > DateTime.MaxValue.Ticks)
            return false;
        instant = new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Unspecified), offset);
        return true;
    }

    public string EditCaptureDateTimeSummaryText => EffectiveCaptureDisplayTime is { } time
        ? time.ToString("yyyy-MM-dd\nHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
        : GetLocalizedOrFallback("EditPage_DateTimeNotRecorded", "未记录");

    internal bool TryCommitCaptureDateTimeDraft(DateTime candidate)
    {
        if (CurrentDocument == null) return false;
        if (candidate == EffectiveCaptureDisplayTime) return true;

        DateTime normalized = DateTime.SpecifyKind(candidate, DateTimeKind.Unspecified);
        if (EditPhotoMetadataService.TryCaptureOffset(EffectivePhotoMetadata, out var offset))
        {
            var localZone = TimeZoneInfo.Local;
            if (localZone.IsInvalidTime(normalized) || localZone.IsAmbiguousTime(normalized)) return false;
            long utcTicks = normalized.Ticks - localZone.GetUtcOffset(normalized).Ticks;
            long fileTicks = utcTicks + offset.Ticks;
            if (utcTicks < 0 || utcTicks > DateTime.MaxValue.Ticks ||
                fileTicks < 0 || fileTicks > DateTime.MaxValue.Ticks) return false;
            normalized = new DateTime(fileTicks);
        }
        DateTime? overrideVal = normalized;
        if (EffectivePhotoMetadata?.CaptureTime is DateTime src &&
            new DateTime(src.Year, src.Month, src.Day, src.Hour, src.Minute, src.Second, src.Kind) == normalized)
        {
            overrideVal = null;
        }
        if (overrideVal != CurrentDraft.CaptureDateTimeOverride)
            _historyStack.Commit(CurrentDraft.WithMetadataChanges(overrideVal, CurrentDraft.StripGpsLocation, CurrentDraft.StripCameraModel));
        return true;
    }

    [RelayCommand]
    private void ResetCaptureDateTime()
    {
        if (CurrentDocument == null || !CurrentDraft.CaptureDateTimeOverride.HasValue) return;
        _historyStack.Commit(CurrentDraft.WithMetadataChanges(null, CurrentDraft.StripGpsLocation, CurrentDraft.StripCameraModel));
    }

    // ══════════════════════════════════════════════════════════════
    //  Undo / Redo / 封面 / 槽位替换 / 还原 / 重置
    // ══════════════════════════════════════════════════════════════

    [RelayCommand]
    public void Undo()
    {
        if (!_historyStack.Undo()) return;
        RefreshPreviewAfterHistoryOrDraftChange();
    }

    [RelayCommand]
    public void Redo()
    {
        if (!_historyStack.Redo()) return;
        RefreshPreviewAfterHistoryOrDraftChange();
    }

    private void RefreshPreviewAfterHistoryOrDraftChange()
    {
        if (IsFrameGridMode)
        {
            _playheadEffectiveFrameEndUs = -1;
            SeekEffectiveTimelineUs(_playheadEffectiveUs, emitPreview: true);
            return;
        }

        var previewFrame = PlayheadTimelineFrame;
        if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath) &&
            (previewFrame == null || previewFrame.IsStillPhoto))
        {
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDraft.ReplacedCoverPath, ResetTransform: false));
            return;
        }
        if (previewFrame != null)
            EmitCanvasPreviewForFrame(previewFrame);
        else if (!string.IsNullOrEmpty(CurrentDocument?.PrimaryPath) && !IsSelectedFileVideo)
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, CurrentDocument.PrimaryPath, ResetTransform: false));
    }

    [RelayCommand]
    public void MarkSelectedFrameAsCover(AvaloniaTimelineFrame? targetOverride = null)
    {
        if (!HasDocument) return;

        var mapped = CurrentTimelineProjection.MapTimelineToSource(
            _playheadEffectiveUs, GetCachedTimelineFrameStartUs(), TotalDurationUs);

        if (targetOverride == null && mapped.HasValue)
        {
            if (mapped.Value.Clip.DisplayImagePath is { Length: > 0 } coverImage && File.Exists(coverImage))
            {
                StopExternalCoverEdit();
                _historyStack.Commit(CurrentDraft.WithReplacedCover(coverImage, externallyEdited: false));
                RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, coverImage, ResetTransform: false));
                return;
            }

            if (mapped.Value.Clip.Kind == TimelineClipKind.ExternalVideo &&
                !string.IsNullOrWhiteSpace(mapped.Value.Clip.AssetPath) &&
                File.Exists(mapped.Value.Clip.AssetPath))
            {
                _ = MarkExternalVideoFrameAsCoverAsync(mapped.Value.Clip.AssetPath, mapped.Value.SourceUs);
                return;
            }
        }

        var frame = targetOverride ?? PlayheadTimelineFrame ?? SelectedTimelineFrame;
        if (frame == null) return;

        Guid? clipId = mapped?.Clip.ClipId;

        if (frame.IsSourceStillFrame && !IsSelectedFileVideo)
            _historyStack.Commit(CurrentDraft.WithOriginalCover());
        else
            _historyStack.Commit(CurrentDraft.WithCoverFrame(Math.Max(0, frame.FrameIndex), Math.Max(0L, frame.TimestampUs), clipId));
    }

    private async Task MarkExternalVideoFrameAsCoverAsync(string externalVideoPath, long sourceUs)
    {
        try
        {
            string cacheDir = Path.Combine(Path.GetTempPath(), "LivePhotoBox", "edit-ext-cover-cache");
            Directory.CreateDirectory(cacheDir);
            string coverPath = Path.Combine(cacheDir, $"ext_cover_{Guid.NewGuid():N}.jpg");
            var attempt = await NativeMediaService.TryExtractVideoFrameAsync(
                externalVideoPath,
                coverPath,
                ImageContainer.Jpeg,
                targetPtsUs: Math.Max(0L, sourceUs),
                targetFrameIndex: -1,
                metadataSourceImagePath: null,
                maxDimension: 0,
                quality: 95).ConfigureAwait(false);
            if (!attempt.Succeeded || !File.Exists(coverPath))
                return;

            RunOnUi(() =>
            {
                if (!HasDocument) return;
                StopExternalCoverEdit();
                _historyStack.Commit(CurrentDraft.WithReplacedCover(coverPath, externallyEdited: false));
                RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, coverPath, ResetTransform: false));
            });
        }
        catch (Exception ex)
        {
            InsightsUpload.QueueDiagnostic("Editor", LocalInsights.Describe(ex, "ExternalCoverFrame"));
            LogService.Warn($"MarkExternalVideoFrameAsCoverAsync failed: {ex.Message}", source: LogSource.UI);
        }
    }

    [RelayCommand]
    public void RestoreOriginalCoverInDraft()
    {
        StopExternalCoverEdit();
        _historyStack.Commit(CurrentDraft.WithOriginalCover());
        var srcFrame = TimelineFrames.FirstOrDefault(f => f.IsSourceStillFrame);
        if (srcFrame != null) SelectTimelineFrameProgrammatically(srcFrame);
        else RefreshPreviewAfterHistoryOrDraftChange();
    }

    [RelayCommand]
    public void ResetAllDraftChanges()
    {
        StopExternalCoverEdit();
        StopExternalVideoEdit();
        StopExternalFrameEdit();
        _historyStack.ResetToBaseline();
        var srcFrame = TimelineFrames.FirstOrDefault(f => f.IsSourceStillFrame);
        if (srcFrame != null) SelectTimelineFrameProgrammatically(srcFrame);
        else RefreshPreviewAfterHistoryOrDraftChange();
    }

    [RelayCommand]
    private async Task SelectCoverPhotoSlotAsync()
    {
        string? picked = await AvaloniaFilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("EditPage_InspectorCurrentCoverLabel.Text"),
            [new FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif"] }]);
        if (!string.IsNullOrWhiteSpace(picked))
            await SetCoverPhotoFromSlotAsync(picked);
    }

    [RelayCommand]
    private async Task SelectMotionVideoSlotAsync()
    {
        string? picked = await AvaloniaFilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("EditPage_InspectorReplaceVideo.Text"),
            [new FilePickerFileType("Videos") { Patterns = ["*.mov", "*.mp4"] }]);
        if (!string.IsNullOrWhiteSpace(picked))
            await SetMotionVideoFromSlotAsync(picked);
    }

    public async Task<bool> SetCoverPhotoFromSlotAsync(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath) ||
            !IsSupportedImageExtension(Path.GetExtension(imagePath)))
            return false;

        SuggestedCompanionPath = null;
        if (!HasDocument)
            return await OpenMediaAsync(new EditOpenRequest(imagePath));

        _historyStack.Commit(CurrentDraft.WithReplacedCover(imagePath, externallyEdited: false));
        var coverFrame = TimelineFrames.FirstOrDefault(f => f.IsStillPhoto);
        if (coverFrame != null && !ReferenceEquals(SelectedTimelineFrame, coverFrame))
            SelectTimelineFrameProgrammatically(coverFrame);
        RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, imagePath, ResetTransform: false));
        return true;
    }

    public async Task<bool> SetMotionVideoFromSlotAsync(string videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath) ||
            !IsSupportedVideoExtension(Path.GetExtension(videoPath)))
            return false;

        SuggestedCompanionPath = null;
        if (!HasDocument)
            return await OpenMediaAsync(new EditOpenRequest(videoPath));

        _historyStack.Commit(CurrentDraft.WithReplacedVideo(videoPath, externallyEdited: false));
        return true;
    }

    [RelayCommand]
    private void UseCurrentVideoFrameAsCover()
    {
        var frame = SelectedTimelineFrame;
        if (!CanUseVideoFrameAsCover || frame == null) return;
        StopExternalCoverEdit();
        _historyStack.Commit(CurrentDraft.WithCoverFrame(Math.Max(0, frame.FrameIndex), Math.Max(0L, frame.TimestampUs)));
    }

    [RelayCommand]
    private void ClearOrRestoreCoverSlot()
    {
        if (!HasDocument) return;
        if (DraftEvaluation.HasCoverChange) RestoreOriginalCoverInDraft();
        else if (!HasEffectiveMotionVideo) CloseMedia();
    }

    [RelayCommand]
    private void ClearOrRestoreVideoSlot()
    {
        if (!HasDocument) return;
        if (DraftEvaluation.HasVideoAssetChange) RestoreOriginalVideoInDraft();
        else if (!HasEffectiveCoverPhoto) CloseMedia();
    }

    [RelayCommand]
    private async Task AttachSuggestedCompanionAsync()
    {
        string? companion = SuggestedCompanionPath;
        if (string.IsNullOrWhiteSpace(companion) || !File.Exists(companion))
        {
            SuggestedCompanionPath = null;
            return;
        }
        if (HasSuggestedVideoCompanion) await SetMotionVideoFromSlotAsync(companion);
        else if (HasSuggestedPhotoCompanion) await SetCoverPhotoFromSlotAsync(companion);
    }

    [RelayCommand]
    private void DismissSuggestedCompanion() => SuggestedCompanionPath = null;

    [RelayCommand]
    private void LocateVideoInExplorer()
    {
        if (CurrentDocument == null) return;
        string? path = !string.IsNullOrEmpty(CurrentDocument.MotionPath) && File.Exists(CurrentDocument.MotionPath)
            ? CurrentDocument.MotionPath
            : CurrentDocument.PrimaryPath;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            AvaloniaFilePickerService.Instance.RevealFileInExplorer(path);
    }

    // ══════════════════════════════════════════════════════════════
    //  旋转/镜像、裁剪、音频、静默诊断
    // ══════════════════════════════════════════════════════════════

    private bool _isTrimPreviewing;
    private long _previewTrimStartUs;
    private long _previewTrimEndUs;
    private int? _previewVolumePercent;
    private CancellationTokenSource? _diagnosticCts;
    private RepairAnalysisResult? _latestDiagnosticAnalysis;

    [ObservableProperty] private bool _draftRemoveAudio;
    [ObservableProperty] private bool _isDiagnosticInfoBarVisible;
    [ObservableProperty] private string _diagnosticNoticeTitle = string.Empty;
    [ObservableProperty] private string _diagnosticNoticeMessage = string.Empty;
    [ObservableProperty] private EditDiagnosticSeverity _diagnosticSeverity = EditDiagnosticSeverity.None;
    [ObservableProperty] private bool _canQuickDiagnosticRepair;
    [ObservableProperty] private bool _isQuickDiagnosticRepairRunning;

    partial void OnDraftRemoveAudioChanged(bool value)
    {
        if (!_isSyncingDraftSelectors)
            _historyStack.Commit(CurrentDraft.WithAudio(CurrentDraft.VolumePercent, value));
        OnPropertyChanged(nameof(CanAdjustExportVolume));
        NotifyTimelineAudioControls();
        NotifyTimelineVisualChanged();
    }

    partial void OnIsDiagnosticInfoBarVisibleChanged(bool value) => NotifyDiagnosticBadgeChanged();
    partial void OnDiagnosticSeverityChanged(EditDiagnosticSeverity value) => NotifyDiagnosticBadgeChanged();

    private void NotifyDiagnosticBadgeChanged()
    {
        OnPropertyChanged(nameof(HasDiagnosticNotice));
        OnPropertyChanged(nameof(IsDiagnosticWarning));
        OnPropertyChanged(nameof(IsDiagnosticSuccess));
        OnPropertyChanged(nameof(IsDiagnosticError));
        OnPropertyChanged(nameof(DiagnosticBadgeShortLabel));
    }

    public bool HasDiagnosticNotice => HasDocument && IsDiagnosticInfoBarVisible;
    public bool IsDiagnosticWarning => HasDiagnosticNotice && DiagnosticSeverity == EditDiagnosticSeverity.Warning;
    public bool IsDiagnosticSuccess => HasDiagnosticNotice && DiagnosticSeverity == EditDiagnosticSeverity.Success;
    public bool IsDiagnosticError => HasDiagnosticNotice && DiagnosticSeverity == EditDiagnosticSeverity.Error;

    public string DiagnosticBadgeShortLabel => DiagnosticSeverity switch
    {
        EditDiagnosticSeverity.Success => GetLocalizedOrFallback("EditPage_DiagnosticBadgeRepaired", "已修复"),
        EditDiagnosticSeverity.Error => GetLocalizedOrFallback("EditPage_DiagnosticBadgeFailed", "修复失败"),
        _ => GetLocalizedOrFallback("EditPage_DiagnosticBadgeNotice", "兼容提示")
    };

    public int DraftRotationDegrees => CurrentDraft.RotationDegrees;
    public bool DraftFlipHorizontal => CurrentDraft.FlipHorizontal;
    public bool HasTransformDraft => DraftRotationDegrees != 0 || DraftFlipHorizontal;
    public bool CanEditTransform => HasDocument && !IsSelectedPairIncomplete;
    public double CanvasRotationAngle => IsComparingOriginalCover ? 0.0 : DraftRotationDegrees;
    public double CanvasScaleX => IsComparingOriginalCover ? 1.0 : (DraftFlipHorizontal ? -1.0 : 1.0);

    public string DraftTransformSummaryText
    {
        get
        {
            if (!HasTransformDraft) return string.Empty;
            string rot = DraftRotationDegrees != 0 ? $"{DraftRotationDegrees}°" : string.Empty;
            string flip = DraftFlipHorizontal ? ResourceService.GetString("EditPage_TransformFlipLabel") : string.Empty;
            if (!string.IsNullOrEmpty(rot) && !string.IsNullOrEmpty(flip)) return $"{rot} · {flip}";
            return !string.IsNullOrEmpty(rot) ? rot : flip;
        }
    }

    [RelayCommand]
    public void RotateLeft()
    {
        if (CanEditTransform) _historyStack.Commit(CurrentDraft.WithRotationDelta(-90));
    }

    [RelayCommand]
    public void RotateRight()
    {
        if (CanEditTransform) _historyStack.Commit(CurrentDraft.WithRotationDelta(90));
    }

    [RelayCommand]
    public void ToggleFlipHorizontal()
    {
        if (CanEditTransform) _historyStack.Commit(CurrentDraft.WithToggleFlipHorizontal());
    }

    [RelayCommand]
    public void ResetTransform()
    {
        if (HasTransformDraft) _historyStack.Commit(CurrentDraft with { RotationDegrees = 0, FlipHorizontal = false });
    }

    public long TotalDurationUs
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && _replacedVideoDurationUs is > 0)
                return _replacedVideoDurationUs.Value;
            if (_probedDurationUs > 0)
                return _probedDurationUs;
            if (CurrentDocument is { DurationUs: > 0 } doc)
                return doc.DurationUs;
            if (TimelineFrames.Count > 0)
            {
                long lastUs = TimelineFrames[^1].TimestampUs;
                long stepUs = TimelineFrames.Count > 1
                    ? Math.Max(33_333L, (lastUs - TimelineFrames[0].TimestampUs) / (TimelineFrames.Count - 1))
                    : 33_333L;
                return Math.Max(0L, lastUs + stepUs);
            }
            return 0L;
        }
    }

    public long EffectiveTrimStartUs
    {
        get
        {
            long total = TotalDurationUs;
            if (total <= 0) return 0L;
            long raw = _isTrimPreviewing ? _previewTrimStartUs : (CurrentDraft.TrimStartUs ?? 0L);
            return Math.Clamp(raw, 0L, total);
        }
    }

    public long EffectiveTrimEndUs
    {
        get
        {
            long total = TotalDurationUs;
            if (total <= 0) return 0L;
            long raw = _isTrimPreviewing ? _previewTrimEndUs : (CurrentDraft.TrimEndUs ?? total);
            return Math.Clamp(raw, EffectiveTrimStartUs, total);
        }
    }

    public bool HasTrimDraft => HasModifiedTimelineClips || (TotalDurationUs > 0 && (EffectiveTrimStartUs > 0 || EffectiveTrimEndUs < TotalDurationUs));
    public bool CanEditTrim => HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo && HasTimelineFrames && TotalDurationUs > 0;

    public string TrimSummaryText
    {
        get
        {
            long total = TotalDurationUs;
            if (total <= 0) return "—";
            var proj = CurrentTimelineProjection;
            if (proj.VideoClips.Count == 1 && proj.VideoClips[0].Clip.Kind == TimelineClipKind.VideoSource)
            {
                var vc = proj.VideoClips[0].Clip;
                return $"{vc.SourceStartUs / 1_000_000.0:F2}s → {vc.SourceEndUs / 1_000_000.0:F2}s";
            }
            if (proj.VideoClips.Count > 0)
            {
                bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
                return isZh
                    ? $"{proj.VideoClips.Count} 段片段（源 {total / 1_000_000.0:F2}s）"
                    : $"{proj.VideoClips.Count} clips (Src {total / 1_000_000.0:F2}s)";
            }
            return $"{EffectiveTrimStartUs / 1_000_000.0:F2}s → {EffectiveTrimEndUs / 1_000_000.0:F2}s";
        }
    }

    public string TrimDurationText
    {
        get
        {
            long total = TotalDurationUs;
            if (total <= 0) return "—";
            return $"{EffectiveTimelineDurationUs / 1_000_000.0:F2}s";
        }
    }

    public string OutputFormSummaryText
    {
        get
        {
            if (CurrentDocument == null) return string.Empty;
            var profile = EditSavePipeline.ResolveEffectiveOutputProfile(CurrentDocument, CurrentDraft);
            string imgExt = EditSavePipeline.GetRecommendedOutputExtension(profile).ToUpperInvariant();
            string vidExt = profile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".MOV" : ".MP4";
            bool isDual = profile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile;
            string formLabel = isDual
                ? GetLocalizedOrFallback("EditPage_BadgeDualFile", "双文件")
                : GetLocalizedOrFallback("EditPage_BadgeSingleFile", "单文件");
            return $"{formLabel} ({imgExt} + {vidExt})";
        }
    }

    public string OutputFileNamePreviewText
    {
        get
        {
            if (CurrentDocument == null || string.IsNullOrEmpty(CurrentDocument.PrimaryPath)) return string.Empty;
            var profile = EditSavePipeline.ResolveEffectiveOutputProfile(CurrentDocument, CurrentDraft);
            string stem = Path.GetFileNameWithoutExtension(CurrentDocument.PrimaryPath);
            string suffix = IsComposingLivePhoto ? "_live" : (DraftEvaluation.HasCoverChange ? "_cover" : "_edited");
            string imgExt = EditSavePipeline.GetRecommendedOutputExtension(profile);
            string vidExt = profile.MediaRequirement.VideoContainer == VideoContainer.Mov ? ".mov" : ".mp4";
            bool isDual = profile.TargetProtocol is TargetProtocol.AppleLivePhoto or TargetProtocol.VivoLegacyDualFile;
            return isDual ? $"{stem}{suffix}{imgExt} + {vidExt}" : $"{stem}{suffix}{imgExt}";
        }
    }

    private long ResolveMinimumTrimSpanUs(long totalUs)
    {
        if (TimelineFrames.Count > 1 && totalUs > 0)
            return Math.Min(Math.Max(10_000L, totalUs / TimelineFrames.Count), totalUs);
        return Math.Min(200_000L, totalUs);
    }

    public long[] CollectTimelineFrameStartUs()
    {
        if (_cachedFrameStartUs.Length == TimelineFrames.Count)
            return _cachedFrameStartUs;
        var starts = new long[TimelineFrames.Count];
        for (int i = 0; i < TimelineFrames.Count; i++)
            starts[i] = TimelineFrames[i].TimestampUs;
        _cachedFrameStartUs = starts;
        return starts;
    }

    public void PreviewTrimRangeUs(long startUs, long endUs)
    {
        long total = TotalDurationUs;
        if (total <= 0) return;

        long minSpan = ResolveMinimumTrimSpanUs(total);
        long s = Math.Clamp(startUs, 0L, Math.Max(0L, total - minSpan));
        long e = Math.Clamp(endUs, Math.Min(total, s + minSpan), total);

        _isTrimPreviewing = true;
        _previewTrimStartUs = s;
        _previewTrimEndUs = e;

        OnPropertyChanged(nameof(EffectiveTrimStartUs));
        OnPropertyChanged(nameof(EffectiveTrimEndUs));
        OnPropertyChanged(nameof(HasTrimDraft));
        OnPropertyChanged(nameof(TrimSummaryText));
        OnPropertyChanged(nameof(TrimDurationText));
        UpdateTimelineFrameTrimStates();
        NotifyTimelineVisualChanged();
    }

    public void CommitTrimRangeUs(long? startUs, long? endUs)
    {
        _isTrimPreviewing = false;
        long total = TotalDurationUs;
        if (total <= 0)
        {
            _historyStack.Commit(CurrentDraft.WithTrimRange(null, null));
            return;
        }

        long minSpan = ResolveMinimumTrimSpanUs(total);
        long s = Math.Clamp(startUs ?? 0L, 0L, Math.Max(0L, total - minSpan));
        long e = Math.Clamp(endUs ?? total, Math.Min(total, s + minSpan), total);
        long? normStart = s <= 15_000L ? null : s;
        long? normEnd = e >= total - 15_000L ? null : e;
        _historyStack.Commit(CurrentDraft.WithTrimRange(normStart, normEnd));
    }

    [RelayCommand]
    public void SetTrimStartAtCurrentFrame(AvaloniaTimelineFrame? frame = null)
    {
        if (!CanEditTrim || TimelineFrames.Count == 0) return;
        long total = TotalDurationUs;
        long[] starts = CollectTimelineFrameStartUs();

        if (frame == null && HasSelectedAudioRange)
        {
            int audioStartB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(_selectedAudioRange.StartUs, starts, total);
            int curEndB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(EffectiveTrimEndUs, starts, total);
            var (asb, aeb) = DesktopTimelineMath.ClampTrimBoundaries(audioStartB, curEndB, starts.Length, editingStart: true, minSpanFrames: 1);
            CommitTrimRangeUs(
                DesktopTimelineMath.FrameBoundaryToTimeUs(asb, starts, total),
                CurrentDraft.TrimEndUs.HasValue ? DesktopTimelineMath.FrameBoundaryToTimeUs(aeb, starts, total) : null);
            return;
        }

        int frameIdx;
        if (frame != null)
            frameIdx = Math.Clamp(frame.FrameIndex, 0, starts.Length - 1);
        else if (_selectedFrameIndices.Count > 1)
            frameIdx = Math.Clamp(_selectedFrameIndices.Min(), 0, starts.Length - 1);
        else if (PlayheadTimelineFrame != null)
            frameIdx = Math.Clamp(PlayheadTimelineFrame.FrameIndex, 0, starts.Length - 1);
        else if (SelectedTimelineFrame != null)
            frameIdx = Math.Clamp(SelectedTimelineFrame.FrameIndex, 0, starts.Length - 1);
        else
            return;

        int endB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(EffectiveTrimEndUs, starts, total);
        var (sb, eb) = DesktopTimelineMath.ClampTrimBoundaries(frameIdx, endB, starts.Length, editingStart: true, minSpanFrames: 1);
        CommitTrimRangeUs(
            DesktopTimelineMath.FrameBoundaryToTimeUs(sb, starts, total),
            CurrentDraft.TrimEndUs.HasValue ? DesktopTimelineMath.FrameBoundaryToTimeUs(eb, starts, total) : null);
    }

    [RelayCommand]
    public void SetTrimEndAtCurrentFrame(AvaloniaTimelineFrame? frame = null)
    {
        if (!CanEditTrim || TimelineFrames.Count == 0) return;
        long total = TotalDurationUs;
        long[] starts = CollectTimelineFrameStartUs();

        if (frame == null && HasSelectedAudioRange)
        {
            int curStartB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(EffectiveTrimStartUs, starts, total);
            int audioEndB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(_selectedAudioRange.EndUs, starts, total);
            var (asb, aeb) = DesktopTimelineMath.ClampTrimBoundaries(curStartB, Math.Max(1, audioEndB), starts.Length, editingStart: false, minSpanFrames: 1);
            CommitTrimRangeUs(
                CurrentDraft.TrimStartUs.HasValue ? DesktopTimelineMath.FrameBoundaryToTimeUs(asb, starts, total) : null,
                DesktopTimelineMath.FrameBoundaryToTimeUs(aeb, starts, total));
            return;
        }

        int frameIdx;
        if (frame != null)
            frameIdx = Math.Clamp(frame.FrameIndex, 0, starts.Length - 1);
        else if (_selectedFrameIndices.Count > 1)
            frameIdx = Math.Clamp(_selectedFrameIndices.Max(), 0, starts.Length - 1);
        else if (PlayheadTimelineFrame != null)
            frameIdx = Math.Clamp(PlayheadTimelineFrame.FrameIndex, 0, starts.Length - 1);
        else if (SelectedTimelineFrame != null)
            frameIdx = Math.Clamp(SelectedTimelineFrame.FrameIndex, 0, starts.Length - 1);
        else
            return;

        int startB = DesktopTimelineMath.TimeUsToNearestFrameBoundary(EffectiveTrimStartUs, starts, total);
        var (sb, eb) = DesktopTimelineMath.ClampTrimBoundaries(startB, frameIdx + 1, starts.Length, editingStart: false, minSpanFrames: 1);
        CommitTrimRangeUs(
            CurrentDraft.TrimStartUs.HasValue ? DesktopTimelineMath.FrameBoundaryToTimeUs(sb, starts, total) : null,
            DesktopTimelineMath.FrameBoundaryToTimeUs(eb, starts, total));
    }

    [RelayCommand]
    public void SetTrimToSelectedAudioRange()
    {
        if (!CanEditTrim || TimelineFrames.Count == 0 || !HasSelectedAudioRange)
            return;
        long total = TotalDurationUs;
        long[] starts = CollectTimelineFrameStartUs();
        int sb = DesktopTimelineMath.TimeUsToNearestFrameBoundary(_selectedAudioRange.StartUs, starts, total);
        int eb = Math.Max(sb + 1, DesktopTimelineMath.TimeUsToNearestFrameBoundary(_selectedAudioRange.EndUs, starts, total));
        var (cs, ce) = DesktopTimelineMath.ClampTrimBoundaries(sb, eb, starts.Length, editingStart: true, minSpanFrames: 1);
        CommitTrimRangeUs(
            DesktopTimelineMath.FrameBoundaryToTimeUs(cs, starts, total),
            DesktopTimelineMath.FrameBoundaryToTimeUs(ce, starts, total));
    }

    [RelayCommand]
    public void ResetTrimRange()
    {
        _isTrimPreviewing = false;
        _selectedVideoClipId = null;
        _selectedAudioClipId = null;
        _historyStack.Commit(CurrentDraft.WithTrimRange(null, null));
        var cover = TimelineFrames.FirstOrDefault(f => f.IsStillPhoto) ?? TimelineFrames.FirstOrDefault();
        if (cover != null)
            SelectTimelineFrameProgrammatically(cover);
        else
            SeekEffectiveTimelineUs(0L, emitPreview: true);
    }

    public bool CanEditExportAudio => HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo;
    public bool CanAdjustExportVolume => CanEditExportAudio && !DraftRemoveAudio;

    public int DraftVolumePercent
    {
        get => _previewVolumePercent ?? CurrentDraft.VolumePercent;
        set => CommitExportVolumePercent(value);
    }

    public string DraftVolumePercentText => $"{DraftVolumePercent}%";

    public void PreviewExportVolumePercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 200);
        if (_previewVolumePercent == clamped) return;
        _previewVolumePercent = clamped;
        OnPropertyChanged(nameof(DraftVolumePercent));
        OnPropertyChanged(nameof(DraftVolumePercentText));
        NotifyTimelineVisualChanged();
    }

    public void CommitExportVolumePercent(int percent, bool restoreAudio = false)
    {
        int clamped = Math.Clamp(percent, 0, 200);
        _previewVolumePercent = null;
        bool removeAudio = !restoreAudio && DraftRemoveAudio;
        if (clamped == CurrentDraft.VolumePercent && removeAudio == CurrentDraft.RemoveAudioTrack)
        {
            OnPropertyChanged(nameof(DraftVolumePercent));
            OnPropertyChanged(nameof(DraftVolumePercentText));
            return;
        }
        _historyStack.Commit(CurrentDraft.WithAudio(clamped, removeAudio));
        NotifyTimelineVisualChanged();
    }

    [RelayCommand]
    private void DismissDiagnosticInfoBar() => IsDiagnosticInfoBarVisible = false;

    [RelayCommand]
    private async Task RunQuickDiagnosticRepairAsync()
    {
        var doc = CurrentDocument;
        var analysis = _latestDiagnosticAnalysis;
        if (doc == null || analysis is not { NeedsRepair: true } || IsQuickDiagnosticRepairRunning) return;

        string? folder = await AvaloniaFilePickerService.Instance.PickFolderAsync();
        if (string.IsNullOrWhiteSpace(folder)) return;

        using var insights = LocalInsights.Begin("QuickRepair");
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

    private void StartDocumentDiagnostic(EditDocument? doc)
    {
        _diagnosticCts?.Cancel();
        _diagnosticCts?.Dispose();
        _diagnosticCts = null;
        _latestDiagnosticAnalysis = null;
        IsDiagnosticInfoBarVisible = false;
        CanQuickDiagnosticRepair = false;
        DiagnosticNoticeTitle = string.Empty;
        DiagnosticNoticeMessage = string.Empty;
        DiagnosticSeverity = EditDiagnosticSeverity.None;

        if (doc == null || string.IsNullOrWhiteSpace(doc.PrimaryPath) || !File.Exists(doc.PrimaryPath))
            return;

        _diagnosticCts = new CancellationTokenSource();
        _ = RunDocumentDiagnosticAsync(doc.PrimaryPath, _diagnosticCts.Token);
    }

    private async Task RunDocumentDiagnosticAsync(string primaryPath, CancellationToken token)
    {
        try
        {
            // T2 low-priority background diagnostic: yield until initial T0 stage cover and T1 filmstrip skeleton render
            await Task.Delay(450, token).ConfigureAwait(false);
            var analysis = await LivePhotoRepairService.AnalyzeFileAsync(primaryPath, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            RunOnUi(() =>
            {
                if (!string.Equals(CurrentDocument?.PrimaryPath, primaryPath, StringComparison.OrdinalIgnoreCase))
                    return;

                _latestDiagnosticAnalysis = analysis;
                if (!analysis.NeedsRepair)
                {
                    IsDiagnosticInfoBarVisible = false;
                    CanQuickDiagnosticRepair = false;
                    return;
                }

                DiagnosticSeverity = EditDiagnosticSeverity.Warning;
                DiagnosticNoticeTitle = ResourceService.GetString("EditPage_DiagnosticTitle");
                DiagnosticNoticeMessage = !string.IsNullOrWhiteSpace(analysis.IssueDescription)
                    ? analysis.IssueDescription
                    : ResourceService.GetString("EditPage_DiagnosticDefaultMessage");
                CanQuickDiagnosticRepair = true;
                IsDiagnosticInfoBarVisible = true;
            });
        }
        catch { }
    }

    // ══════════════════════════════════════════════════════════════
    //  外部协同编辑 + 自动文件监听回写
    // ══════════════════════════════════════════════════════════════

    private int? _activeExternalFrameIndex;
    private Guid? _activeExternalFrameClipId;
    private string? _activeExternalFrameSessionId;

    [ObservableProperty] private bool _isCoverExternalEditing;
    [ObservableProperty] private string _coverExternalEditStatusText = string.Empty;
    [ObservableProperty] private bool _isCoverExternalLaunching;
    [ObservableProperty] private bool _isVideoExternalEditing;
    [ObservableProperty] private string _videoExternalEditStatusText = string.Empty;
    [ObservableProperty] private bool _isVideoExternalLaunching;
    [ObservableProperty] private bool _isSingleFrameExternalEditing;
    [ObservableProperty] private string _singleFrameExternalEditStatusText = string.Empty;
    [ObservableProperty] private bool _isSingleFrameExternalLaunching;

    partial void OnIsCoverExternalLaunchingChanged(bool value) => OnPropertyChanged(nameof(CanEditCoverExternal));
    partial void OnIsVideoExternalLaunchingChanged(bool value) => OnPropertyChanged(nameof(CanEditVideoExternal));
    partial void OnIsSingleFrameExternalLaunchingChanged(bool value) => OnPropertyChanged(nameof(CanEditSelectedFrameExternal));

    public bool CanEditCoverExternal => HasDocument && HasExplicitCoverImage && !IsSelectedPairIncomplete && !IsCoverExternalLaunching;
    public bool CanEditVideoExternal => HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo && !IsVideoExternalLaunching;

    [RelayCommand]
    private async Task EditCoverInExternalAppAsync()
    {
        var doc = CurrentDocument;
        if (doc == null || !CanEditCoverExternal) return;
        try
        {
            IsCoverExternalLaunching = true;
            var session = await _externalEditService.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
            {
                Document = doc,
                Draft = CurrentDraft,
                TargetKind = ExternalEditTargetKind.CoverImage
            });
            IsCoverExternalEditing = true;
            CoverExternalEditStatusText = ResourceService.GetString("EditPage_ExternalEditWatching");
            await AvaloniaFilePickerService.Instance.OpenFileAsync(session.WorkingFilePath);
        }
        catch (Exception ex)
        {
            IsCoverExternalEditing = false;
            CoverExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFailedFmt", ex.Message);
        }
        finally { IsCoverExternalLaunching = false; }
    }

    [RelayCommand]
    private async Task SyncExternalCoverNowAsync()
    {
        var session = _externalEditService.GetActiveSession(ExternalEditTargetKind.CoverImage);
        if (session != null) await session.CheckForChangesNowAsync();
    }

    [RelayCommand]
    private void StopExternalCoverEdit()
    {
        _externalEditService.StopSessionWatching(ExternalEditTargetKind.CoverImage);
        IsCoverExternalEditing = false;
        CoverExternalEditStatusText = string.Empty;
    }

    [RelayCommand]
    private async Task EditVideoInExternalAppAsync()
    {
        var doc = CurrentDocument;
        if (doc == null || !CanEditVideoExternal) return;
        try
        {
            IsVideoExternalLaunching = true;
            var session = await _externalEditService.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
            {
                Document = doc,
                Draft = CurrentDraft,
                TargetKind = ExternalEditTargetKind.MotionVideo
            });
            IsVideoExternalEditing = true;
            VideoExternalEditStatusText = ResourceService.GetString("EditPage_ExternalEditWatching");
            await AvaloniaFilePickerService.Instance.OpenFileAsync(session.WorkingFilePath);
        }
        catch (Exception ex)
        {
            IsVideoExternalEditing = false;
            VideoExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFailedFmt", ex.Message);
        }
        finally { IsVideoExternalLaunching = false; }
    }

    [RelayCommand]
    private async Task SyncExternalVideoNowAsync()
    {
        var session = _externalEditService.GetActiveSession(ExternalEditTargetKind.MotionVideo);
        if (session != null) await session.CheckForChangesNowAsync();
    }

    [RelayCommand]
    private void StopExternalVideoEdit()
    {
        _externalEditService.StopSessionWatching(ExternalEditTargetKind.MotionVideo);
        IsVideoExternalEditing = false;
        VideoExternalEditStatusText = string.Empty;
    }

    [RelayCommand]
    private void RestoreOriginalVideoInDraft()
    {
        StopExternalVideoEdit();
        _historyStack.Commit(CurrentDraft.WithOriginalVideo());
    }

    public void CleanupExternalEditSessions()
    {
        _externalEditService.CloseAllSessions();
        _activeExternalFrameIndex = null;
        _activeExternalFrameClipId = null;
        _activeExternalFrameSessionId = null;
        IsCoverExternalEditing = false;
        CoverExternalEditStatusText = string.Empty;
        IsVideoExternalEditing = false;
        VideoExternalEditStatusText = string.Empty;
        IsSingleFrameExternalEditing = false;
        SingleFrameExternalEditStatusText = string.Empty;
    }

    private void OnExternalEditRevisionCommitted(object? sender, ExternalEditRevisionEventArgs args) =>
        RunOnUi(() => ApplyExternalEditRevisionOnUi(args));

    private void ApplyExternalEditRevisionOnUi(ExternalEditRevisionEventArgs args)
    {
        if (!HasDocument) return;
        string timeText = args.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
        if (args.TargetKind == ExternalEditTargetKind.CoverImage)
        {
            _historyStack.Commit(CurrentDraft.WithReplacedCover(args.SnapshotPath, externallyEdited: true));
            var coverFrame = TimelineFrames.FirstOrDefault(f => f.IsStillPhoto);
            if (coverFrame != null && !ReferenceEquals(SelectedTimelineFrame, coverFrame))
                SelectTimelineFrameProgrammatically(coverFrame);
            RequestCanvasPreview(new CanvasPreviewRequest(CanvasPreviewKind.StaticImagePath, args.SnapshotPath, ResetTransform: false));
            IsCoverExternalEditing = true;
            CoverExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditSyncedFmt", args.RevisionNumber, timeText);
        }
        else if (args.TargetKind == ExternalEditTargetKind.MotionVideo)
        {
            _historyStack.Commit(CurrentDraft.WithReplacedVideo(args.SnapshotPath, externallyEdited: true));
            IsVideoExternalEditing = true;
            VideoExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditSyncedFmt", args.RevisionNumber, timeText);
        }
        else if (args.TargetKind == ExternalEditTargetKind.SingleFrame && args.FrameIndex is int frameIdx)
        {
            if (!string.Equals(_activeExternalFrameSessionId, args.SessionId, StringComparison.Ordinal))
                return;
            if (_activeExternalFrameClipId is Guid clipId)
            {
                int index = EffectiveVideoClips.FindIndex(clip => clip.ClipId == clipId);
                if (index < 0) return;
                var videos = EffectiveVideoClips;
                _historyStack.Commit(CurrentDraft.WithTimelineClips(
                    videos.SetItem(index, videos[index] with { FrameImagePath = args.SnapshotPath }), EffectiveAudioClips));
                _playheadEffectiveFrameEndUs = -1;
                SeekEffectiveTimelineUs(_playheadEffectiveUs, emitPreview: true);
            }
            else
            {
                _historyStack.Commit(CurrentDraft.WithExternallyEditedFrame(frameIdx, args.SnapshotPath));
                if (PlayheadTimelineFrame?.FrameIndex == frameIdx)
                    EmitCanvasPreviewForFrame(PlayheadTimelineFrame);
            }
            IsSingleFrameExternalEditing = true;
            SingleFrameExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFrameSyncedFmt", frameIdx + 1, args.RevisionNumber, timeText);
        }
    }

    // ══════════════════════════════════════════════════════════════
    //  时间轴帧级编辑（删帧 / 插帧 / 定格 / 单帧外部编辑）
    // ══════════════════════════════════════════════════════════════

    public bool CanEditTimelineFrames => HasDocument && !IsSelectedPairIncomplete && HasEffectiveMotionVideo && HasTimelineFrames && SelectedTimelineFrame != null;

    public bool IsSelectedAudioRangeMuted =>
        HasSelectedAudioRange &&
        DesktopTimelineMath.IsAudioRangeFullyCovered(CurrentDraft.MutedAudioRanges, _selectedAudioRange);

    public bool HasMutedAudioRanges => CurrentDraft.MutedAudioRanges.Count > 0;

    public bool CanMuteSelectedAudioRange =>
        HasSelectedAudioRange && CanEditExportAudio && HasAudioTrack && !DraftRemoveAudio;

    public bool IsSelectedFrameDeleted =>
        SelectedTimelineFrame != null && CurrentDraft.DeletedFrameIndices.Contains(SelectedTimelineFrame.FrameIndex);

    public bool AreAllSelectedFramesDeleted =>
        HasSelectedAudioRange
            ? IsSelectedAudioRangeMuted
            : (_selectedFrameIndices.Count > 1
                ? _selectedFrameIndices.All(idx => CurrentDraft.DeletedFrameIndices.Contains(idx))
                : IsSelectedFrameDeleted);

    public bool CanDeleteSelectedFrame
    {
        get
        {
            if (HasSelectedAudioRange)
                return CanMuteSelectedAudioRange;
            if (!CanEditTimelineFrames) return false;
            if (_selectedFrameIndices.Count > 1)
            {
                var (_, affected) = TimelineInteractionStateMachine.ResolveBatchDeleteOrRestore(
                    _selectedFrameIndices,
                    TimelineFrames.Count,
                    CurrentDraft.DeletedFrameIndices);
                return affected.Count > 0;
            }

            return SelectedTimelineFrame != null &&
                   TimelineInteractionStateMachine.CanToggleDeleteFrame(
                       SelectedTimelineFrame.FrameIndex,
                       TimelineFrames.Count,
                       CurrentDraft.DeletedFrameIndices);
        }
    }

    public string DeleteSelectedFrameButtonLabel
    {
        get
        {
            if (HasSelectedAudioRange)
            {
                bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
                return IsSelectedAudioRangeMuted
                    ? (isZh ? "恢复所选音频原声 (Delete)" : "Restore Selected Audio (Delete)")
                    : (isZh ? "静音所选音频片段 (Delete)" : "Mute Selected Audio (Delete)");
            }

            if (_selectedFrameIndices.Count > 1)
            {
                string fmt = AreAllSelectedFramesDeleted
                    ? GetLocalizedOrFallback("EditPage_TimelineRestoreSelectedFramesFmt", "恢复所选 ({0})")
                    : GetLocalizedOrFallback("EditPage_TimelineDeleteSelectedFramesFmt", "删除所选 ({0})");
                return string.Format(fmt, _selectedFrameIndices.Count);
            }

            return ResourceService.GetString(IsSelectedFrameDeleted ? "EditPage_TimelineRestoreFrameText" : "EditPage_TimelineDeleteFrameText");
        }
    }

    public bool IsSelectedFrameExternallyEdited =>
        SelectedTimelineFrame != null && CurrentDraft.ExternallyEditedFrames.ContainsKey(SelectedTimelineFrame.FrameIndex);

    public bool HasSelectedFrameInsertedFrames =>
        SelectedTimelineFrame != null && CurrentDraft.InsertedFrames.Any(x => x.AfterFrameIndex == SelectedTimelineFrame.FrameIndex);

    public bool CanEditSelectedFrameExternal => CanEditTimelineFrames && !IsSingleFrameExternalLaunching;

    [RelayCommand]
    public void ToggleMuteSelectedAudioRange()
    {
        if (!CanMuteSelectedAudioRange || _selectedAudioRange.IsEmpty)
            return;

        var (_, nextRanges) = DesktopTimelineMath.ToggleAudioMuteRange(
            CurrentDraft.MutedAudioRanges,
            _selectedAudioRange,
            TotalDurationUs);
        _historyStack.Commit(CurrentDraft.WithMutedAudioRanges(nextRanges, TotalDurationUs));
    }

    [RelayCommand]
    public void ClearAllMutedAudioRanges()
    {
        if (CurrentDraft.MutedAudioRanges.Count == 0)
            return;
        _historyStack.Commit(CurrentDraft.WithClearMutedAudioRanges());
    }

    [RelayCommand]
    public void ToggleDeleteFrame(AvaloniaTimelineFrame? frame = null)
    {
        if (!HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo || TimelineFrames.Count == 0)
            return;

        if (frame == null && HasSelectedAudioRange)
        {
            ToggleMuteSelectedAudioRange();
            return;
        }

        bool useBatch = _selectedFrameIndices.Count > 1 &&
                        (frame == null || _selectedFrameIndices.Contains(frame.FrameIndex));
        if (useBatch)
        {
            var (markDeleted, affected) = TimelineInteractionStateMachine.ResolveBatchDeleteOrRestore(
                _selectedFrameIndices,
                TimelineFrames.Count,
                CurrentDraft.DeletedFrameIndices);
            if (affected.Count == 0)
                return;

            var builder = CurrentDraft.DeletedFrameIndices.ToBuilder();
            if (markDeleted)
            {
                foreach (int idx in affected)
                    builder.Add(idx);
            }
            else
            {
                foreach (int idx in affected)
                    builder.Remove(idx);
            }

            _historyStack.Commit(CurrentDraft.WithDeletedFrameSet(builder.ToImmutable()));
            return;
        }

        var target = frame ?? SelectedTimelineFrame;
        if (target == null) return;
        if (!TimelineInteractionStateMachine.CanToggleDeleteFrame(target.FrameIndex, TimelineFrames.Count, CurrentDraft.DeletedFrameIndices))
            return;
        _historyStack.Commit(CurrentDraft.WithToggleDeleteFrame(target.FrameIndex));
    }

    private decimal _lastInsertDurationSeconds = 0.50m;

    public void InsertFreezeFrameWithDuration(long durationUs, AvaloniaTimelineFrame? frame = null)
    {
        var target = frame ?? SelectedTimelineFrame;
        if (target == null || !HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo) return;
        _historyStack.Commit(CurrentDraft.WithInsertedFrame(new EditInsertedFrame
        {
            AfterFrameIndex = target.FrameIndex,
            ImagePath = "__freeze__",
            DurationUs = Math.Clamp(durationUs, 33_333L, 5_000_000L),
            IsFreezeCopy = true
        }));
    }

    private async Task<long?> PickInsertDurationUsAsync(string title, string description)
    {
        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        var durationInput = new global::Avalonia.Controls.NumericUpDown
        {
            Minimum = 0.05m,
            Maximum = 5.00m,
            Increment = 0.10m,
            FormatString = "0.00",
            Value = _lastInsertDurationSeconds,
            Width = 140
        };

        var unitText = new global::Avalonia.Controls.TextBlock
        {
            Text = isZh ? "秒 (0.05 ~ 5.00s)" : "sec (0.05 ~ 5.00s)",
            VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
            FontSize = 12
        };

        var inputRow = new global::Avalonia.Controls.StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Horizontal,
            Spacing = 8
        };
        inputRow.Children.Add(durationInput);
        inputRow.Children.Add(unitText);

        var presetsRow = new global::Avalonia.Controls.StackPanel
        {
            Orientation = global::Avalonia.Layout.Orientation.Horizontal,
            Spacing = 6
        };
        foreach (decimal preset in new[] { 0.20m, 0.50m, 1.00m, 2.00m })
        {
            var btn = new global::Avalonia.Controls.Button
            {
                Content = $"{preset:0.0}s",
                Height = 26,
                MinHeight = 26,
                Padding = new global::Avalonia.Thickness(10, 0),
                Classes = { "lpb-btn" }
            };
            decimal captured = preset;
            btn.Click += (_, _) => durationInput.Value = captured;
            presetsRow.Children.Add(btn);
        }

        var body = new global::Avalonia.Controls.StackPanel { Spacing = 10 };
        body.Children.Add(new global::Avalonia.Controls.TextBlock
        {
            Text = description,
            TextWrapping = global::Avalonia.Media.TextWrapping.Wrap,
            FontSize = 12
        });
        body.Children.Add(inputRow);
        body.Children.Add(presetsRow);

        var dialog = new FluentAvalonia.UI.Controls.FAContentDialog
        {
            Title = title,
            Content = body,
            PrimaryButtonText = isZh ? "确定插入" : "Insert",
            CloseButtonText = isZh ? "取消" : "Cancel",
            DefaultButton = FluentAvalonia.UI.Controls.FAContentDialogButton.Primary
        };

        var res = await AvaloniaDialogService.Instance.ShowCustomAsync(dialog);
        if (res != FluentAvalonia.UI.Controls.FAContentDialogResult.Primary)
            return null;

        decimal chosen = Math.Clamp(durationInput.Value ?? _lastInsertDurationSeconds, 0.05m, 5.00m);
        _lastInsertDurationSeconds = chosen;
        return (long)Math.Round(chosen * 1_000_000m);
    }

    [RelayCommand]
    private async Task InsertFreezeFrameAfterFrameAsync(AvaloniaTimelineFrame? frame = null)
    {
        var target = frame ?? SelectedTimelineFrame;
        if (target == null || !HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo) return;

        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        long? durationUs = await PickInsertDurationUsAsync(
            isZh ? "插入定格帧" : "Insert Freeze Frame",
            isZh ? $"将在第 #{target.FrameIndex + 1} 帧之后复制并停留当前画面，可自由设置停留时长：" : $"Duplicate frame #{target.FrameIndex + 1} and hold for the specified duration:");
        if (!durationUs.HasValue)
            return;

        InsertFreezeFrameWithDuration(durationUs.Value, target);
    }

    [RelayCommand]
    private async Task InsertExternalImageAfterFrameAsync(AvaloniaTimelineFrame? frame = null)
    {
        var target = frame ?? SelectedTimelineFrame;
        if (target == null || !HasDocument || IsSelectedPairIncomplete || !HasEffectiveMotionVideo) return;
        string? picked = await AvaloniaFilePickerService.Instance.PickFileAsync(
            ResourceService.GetString("EditPage_TimelineInsertExternalImage.Text"),
            [new FilePickerFileType("Images") { Patterns = ["*.jpg", "*.jpeg", "*.heic", "*.heif"] }]);
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked)) return;

        bool isZh = AvaloniaLocalizationService.Instance.IsChineseUi;
        long? durationUs = await PickInsertDurationUsAsync(
            isZh ? "插入外部图片" : "Insert External Image",
            isZh ? $"将在第 #{target.FrameIndex + 1} 帧之后插入「{Path.GetFileName(picked)}」，可自由设置显示时长：" : $"Insert \"{Path.GetFileName(picked)}\" after frame #{target.FrameIndex + 1} for:");
        if (!durationUs.HasValue)
            return;

        _historyStack.Commit(CurrentDraft.WithInsertedFrame(new EditInsertedFrame
        {
            AfterFrameIndex = target.FrameIndex,
            ImagePath = picked,
            DurationUs = durationUs.Value,
            IsFreezeCopy = false
        }));
    }

    [RelayCommand]
    private void ClearInsertedFramesAfterFrame(AvaloniaTimelineFrame? frame = null)
    {
        if (IsFrameGridMode && frame is null)
        {
            var slices = GetCurrentEffectiveSlices();
            int current = _primarySelectedSliceIndex;
            if (current >= 0 && current < slices.Count)
            {
                var slice = slices[current];
                var clip = CurrentTimelineProjection.VideoClips[slice.ClipIndex].Clip;
                if (clip.FrameImagePath is not null)
                {
                    if (_activeExternalFrameClipId == clip.ClipId) StopExternalFrameEdit();
                    CommitFrameEdit(new(EffectiveVideoClips.SetItem(slice.ClipIndex, clip with { FrameImagePath = null }),
                        EffectiveAudioClips, clip.ClipId, null, slice.TimelineStartUs, Changed: true));
                    return;
                }
            }
        }
        var target = frame ?? SelectedTimelineFrame;
        if (target == null || !HasDocument) return;
        _historyStack.Commit(CurrentDraft.WithRemovedInsertedFramesAfter(target.FrameIndex));
    }

    [RelayCommand]
    private async Task EditFrameInExternalAppAsync(AvaloniaTimelineFrame? frame = null)
    {
        var doc = CurrentDocument;
        var target = frame ?? SelectedTimelineFrame;
        bool editOccurrence = IsFrameGridMode && frame is null;
        if (doc == null || (editOccurrence ? !CanEditFrameGridExternal : target == null || !CanEditSelectedFrameExternal))
            return;

        StopExternalFrameEdit();
        try
        {
            IsSingleFrameExternalLaunching = true;
            int frameIndex = target?.FrameIndex ?? -1;
            int displayFrame = frameIndex + 1;
            Guid? clipId = null;
            string? imagePath = null;
            string? videoPath = null;
            long sourceTime = 0;
            TimelineEditResult? isolation = null;
            var baseline = CurrentDraft;
            if (editOccurrence)
            {
                var slices = GetCurrentEffectiveSlices();
                int selected = _primarySelectedSliceIndex;
                if (selected < 0 || selected >= slices.Count) return;
                var slice = slices[selected];
                var clip = CurrentTimelineProjection.VideoClips[slice.ClipIndex];
                isolation = TimelineProjection.IsolateFrame(EffectiveVideoClips, EffectiveAudioClips,
                    slice.TimelineStartUs, slice.TimelineEndUs, IsAudioLinked);
                clipId = isolation.Value.NextSelectedVideoClipId;
                if (!clipId.HasValue) return;
                frameIndex = slice.SourceFrameIndex;
                displayFrame = selected + 1;
                imagePath = clip.Clip.DisplayImagePath;
                if (clip.Clip.Kind == TimelineClipKind.ExternalVideo)
                {
                    videoPath = clip.Clip.AssetPath;
                    sourceTime = clip.Clip.SourceStartUs + slice.TimelineStartUs - clip.TimelineStartUs;
                }
            }

            var session = await _externalEditService.PrepareOrGetSessionAsync(new ExternalEditPrepareRequest
            {
                Document = doc,
                Draft = baseline,
                TargetKind = ExternalEditTargetKind.SingleFrame,
                FrameIndex = frameIndex,
                FrameImagePath = imagePath,
                FrameVideoPath = videoPath,
                FrameVideoTimeUs = sourceTime
            });
            if (!ReferenceEquals(doc, CurrentDocument) || (editOccurrence && !ReferenceEquals(baseline, CurrentDraft)))
            {
                _externalEditService.StopSessionWatching(ExternalEditTargetKind.SingleFrame, frameIndex);
                return;
            }

            if (isolation is { Changed: true } change)
                CommitFrameEdit(change);
            _activeExternalFrameIndex = frameIndex;
            _activeExternalFrameClipId = clipId;
            _activeExternalFrameSessionId = session.SessionId;
            IsSingleFrameExternalEditing = true;
            SingleFrameExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFrameWatchingFmt", displayFrame);
            await AvaloniaFilePickerService.Instance.OpenFileAsync(session.WorkingFilePath);
        }
        catch (Exception ex)
        {
            IsSingleFrameExternalEditing = false;
            SingleFrameExternalEditStatusText = ResourceService.Format("EditPage_ExternalEditFailedFmt", ex.Message);
        }
        finally { IsSingleFrameExternalLaunching = false; }
    }

    [RelayCommand]
    private void RevertExternalFrameEdit(AvaloniaTimelineFrame? frame = null)
    {
        var target = frame ?? SelectedTimelineFrame;
        if (target == null || !HasDocument) return;
        if (_activeExternalFrameIndex == target.FrameIndex) StopExternalFrameEdit();
        _historyStack.Commit(CurrentDraft.WithRemovedExternallyEditedFrame(target.FrameIndex));
        if (PlayheadTimelineFrame?.FrameIndex == target.FrameIndex)
            EmitCanvasPreviewForFrame(PlayheadTimelineFrame);
    }

    [RelayCommand]
    private async Task SyncExternalFrameNowAsync()
    {
        if (_activeExternalFrameIndex is not int idx) return;
        var session = _externalEditService.GetActiveSession(ExternalEditTargetKind.SingleFrame, idx);
        if (session != null) await session.CheckForChangesNowAsync();
    }

    [RelayCommand]
    private void StopExternalFrameEdit()
    {
        if (_activeExternalFrameIndex is int idx)
            _externalEditService.StopSessionWatching(ExternalEditTargetKind.SingleFrame, idx);
        _activeExternalFrameIndex = null;
        _activeExternalFrameClipId = null;
        _activeExternalFrameSessionId = null;
        IsSingleFrameExternalEditing = false;
        SingleFrameExternalEditStatusText = string.Empty;
    }

    // ══════════════════════════════════════════════════════════════
    //  草稿同步到时间轴帧 & 替换视频时间轴重载
    // ══════════════════════════════════════════════════════════════

    private void SyncTimelineCoverMarkersFromDraft()
    {
        if (TimelineFrames.Count == 0)
        {
            _cachedCurrentCoverFrameIndex = -1;
            return;
        }

        AvaloniaTimelineFrame? targetCover = null;
        if (CurrentDraft.SelectedCoverFrameIndex is int idx && idx >= 0 && idx < TimelineFrames.Count)
            targetCover = TimelineFrames[idx];
        targetCover ??= TimelineFrames.FirstOrDefault(f => f.IsSourceStillFrame)
            ?? (IsSelectedFileVideo ? null : TimelineFrames[0]);

        _cachedCurrentCoverFrameIndex = targetCover?.FrameIndex ?? -1;
        for (int i = 0; i < TimelineFrames.Count; i++)
            TimelineFrames[i].IsStillPhoto = i == _cachedCurrentCoverFrameIndex;

        UpdateFramePositionSummaryText();
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        RefreshTimelineAndCanvasBindings();
    }

    private void UpdateTimelineFrameTrimStates()
    {
        if (TimelineFrames.Count == 0) return;
        bool active = HasTrimDraft || _isTrimPreviewing;
        long startUs = EffectiveTrimStartUs;
        long endUs = EffectiveTrimEndUs;

        foreach (var f in TimelineFrames)
            f.IsTrimmedOut = active && (f.TimestampUs < startUs || f.TimestampUs > endUs);
    }

    private void SyncTimelineFrameEditsFromDraft()
    {
        if (TimelineFrames.Count == 0) return;
        Dictionary<int, (int Count, long TotalDurationUs)>? insertStats = null;
        if (CurrentDraft.InsertedFrames.Count > 0)
        {
            insertStats = new Dictionary<int, (int Count, long TotalDurationUs)>();
            foreach (var item in CurrentDraft.InsertedFrames)
            {
                insertStats.TryGetValue(item.AfterFrameIndex, out var cur);
                insertStats[item.AfterFrameIndex] = (cur.Count + 1, cur.TotalDurationUs + Math.Max(0L, item.DurationUs));
            }
        }
        bool hasReplacedCover = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedCoverPath) && File.Exists(CurrentDraft.ReplacedCoverPath);

        foreach (var f in TimelineFrames)
        {
            f.IsMarkedDeleted = CurrentDraft.DeletedFrameIndices.Contains(f.FrameIndex);
            if (insertStats != null && insertStats.TryGetValue(f.FrameIndex, out var stat))
            {
                f.InsertedAfterCount = stat.Count;
                f.InsertedAfterDurationUs = stat.TotalDurationUs;
            }
            else
            {
                f.InsertedAfterCount = 0;
                f.InsertedAfterDurationUs = 0L;
            }

            f.IsExternallyEditedFrame =
                (CurrentDraft.ExternallyEditedFrames.TryGetValue(f.FrameIndex, out string? ep) && !string.IsNullOrWhiteSpace(ep)) ||
                (f.IsStillPhoto && hasReplacedCover);
        }
    }

    private void ScheduleTimelineSyncForDraftVideo()
    {
        var doc = CurrentDocument;
        if (doc == null) return;

        string? desired = !string.IsNullOrWhiteSpace(CurrentDraft.ReplacedVideoPath) && File.Exists(CurrentDraft.ReplacedVideoPath)
            ? CurrentDraft.ReplacedVideoPath
            : null;
        if (desired == null && IsSelectedPairIncomplete) return;
        if (string.Equals(_loadedTimelineVideoPath, desired, StringComparison.OrdinalIgnoreCase)) return;

        _videoTimelineReloadCts?.Cancel();
        _videoTimelineReloadCts?.Dispose();
        _videoTimelineReloadCts = new CancellationTokenSource();
        _replacementVideoMetadata = null;
        OnPropertyChanged(nameof(MotionAudioTrackDetail));
        OnPropertyChanged(nameof(VideoAudioFormatDetail));
        _ = ReloadTimelineForDraftVideoAsync(doc, desired, _videoTimelineReloadCts.Token);
    }

    private async Task ReloadTimelineForDraftVideoAsync(EditDocument expectedDoc, string? overrideVideoPath, CancellationToken ct)
    {
        _loadedTimelineVideoPath = overrideVideoPath;
        try
        {
            if (overrideVideoPath != null)
            {
                try
                {
                    var facts = await NativeMediaService.ProbeVideoAsync(overrideVideoPath, ct).ConfigureAwait(false);
                    var metadata = await NativeMediaService.ReadEditorVideoAsync(overrideVideoPath, 0, 0, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    RunOnUi(() =>
                    {
                        if (ct.IsCancellationRequested || !ReferenceEquals(CurrentDocument, expectedDoc)) return;
                        _replacementVideoMetadata = metadata;
                        OnPropertyChanged(nameof(MotionAudioTrackDetail));
                        OnPropertyChanged(nameof(VideoAudioFormatDetail));
                    });
                    _replacedVideoFacts = facts;
                    _replacedVideoDurationUs = facts.DurationSeconds > 0
                        ? (long)Math.Round(facts.DurationSeconds * 1_000_000.0)
                        : null;
                }
                catch
                {
                    if (ct.IsCancellationRequested) return;
                    _replacedVideoFacts = null;
                    _replacedVideoDurationUs = null;
                }
                if (ct.IsCancellationRequested) return;
                await LoadTimelineForDocumentAsync(expectedDoc, overrideVideoPath, ct).ConfigureAwait(false);
            }
            else
            {
                _replacedVideoFacts = null;
                _replacedVideoDurationUs = null;
                if ((expectedDoc.IsLivePhoto && expectedDoc.IsPairComplete) || expectedDoc.MediaKind == EditMediaKind.Video)
                    await LoadTimelineForDocumentAsync(expectedDoc, null, ct).ConfigureAwait(false);
                else
                    RunOnUi(ResetTimelineCollections);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RefreshSelectionAndPlayheadBindings()
    {
        OnPropertyChanged(nameof(PlayheadFrameIndex));
        OnPropertyChanged(nameof(PlayheadTimestampUs));
        OnPropertyChanged(nameof(PrimarySelectedFrameIndex));
        OnPropertyChanged(nameof(SelectedAudioRange));
        OnPropertyChanged(nameof(HasSelectedAudioRange));
        OnPropertyChanged(nameof(HasExplicitFrameSelection));
        OnPropertyChanged(nameof(HasAnyExplicitTimelineSelection));
        OnPropertyChanged(nameof(IsSelectedAudioRangeMuted));
        OnPropertyChanged(nameof(HasMutedAudioRanges));
        OnPropertyChanged(nameof(CanMuteSelectedAudioRange));
        OnPropertyChanged(nameof(SelectedFrameCount));
        OnPropertyChanged(nameof(IsMultiFrameSelection));
        OnPropertyChanged(nameof(CanNavigatePreviousFrame));
        OnPropertyChanged(nameof(CanNavigateNextFrame));
        OnPropertyChanged(nameof(HasSelectedTimelineFrame));
        OnPropertyChanged(nameof(IsMaximizedFramePositionVisible));
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(CanUseVideoFrameAsCover));
        OnPropertyChanged(nameof(IsGoToOriginalPhotoEnabled));
        OnPropertyChanged(nameof(FormattedCurrentTimecode));
        OnPropertyChanged(nameof(ShowCanvasPreviewBadge));
        OnPropertyChanged(nameof(CanvasPreviewBadgeText));
        OnPropertyChanged(nameof(CanEditTimelineFrames));
        OnPropertyChanged(nameof(IsSelectedFrameDeleted));
        OnPropertyChanged(nameof(AreAllSelectedFramesDeleted));
        OnPropertyChanged(nameof(CanDeleteSelectedFrame));
        OnPropertyChanged(nameof(DeleteSelectedFrameButtonLabel));
        OnPropertyChanged(nameof(IsSelectedFrameExternallyEdited));
        OnPropertyChanged(nameof(HasSelectedFrameInsertedFrames));
        OnPropertyChanged(nameof(CanEditSelectedFrameExternal));
        NotifyTimelineTelemetryChanged();
    }

    private void RefreshTimelineAndCanvasBindings()
    {
        RefreshSelectionAndPlayheadBindings();
        OnPropertyChanged(nameof(CanCompareOriginalCover));
        OnPropertyChanged(nameof(CurrentCoverFrameIndex));
        OnPropertyChanged(nameof(OriginalCoverFrameIndex));
        OnPropertyChanged(nameof(ShowCurrentCoverMarker));
        OnPropertyChanged(nameof(ShowOriginalCoverMarker));
        OnPropertyChanged(nameof(OriginalCoverMarkerLabel));
        OnPropertyChanged(nameof(CurrentCoverMarkerLabel));
        OnPropertyChanged(nameof(HasOriginalPhotoFrame));
        OnPropertyChanged(nameof(CanvasRotationAngle));
        OnPropertyChanged(nameof(CanvasScaleX));
        OnPropertyChanged(nameof(TotalDurationUs));
        OnPropertyChanged(nameof(EffectiveTrimStartUs));
        OnPropertyChanged(nameof(EffectiveTrimEndUs));
        OnPropertyChanged(nameof(HasTrimDraft));
        OnPropertyChanged(nameof(CanEditTrim));
        OnPropertyChanged(nameof(TrimSummaryText));
        OnPropertyChanged(nameof(TrimDurationText));
        OnPropertyChanged(nameof(FormattedTotalDuration));
        UpdateTimelineFrameTrimStates();
        SyncTimelineFrameEditsFromDraft();
        SyncTimelineClipsBindings();
        NotifyTimelineVisualChanged();
    }

    private void RefreshAllDraftBindings()
    {
        var eval = DraftEvaluation;
        DraftChangePills.Clear();
        foreach (var kind in eval.ChangeKinds)
            DraftChangePills.Add(FormatDraftChangePill(kind));

        OnPropertyChanged(nameof(CurrentDraft));
        OnPropertyChanged(nameof(DraftEvaluation));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(IsDraftDirty));
        OnPropertyChanged(nameof(IsDraftClean));
        OnPropertyChanged(nameof(CanSaveCopy));
        OnPropertyChanged(nameof(CanMarkSelectedFrameAsCover));
        OnPropertyChanged(nameof(HeaderDraftBadgeText));
        OnPropertyChanged(nameof(HasDraftChangePills));
        OnPropertyChanged(nameof(IsVideoReencodeRequired));
        OnPropertyChanged(nameof(ShowHdrSdrCoverWarning));
        OnPropertyChanged(nameof(EncodingStrategyText));
        OnPropertyChanged(nameof(OutputFormSummaryText));
        OnPropertyChanged(nameof(OutputFileNamePreviewText));
        OnPropertyChanged(nameof(CurrentCoverStatusText));
        OnPropertyChanged(nameof(CurrentVideoStatusText));
        OnPropertyChanged(nameof(ShowCoverSlotResetButton));
        OnPropertyChanged(nameof(ShowVideoSlotResetButton));
        OnPropertyChanged(nameof(CoverSlotResetLabel));
        OnPropertyChanged(nameof(VideoSlotResetLabel));
        OnPropertyChanged(nameof(HasSuggestedVideoCompanion));
        OnPropertyChanged(nameof(HasSuggestedPhotoCompanion));
        OnPropertyChanged(nameof(SuggestedCompanionBannerText));
        OnPropertyChanged(nameof(IsDualFileDocument));
        OnPropertyChanged(nameof(DraftRotationDegrees));
        OnPropertyChanged(nameof(DraftFlipHorizontal));
        OnPropertyChanged(nameof(HasTransformDraft));
        OnPropertyChanged(nameof(CanEditTransform));
        OnPropertyChanged(nameof(DraftTransformSummaryText));
        OnPropertyChanged(nameof(CanvasRotationAngle));
        OnPropertyChanged(nameof(CanvasScaleX));
        OnPropertyChanged(nameof(CanEditExportAudio));
        OnPropertyChanged(nameof(CanAdjustExportVolume));
        OnPropertyChanged(nameof(DraftVolumePercent));
        OnPropertyChanged(nameof(DraftVolumePercentText));
        OnPropertyChanged(nameof(CanEditCoverExternal));
        OnPropertyChanged(nameof(CanEditVideoExternal));
        NotifyAllDocumentPropertiesChanged();
        RefreshTimelineAndCanvasBindings();
    }

    private string FormatDraftChangePill(EditDraftChangeKind kind) => kind switch
    {
        EditDraftChangeKind.CoverFrame when CurrentDraft.SelectedCoverFrameIndex is int idx =>
            ResourceService.Format("EditPage_DraftPillCoverFrame", idx + 1),
        EditDraftChangeKind.ReplacedCover => ResourceService.GetString("EditPage_DraftPillReplacedCover"),
        EditDraftChangeKind.ExternalCoverEdit => ResourceService.GetString("EditPage_DraftPillExternalCover"),
        EditDraftChangeKind.ReplacedVideo => ResourceService.GetString("EditPage_DraftPillReplacedVideo"),
        EditDraftChangeKind.ExternalVideoEdit => ResourceService.GetString("EditPage_DraftPillExternalVideo"),
        EditDraftChangeKind.TargetProtocol => ResourceService.GetString("EditPage_DraftPillProtocol"),
        EditDraftChangeKind.TargetFormat => ResourceService.GetString("EditPage_DraftPillFormat"),
        EditDraftChangeKind.Rotation => ResourceService.Format("EditPage_DraftPillRotation", CurrentDraft.RotationDegrees),
        EditDraftChangeKind.FlipHorizontal => ResourceService.GetString("EditPage_DraftPillFlipH"),
        EditDraftChangeKind.TrimRange => ResourceService.GetString("EditPage_DraftPillTrim"),
        EditDraftChangeKind.RemoveAudio => ResourceService.GetString("EditPage_DraftPillMuteAudio"),
        EditDraftChangeKind.AudioVolume => ResourceService.Format("EditPage_DraftPillVolume", CurrentDraft.VolumePercent),
        EditDraftChangeKind.MutedAudioRanges => AvaloniaLocalizationService.Instance.IsChineseUi
            ? $"局部消音 ({CurrentDraft.MutedAudioRanges.Count})"
            : $"Muted Spans ({CurrentDraft.MutedAudioRanges.Count})",
        EditDraftChangeKind.StripGps => ResourceService.GetString("EditPage_DraftPillStripGps"),
        EditDraftChangeKind.StripCameraModel => ResourceService.GetString("EditPage_DraftPillStripCamera"),
        EditDraftChangeKind.CaptureDateTime => ResourceService.GetString("EditPage_DraftPillDateTime"),
        EditDraftChangeKind.PhotoMetadata => ResourceService.GetString("EditPage_InfoMetadataChanged"),
        EditDraftChangeKind.DeletedFrames => ResourceService.Format("EditPage_DraftPillDeletedFramesFmt", CurrentDraft.DeletedFrameIndices.Count),
        EditDraftChangeKind.InsertedFrames => ResourceService.Format("EditPage_DraftPillInsertedFramesFmt", CurrentDraft.InsertedFrames.Count),
        EditDraftChangeKind.ExternalFrameEdits => ResourceService.Format("EditPage_DraftPillExternalFramesFmt", CurrentDraft.ExternallyEditedFrames.Count),
        EditDraftChangeKind.TimelineClips => AvaloniaLocalizationService.Instance.IsChineseUi
            ? $"片段剪辑 ({CurrentDraft.VideoClips.Count}段)"
            : $"Timeline Clips ({CurrentDraft.VideoClips.Count})",
        _ => kind.ToString()
    };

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
}
